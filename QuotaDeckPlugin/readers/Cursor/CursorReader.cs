namespace QuotaDeck.Readers.Cursor;

using QuotaDeck.Core.Model;
using QuotaDeck.Core.Policy;
using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Shared;

/// <summary>
/// Reads Cursor usage as the account already signed in on this Mac.
///
/// Port of Codenotch <c>Sources/Providers/CursorLocalProvider.swift</c> (<c>fetchSnapshot()</c>, the
/// <c>endpoint</c> and <c>account()</c> / <c>forgetCachedCredential()</c>), with the parsing and the
/// credential lookups in <see cref="CursorUsage"/> and <see cref="CursorCredentials"/> beside this
/// file.
///
/// Borrowing the editor's own session — or, when that is missing, the <c>cursor-agent</c> login —
/// is the point: Codenotch replaced a WebView sign-in because signing into cursor.com separately
/// created a second, empty account and the notch faithfully reported zero usage for someone who was
/// not the user. There is only ever one account here, the one actually being used.
///
/// Rate limits: Codenotch's Cursor has no 429 branch and no backoff of its own, so a 429 is an
/// ordinary non-2xx — <see cref="ReaderError.BadResponse"/> with its status — exactly as there, and
/// <see cref="UsageReaderBase.RateLimitBackoffStyle"/> is not pinned: the configured setting stands,
/// like the Claude and Antigravity readers. Every file read goes through the injectable home
/// directory, every clock read through <see cref="ReaderContext.TimeProvider"/>, and all HTTP through
/// <see cref="ReaderContext.Http"/>. This app never refreshes or writes the session.
/// </summary>
public sealed class CursorReader : UsageReaderBase
{
    public const string ReaderId = "cursor";

    public const string ReaderDisplayName = "Cursor";

    /// <summary>The usage endpoint (CursorLocalProvider.swift: <c>endpoint</c>).</summary>
    public const string UsageUrl = "https://cursor.com/api/usage-summary";

    /// <summary>The request's whole budget (CursorLocalProvider.swift: <c>timeoutInterval = 15</c>).</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly ReaderContext _context;
    private readonly string _storePath;
    private readonly string _agentConfigPath;
    private readonly CursorAgentKeychain _agentKeychain;

    /// <param name="context">Services, config and the clock, handed in rather than reached for.</param>
    /// <param name="homeDirectory">
    /// Where the editor store and <c>.cursor/cli-config.json</c> live; the real home is computed at
    /// runtime. Injectable so tests use a temp directory.
    /// </param>
    /// <param name="keychain">The login keychain; a test passes a scripted one.</param>
    public CursorReader(ReaderContext context, string? homeDirectory = null, IKeychain? keychain = null)
        : base(context.Config, context.StateStore, context.TimeProvider)
    {
        ArgumentNullException.ThrowIfNull(context);

        var home = homeDirectory ?? CursorCredentials.HomeDirectory;
        this._context = context;
        this._storePath = CursorCredentials.StorePath(home);
        this._agentConfigPath = CursorCredentials.AgentConfigPath(home);
        this._agentKeychain = new CursorAgentKeychain(keychain ?? new MacKeychain(), context.TimeProvider);
    }

    public override string Id => ReaderId;

    public override string DisplayName => ReaderDisplayName;

    protected override async Task<ProviderSnapshot> ReadAsync(Freshness freshness, CancellationToken cancellationToken)
    {
        // Re-read every time: the editor rotates this, and holding a stale copy would mean signing
        // ourselves out for no reason. The agent token is cached inside CursorAgentKeychain so the
        // keychain is not.
        var credentials = await this.LoadCredentialsAsync().ConfigureAwait(false);

        using var request = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
        request.Headers.TryAddWithoutValidation("Cookie", credentials.SessionCookie);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        using var response = await this._context.Http
            .SendAsync(request, RequestTimeout, cancellationToken)
            .ConfigureAwait(false);

        var status = (int)response.StatusCode;
        if (status is 401 or 403)
        {
            // A rejected session is the one signal the copy in hand is wrong despite not having
            // expired — signing into a different CLI account replaces the keychain item. Drop it so
            // the next read asks the keychain again.
            this._agentKeychain.ForgetCached();
            throw new ReaderException(ReaderError.NeedsAuth);
        }

        if (status is < 200 or >= 300)
        {
            throw new ReaderException(ReaderError.BadResponse(status));
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        var windows = CursorUsage.Windows(body);
        var account = CursorCredentials.Account(this._storePath, this._agentConfigPath);

        return new ProviderSnapshot
        {
            Id = this.Id,
            DisplayName = this.DisplayName,
            Fidelity = Fidelity.Official,
            Status = ProviderStatus.Ok,
            Windows = windows,

            // Named, not positional. WeeklyId stays unset: Cursor meters one billing cycle and has
            // no weekly window, so there is no second figure to draw.
            HeadlineId = CursorUsage.HeadlineId(windows),
            Plan = CursorUsage.Plan(body) ?? NonEmpty(account?.Plan),

            // The address is personal data: it is used only as this label, never logged.
            AccountLabel = account?.Label,
        };
    }

    /// <summary>
    /// Editor first; the CLI session only when the editor has nothing to borrow — otherwise a laptop
    /// with both would flip between accounts depending on which source happened to be read
    /// (CursorCredentials.swift: <c>load()</c>). The keychain is touched only on that fallback.
    /// </summary>
    private async Task<CursorCredentials> LoadCredentialsAsync()
    {
        try
        {
            return CursorCredentials.LoadFromEditor(this._storePath);
        }
        catch (ReaderException exception) when (exception.Error.Kind == ReaderErrorKind.NeedsAuth)
        {
            var token = await this._agentKeychain.LoadAsync().ConfigureAwait(false);
            return CursorCredentials.SessionFromAgentToken(
                token,
                this._agentConfigPath,
                this._context.TimeProvider.GetUtcNow());
        }
    }

    private static string? NonEmpty(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
