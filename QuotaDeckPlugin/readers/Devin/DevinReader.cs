namespace QuotaDeck.Readers.Devin;

using System.Globalization;
using System.Text;
using System.Text.Json;
using QuotaDeck.Core.Model;
using QuotaDeck.Core.Policy;
using QuotaDeck.Core.Readers;
using QuotaDeck.Core.Settings;

/// <summary>
/// Reads Devin usage using the session owned by Devin Desktop or Devin CLI.
///
/// Port of Codenotch <c>Sources/Providers/DevinLocalProvider.swift</c> (<c>fetchSnapshot()</c>,
/// lines 41-76). The credential and the parse are the ports of <c>DevinCredentials.swift</c> and
/// <c>DevinUsage.swift</c> beside this file. The cached quota in the Desktop database can lag
/// behind the account, so each refresh asks GetUserStatus instead; the session is read-only —
/// whichever tool owns sign-in and token rotation, this reader never refreshes or writes it.
///
/// The Swift actor's in-memory <c>retryNoEarlierThan</c> (lines 42-44, 65, 70) is
/// <see cref="UsageReaderBase"/>'s persisted hold-off here, with the flat wait pinned through
/// <see cref="RateLimitBackoffStyle"/> — the same bargain every QuotaDeck reader makes.
/// <c>DevinRedirectPolicy</c> (lines 79-86) refuses every redirect, which is what the shared
/// <c>HttpClientTransport</c> already does (<c>AllowAutoRedirect = false</c>): a 3xx comes back as
/// itself and reads as <see cref="ReaderError.BadResponse"/>, and the request body carrying the
/// key is never re-sent elsewhere.
///
/// Every file read goes through the injectable home directory and every clock read through
/// <see cref="ReaderContext.TimeProvider"/>; all HTTP goes through <see cref="ReaderContext.Http"/>.
/// </summary>
public sealed class DevinReader : UsageReaderBase
{
    public const string ReaderId = "devin";

    public const string ReaderDisplayName = "Devin";

    /// <summary>The 429 wait never drops under a minute, and a missing hint is a minute (DevinLocalProvider.swift:63-64).</summary>
    public const double RateLimitFloorSeconds = 60;

    public const string UserStatusUrl =
        "https://server.self-serve.windsurf.com/exa.seat_management_pb.SeatManagementService/GetUserStatus";

    /// <summary>The IDE identity GetUserStatus is asked under (DevinLocalProvider.swift:54-55).</summary>
    public const string IdeName = "windsurf";

    public const string IdeVersion = "1.108.2";

    /// <summary>The request gets a 15 s budget (DevinLocalProvider.swift:48).</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly ReaderContext _context;
    private readonly string _storePath;
    private readonly string _cliPath;

    /// <param name="context">Services, config and the clock, handed in rather than reached for.</param>
    /// <param name="homeDirectory">
    /// Where Devin Desktop's <c>Library/Application Support/Devin</c> and Devin CLI's
    /// <c>.local/share/devin</c> live; the real home is computed at runtime. Injectable so tests
    /// use a temp directory and never reach the developer's own session.
    /// </param>
    public DevinReader(ReaderContext context, string? homeDirectory = null)
        : base(context.Config, context.StateStore, context.TimeProvider)
    {
        ArgumentNullException.ThrowIfNull(context);

        var home = homeDirectory ?? DevinModule.DefaultHomeDirectory;
        this._context = context;
        this._storePath = DevinCredentials.StorePath(home);
        this._cliPath = DevinCredentials.CliCredentialsPath(home);
    }

    public override string Id => ReaderId;

    public override string DisplayName => ReaderDisplayName;

    /// <summary>
    /// Devin waits a flat <c>max(60 s, hint)</c> after every 429, never the doubling ladder
    /// (DevinLocalProvider.swift:62-66). The schedule is the provider's own, so it is pinned here
    /// rather than left to configuration.
    /// </summary>
    protected override RateLimitBackoff RateLimitBackoffStyle => RateLimitBackoff.Flat;

    protected override async Task<ProviderSnapshot> ReadAsync(
        Freshness freshness,
        CancellationToken cancellationToken)
    {
        // Re-read on every fetch; neither source signed in is NeedsAuth before any request is made.
        var auth = DevinCredentials.Load(this._storePath, this._cliPath);

        using var request = new HttpRequestMessage(HttpMethod.Post, UserStatusUrl)
        {
            Content = new StringContent(RequestBody(auth.ApiKey), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");

        // .reloadIgnoringLocalCacheData: the transport keeps no cache, so there is nothing to bypass.
        using var response = await this._context.Http
            .SendAsync(request, RequestTimeout, cancellationToken)
            .ConfigureAwait(false);

        var status = (int)response.StatusCode;
        if (status == 401)
        {
            throw new ReaderException(ReaderError.NeedsAuth);
        }

        if (status == 403)
        {
            throw new ReaderException(ReaderError.AccessDenied);
        }

        if (status == 429)
        {
            var header = response.Headers.TryGetValues("Retry-After", out var values)
                ? values.FirstOrDefault()
                : null;
            throw new ReaderException(ReaderError.RateLimited(TimeSpan.FromSeconds(RateLimitDelaySeconds(header))));
        }

        if (status is < 200 or >= 300)
        {
            throw new ReaderException(ReaderError.BadResponse(status));
        }

        var body = await response.Content
            .ReadAsStringAsync(cancellationToken)
            .ConfigureAwait(false);
        var windows = DevinUsage.Windows(body);

        return new ProviderSnapshot
        {
            Id = this.Id,
            DisplayName = this.DisplayName,
            Fidelity = Fidelity.Official,
            Status = ProviderStatus.Ok,
            Windows = windows,

            // `headlineID: windows.first?.id, weeklyID: "weekly"` (DevinLocalProvider.swift:74): the
            // daily quota leads, or the weekly one when daily is hidden.
            HeadlineId = windows[0].Id,
            WeeklyId = "weekly",

            // DevinCredentials.account(): the Desktop store's address, when it names one. Personal
            // data, used only as this label and never logged.
            AccountLabel = auth.Email,
        };
    }

    /// <summary>
    /// <c>Retry-After</c> read the way the Swift provider reads it (DevinLocalProvider.swift:63-64):
    /// a plain number of seconds or nothing — an HTTP date is not parsed and counts as missing — a
    /// missing or non-finite hint is sixty seconds, and the wait never drops below sixty. Bounded
    /// by <see cref="Backoff.MaxHintSeconds"/> only so an absurd hint cannot overflow the TimeSpan.
    /// </summary>
    public static double RateLimitDelaySeconds(string? retryAfter)
    {
        var hint = double.TryParse(
            retryAfter,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? parsed
            : RateLimitFloorSeconds;
        var delay = double.IsFinite(hint) ? Math.Max(RateLimitFloorSeconds, hint) : RateLimitFloorSeconds;
        return Math.Min(delay, Backoff.MaxHintSeconds);
    }

    /// <summary>The GetUserStatus body: the session key and the IDE identity, as one <c>metadata</c> object.</summary>
    public static string RequestBody(string apiKey) =>
        JsonSerializer.Serialize(new
        {
            metadata = new
            {
                apiKey,
                ideName = IdeName,
                ideVersion = IdeVersion,
                extensionName = IdeName,
                extensionVersion = IdeVersion,
                locale = "en",
            },
        });
}
