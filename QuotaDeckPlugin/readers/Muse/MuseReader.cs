namespace QuotaDeck.Readers.Muse;

using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using QuotaDeck.Core.Model;
using QuotaDeck.Core.Policy;
using QuotaDeck.Core.Readers;
using QuotaDeck.Core.Settings;
using QuotaDeck.Readers.Shared;

/// <summary>
/// Reads Muse Code's subscription quota: the 5-hour and weekly percentages.
///
/// Port of Codenotch <c>Sources/Providers/MuseLocalProvider.swift</c> — <c>fetchSnapshot()</c>
/// (lines 52-78) and <c>fetchQuota(apiKey:)</c> (lines 80-117). Meta publishes those percentages in
/// exactly one place, a <c>response.subscription_usage</c> frame inside a <c>/v1/responses</c> SSE
/// stream, so each fetch sends one minimal streaming request (a one-word prompt, the smallest
/// accepted output) on the CLI's own minted API key, borrowed from the login keychain. Each poll
/// therefore spends one small metered request (~30 tokens); Codenotch accepts that so the ring
/// stays current, and so does this port.
///
/// The token activity Codenotch draws underneath (from the CLI's session logs) has no face on the
/// keypad and is not read here; its parser lives in <see cref="MuseUsage"/> and
/// <see cref="MuseUsageLog"/> for the follow-up.
///
/// Every clock read goes through <see cref="ReaderContext.TimeProvider"/>, all HTTP through
/// <see cref="ReaderContext.Http"/>, and the keychain through an injectable <see cref="IKeychain"/>.
/// This app never signs in, refreshes or writes the key.
/// </summary>
public sealed class MuseReader : UsageReaderBase
{
    public const string MuseId = "muse";

    public const string ResponsesUrl = "https://api.meta.ai/v1/responses";

    /// <summary>
    /// The one-word, minimal-effort request the quota frame rides on (MuseLocalProvider.swift:90-96).
    /// Swift serialises a dictionary; the fields and values are the same.
    /// </summary>
    public const string QuotaRequestBody =
        """{"model":"muse-spark-1.3","input":[{"type":"message","role":"user","content":"ok"}],"max_output_tokens":16,"stream":true,"reasoning":{"effort":"minimal"}}""";

    /// <summary>
    /// The 429 floor and the wait when the server gives no usable hint: <c>Retry-After</c> read as
    /// a number of seconds, else 60, and never less than 60 (MuseLocalProvider.swift:106-108).
    /// </summary>
    public const double RateLimitFloorSeconds = 60;

    /// <summary>
    /// Anything a quota stream says that is not the frame this reader needs
    /// (MuseLocalProvider.swift:111-115).
    /// </summary>
    public const string UnrecognizedPayload = "unrecognized subscription payload";

    /// <summary>The request's 15 s budget (MuseLocalProvider.swift:84).</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly ReaderContext _context;
    private readonly string _authPath;
    private readonly MuseKeychain _keychain;

    /// <param name="context">Services, config and the clock, handed in rather than reached for.</param>
    /// <param name="homeDirectory">
    /// Where <c>.config/muse</c> lives; the real home is computed at runtime. Injectable so tests use
    /// a temp directory.
    /// </param>
    /// <param name="keychain">Defaults to the login keychain; a test passes a scripted one.</param>
    public MuseReader(ReaderContext context, string? homeDirectory = null, IKeychain? keychain = null)
        : base(context.Config, context.StateStore, context.TimeProvider)
    {
        ArgumentNullException.ThrowIfNull(context);

        this._context = context;
        this._authPath = MuseCredentials.AuthPath(homeDirectory ?? MuseCredentials.HomeDirectory);
        this._keychain = new MuseKeychain(keychain ?? new MacKeychain(), context.Process, context.TimeProvider);
    }

    public override string Id => MuseId;

    public override string DisplayName => "Muse";

    /// <summary>
    /// Muse waits a flat <c>max(60 s, hint)</c> after every 429, never the doubling ladder
    /// (MuseLocalProvider.swift:106-108; the plugin README cites the same rule as line 96).
    /// </summary>
    protected override RateLimitBackoff RateLimitBackoffStyle => RateLimitBackoff.Flat;

    protected override async Task<ProviderSnapshot> ReadAsync(
        Freshness freshness,
        CancellationToken cancellationToken)
    {
        var apiKey = await this._keychain.LoadAsync(cancellationToken).ConfigureAwait(false);
        var raw = await this.FetchQuotaAsync(apiKey, cancellationToken).ConfigureAwait(false);

        // A quota that is effectively exhausted (about 1% left or less) is, in practice, already
        // empty: the final percent never reaches 100% in the meter, and the account rejects new
        // calls at that point. Reflect 0% left rather than a stuck 1% (MuseLocalProvider.swift:56-67).
        var quota = raw
            .Select(window => window.UsedFraction is >= 0.99 ? window with { UsedFraction = 1 } : window)
            .ToList();

        return new ProviderSnapshot
        {
            Id = this.Id,
            DisplayName = this.DisplayName,
            Fidelity = Fidelity.Official,
            Status = ProviderStatus.Ok,
            Windows = quota,

            // Named, not positional (MuseLocalProvider.swift:73).
            HeadlineId = "window",
            WeeklyId = "weekly",

            // Codenotch reads the label through `account()`; the address is used only as this
            // label, never logged.
            AccountLabel = MuseCredentials.Account(this._authPath),
        };
    }

    /// <summary>One minimal streaming request, kept only for its quota frame.</summary>
    private async Task<IReadOnlyList<LimitWindow>> FetchQuotaAsync(string apiKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ResponsesUrl);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
        request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(QuotaRequestBody));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await this._context.Http
            .SendAsync(request, RequestTimeout, cancellationToken)
            .ConfigureAwait(false);

        var status = (int)response.StatusCode;
        if (status == 401)
        {
            // The key rotated under us; the CLI re-mints on next use, and the copy in hand is wrong
            // until it does.
            this._keychain.ForgetCached();
            throw new ReaderException(ReaderError.CredentialExpired);
        }

        if (status == 429)
        {
            var header = response.Headers.TryGetValues("Retry-After", out var values)
                ? values.FirstOrDefault()
                : null;
            throw new ReaderException(ReaderError.RateLimited(TimeSpan.FromSeconds(RateLimitWaitSeconds(header))));
        }

        if (status is < 200 or >= 300)
        {
            throw new ReaderException(ReaderError.BadResponse(status));
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (MuseUsage.SubscriptionPayload(body) is { } payload)
            {
                return MuseUsage.QuotaWindows(payload);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Swift's `try?`: any decoding failure is the same unrecognised payload.
        }

        throw new ReaderException(ReaderError.ApiError(UnrecognizedPayload));
    }

    /// <summary>
    /// The 429 wait, in seconds: the <c>Retry-After</c> header read as a plain number of seconds
    /// (Swift's <c>Double.init</c> — an HTTP date is not a number there and falls to the default),
    /// 60 when there is none, and never below 60; a non-finite hint waits 60. The 24-hour
    /// <see cref="Backoff.MaxHintSeconds"/> bound only keeps a "1e300" inside a TimeSpan.
    /// </summary>
    public static double RateLimitWaitSeconds(string? retryAfter)
    {
        var hint = retryAfter is not null
            && double.TryParse(retryAfter.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : RateLimitFloorSeconds;
        return double.IsFinite(hint)
            ? Math.Min(Math.Max(RateLimitFloorSeconds, hint), Backoff.MaxHintSeconds)
            : RateLimitFloorSeconds;
    }
}
