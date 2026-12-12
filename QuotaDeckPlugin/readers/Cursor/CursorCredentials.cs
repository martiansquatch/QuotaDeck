namespace QuotaDeck.Readers.Cursor;

using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Claude;
using QuotaDeck.Readers.Shared;

/// <summary>Whose reading this is, as Cursor itself names the account. Never logged.</summary>
/// <param name="Label">The address the editor (or <c>cursor-agent</c>) caches for its own UI.</param>
/// <param name="Plan">The editor's cached <c>stripeMembershipType</c>; never set from the CLI config.</param>
/// <param name="Source">"Cursor" for the editor store, "cursor-agent" for the CLI config.</param>
public sealed record CursorAccount(string? Label, string? Plan, string Source);

/// <summary>
/// The session Cursor keeps for itself — the editor's SQLite store first, then the
/// <c>cursor-agent</c> login if that store is missing or signed out.
///
/// Port of Codenotch <c>Sources/Providers/CursorCredentials.swift</c> (<c>struct CursorCredentials</c>:
/// <c>sessionCookie</c>, <c>storeURL</c>, <c>agentConfigURL</c>, <c>account()</c>,
/// <c>account(from:)</c>, <c>agentAccount(from:)</c>, <c>load(from:)</c>,
/// <c>load(editorStore:agentToken:agentConfig:now:)</c>, <c>agentAccountID(token:configURL:)</c>,
/// <c>session(fromAgentToken:configURL:now:)</c>, <c>agentTokenIsExpired(_:now:)</c>,
/// <c>claims(inJWT:)</c>, <c>agentAuthInfo(from:)</c> and <c>subject(fromJWT:)</c>). The sign-in
/// route (<c>bundleID</c>, <c>signInRoute(editorInstalled:)</c>) has no counterpart: QuotaDeck has no
/// sign-in button.
///
/// QuotaDeck only ever reads it, the same bargain as Claude Code's keychain token: the owning tool
/// mints and refreshes it, this app borrows the current value. The editor database is opened through
/// <see cref="SqliteReadOnly"/>, which never writes beside the store and sees the write-ahead log
/// whenever a running editor has one, so a rotated token is not served from a stale checkpoint.
///
/// The two sessions are the same cookie. <c>/api/usage-summary</c> wants
/// <c>WorkosCursorSessionToken={accountID}::{accessToken}</c>. The editor stores those two halves in
/// SQLite; the CLI stores the JWT in the login keychain under <c>cursor-access-token</c> (see
/// <see cref="CursorAgentKeychain"/>) and the account id in <c>~/.cursor/cli-config.json</c>. A
/// token-only cookie, or a Bearer header, is 401 — the pair is required.
///
/// The JWT payload is decoded without verifying the signature: it supplies the subject and a local
/// expiry hint, and the server is what validates the token.
/// </summary>
public sealed record CursorCredentials(string AccountId, string AccessToken)
{
    /// <summary>The editor's key for the access token in <c>ItemTable</c>.</summary>
    public const string AccessTokenKey = "cursorAuth/accessToken";

    /// <summary>The editor's key for the WorkOS subject the cookie's left half needs.</summary>
    public const string AuthIdKey = "cursorAuth/stripeMembershipAuthId";

    /// <summary>The editor's cached address, the account label.</summary>
    public const string EmailKey = "cursorAuth/cachedEmail";

    /// <summary>The editor's cached plan name.</summary>
    public const string PlanKey = "cursorAuth/stripeMembershipType";

    private const string ValueQuery = "SELECT value FROM ItemTable WHERE key = ?1";

    /// <summary>The web API wants the pair as one cookie.</summary>
    public string SessionCookie => $"WorkosCursorSessionToken={this.AccountId}::{this.AccessToken}";

    /// <summary>This Mac's home directory, computed at runtime.</summary>
    public static string HomeDirectory => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The editor's state store under <paramref name="home"/>.</summary>
    public static string StorePath(string home) =>
        Path.Combine(home, "Library", "Application Support", "Cursor", "User", "globalStorage", "state.vscdb");

    /// <summary>
    /// Written by <c>cursor-agent login</c>. Non-secret: email and the WorkOS subject that belongs in
    /// the cookie. The JWT itself is not here.
    /// </summary>
    public static string AgentConfigPath(string home) => Path.Combine(home, ".cursor", "cli-config.json");

    /// <summary>
    /// Never prints the token or the account id: a record's generated <c>ToString</c> would put both
    /// into any log line or assertion message that formats one.
    /// </summary>
    public override string ToString() => "CursorCredentials { AccountId = <redacted>, AccessToken = <redacted> }";

    /// <summary>
    /// Identity, editor first. A machine with only <c>cursor-agent</c> has no <c>cachedEmail</c> row,
    /// so the CLI config is the address there is to show.
    /// </summary>
    public static CursorAccount? Account(string editorStore, string agentConfig) =>
        EditorAccount(editorStore) ?? AgentAccount(agentConfig);

    /// <summary>
    /// Identity, read from the same store as the session. Non-secret: the email and plan the editor
    /// caches for its own UI.
    /// </summary>
    public static CursorAccount? EditorAccount(string storePath)
    {
        using var database = OpenStore(storePath);
        if (database is null)
        {
            return null;
        }

        var email = Value(database, EmailKey);
        if (string.IsNullOrEmpty(email))
        {
            return null;
        }

        return new CursorAccount(email, Value(database, PlanKey), "Cursor");
    }

    /// <summary>The CLI config's identity, when it names an address or a WorkOS subject.</summary>
    public static CursorAccount? AgentAccount(string configPath)
    {
        if (AgentAuthInfo(configPath) is not { } info || (info.Email is null && info.AuthId is null))
        {
            return null;
        }

        return new CursorAccount(info.Email, null, "cursor-agent");
    }

    /// <summary>
    /// Editor store only. Every way the store can fail to hold a session — missing, unopenable, no
    /// token, no account — is <see cref="ReaderError.NeedsAuth"/>, which is what lets the combined
    /// loader fall through to the CLI session.
    /// </summary>
    public static CursorCredentials LoadFromEditor(string storePath)
    {
        ArgumentNullException.ThrowIfNull(storePath);

        if (!File.Exists(storePath))
        {
            throw new ReaderException(ReaderError.NeedsAuth);
        }

        using var database = OpenStore(storePath) ?? throw new ReaderException(ReaderError.NeedsAuth);

        var token = Value(database, AccessTokenKey);
        if (string.IsNullOrEmpty(token))
        {
            throw new ReaderException(ReaderError.NeedsAuth);
        }

        // Prefer the editor's cached WorkOS id when present. Recent Cursor builds (Auth0 /
        // enterprise in particular) often omit `stripeMembershipAuthId` even while signed in — the
        // JWT `sub` is the same value the cookie needs, so fall back to it rather than telling the
        // user to sign in again.
        var stored = Value(database, AuthIdKey);
        var account = string.IsNullOrEmpty(stored) ? Subject(token) : stored;
        if (string.IsNullOrEmpty(account))
        {
            throw new ReaderException(ReaderError.NeedsAuth);
        }

        return new CursorCredentials(account, token);
    }

    /// <summary>
    /// Editor first, then the CLI session with the agent token handed in — the testable form of
    /// Swift's <c>load(editorStore:agentToken:agentConfig:now:)</c>. The reader itself follows the
    /// same precedence but only reads the keychain once the editor has nothing to lend, so a missing
    /// editor cannot silently become a keychain read on a machine where the editor answers.
    /// </summary>
    public static CursorCredentials Load(string editorStore, string? agentToken, string agentConfig, DateTimeOffset now)
    {
        try
        {
            return LoadFromEditor(editorStore);
        }
        catch (ReaderException exception) when (exception.Error.Kind == ReaderErrorKind.NeedsAuth)
        {
            if (string.IsNullOrEmpty(agentToken))
            {
                throw new ReaderException(ReaderError.NeedsAuth);
            }

            return SessionFromAgentToken(agentToken, agentConfig, now);
        }
    }

    /// <summary>
    /// The CLI session as a cookie pair. An expired token is <see cref="ReaderError.CredentialExpired"/>
    /// — the last reading is kept, aged, rather than looking like a sign-out — and a token with no
    /// account id anywhere is <see cref="ReaderError.NeedsAuth"/>.
    /// </summary>
    public static CursorCredentials SessionFromAgentToken(string token, string configPath, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(token);

        var trimmed = token.Trim();
        if (trimmed.Length == 0)
        {
            throw new ReaderException(ReaderError.NeedsAuth);
        }

        if (AgentTokenIsExpired(trimmed, now))
        {
            throw new ReaderException(ReaderError.CredentialExpired);
        }

        var accountId = AgentAccountId(trimmed, configPath);
        if (string.IsNullOrEmpty(accountId))
        {
            throw new ReaderException(ReaderError.NeedsAuth);
        }

        return new CursorCredentials(accountId, trimmed);
    }

    /// <summary>
    /// The cookie's left half. <c>authId</c> is the WorkOS subject the editor itself stores as
    /// <c>stripeMembershipAuthId</c>. Numeric <c>userId</c> also works against the same endpoint, and
    /// the JWT <c>sub</c> is the last resort when someone has a token but no config file yet.
    /// </summary>
    public static string? AgentAccountId(string token, string configPath)
    {
        if (AgentAuthInfo(configPath) is { } info)
        {
            if (info.AuthId is { } authId)
            {
                return authId;
            }

            if (info.UserId is { } userId)
            {
                return userId;
            }
        }

        return Subject(token);
    }

    /// <summary>
    /// Whether the JWT's own <c>exp</c> (integer seconds) has passed. A token without a readable
    /// <c>exp</c> is not judged expired: the server validates it, and this is only so an aged-out JWT
    /// keeps the last reading instead of looking like a sign-out.
    /// </summary>
    public static bool AgentTokenIsExpired(string token, DateTimeOffset now)
    {
        if (Claims(token) is not { } claims
            || !claims.TryGetProperty("exp", out var exp)
            || exp.ValueKind != JsonValueKind.Number
            || !exp.TryGetDouble(out var seconds))
        {
            return false;
        }

        return seconds <= now.ToUnixTimeMilliseconds() / 1000.0;
    }

    /// <summary>
    /// The JWT payload's claims, base64url decoded with the padding restored. Nil when the token has
    /// fewer than two segments, the payload is not base64, or it is not a JSON object.
    /// </summary>
    public static JsonElement? Claims(string token)
    {
        ArgumentNullException.ThrowIfNull(token);

        var parts = token.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload += new string('=', (4 - (payload.Length % 4)) % 4);

        try
        {
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>sub</c> claim from an unsigned JWT payload — Cursor's access token is a standard three-part
    /// JWT whose subject is the WorkOS / Auth0 user id.
    /// </summary>
    public static string? Subject(string token) =>
        Claims(token) is { } claims
        && claims.TryGetProperty("sub", out var sub)
        && sub.ValueKind == JsonValueKind.String
        && sub.GetString() is { Length: > 0 } subject
            ? subject
            : null;

    /// <summary>
    /// The store, read-only, or null when it is missing or cannot be opened. The native SQLite
    /// library can fail to load in a plugin host whose probing layout misses it; that reads as an
    /// unopenable store — a state the loader already handles by falling through to the CLI session —
    /// rather than as a failed fetch.
    /// </summary>
    private static SqliteConnection? OpenStore(string path)
    {
        try
        {
            return SqliteReadOnly.Open(path);
        }
        catch (Exception exception) when (MissingNativeLibrary(exception))
        {
            System.Diagnostics.Trace.WriteLine(
                "SQLite native library unavailable; the Cursor editor store cannot be read",
                "QuotaDeck.Cursor");
            return null;
        }
    }

    private static bool MissingNativeLibrary(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DllNotFoundException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The first value stored under <paramref name="key"/>, or nil.</summary>
    private static string? Value(SqliteConnection database, string key) =>
        SqliteReadOnly.Column(database, ValueQuery, key).FirstOrDefault();

    private static AgentInfo? AgentAuthInfo(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("authInfo", out var info)
                || info.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            // JSON numbers arrive as numbers here and as strings in some configs. Swift takes the
            // NSNumber's string form so a value too wide for Int keeps one path; the integer form
            // first does the same, with the number's own spelling as the fallback.
            string? userId = null;
            if (info.TryGetProperty("userId", out var user))
            {
                if (user.ValueKind == JsonValueKind.Number)
                {
                    userId = user.TryGetInt64(out var whole)
                        ? whole.ToString(CultureInfo.InvariantCulture)
                        : user.GetRawText();
                }
                else if (user.ValueKind == JsonValueKind.String && user.GetString() is { Length: > 0 } text)
                {
                    userId = text;
                }
            }

            return new AgentInfo(NonEmpty(info, "email"), NonEmpty(info, "authId"), userId);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? NonEmpty(JsonElement info, string name) =>
        info.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private sealed record AgentInfo(string? Email, string? AuthId, string? UserId);
}

/// <summary>
/// The JWT <c>cursor-agent login</c> files in the login keychain.
///
/// Port of Codenotch <c>CursorAgentKeychain</c> (the enum at the end of
/// <c>Sources/Providers/CursorCredentials.swift</c>: <c>service</c>, <c>account</c>, <c>load()</c>,
/// <c>forgetCached()</c>, <c>read()</c>). Held until the item moves, through the same
/// <see cref="CredentialCache{T}"/> the Claude reader uses: every data read could prompt, and an
/// unchanged item cannot produce a different token. Refreshing is left to the CLI.
///
/// Every read goes through the shared <see cref="MacKeychain"/>, which switches interaction off, so a
/// background read can never raise a dialogue. Codenotch's Cursor read has no
/// <c>/usr/bin/security</c> rescue (unlike its Claude, Muse and Antigravity reads), so none is added
/// here: a refusal is <see cref="ReaderError.AccessDenied"/>.
/// </summary>
public sealed class CursorAgentKeychain
{
    /// <summary>The service <c>cursor-agent</c> files its token under.</summary>
    public const string Service = "cursor-access-token";

    /// <summary>The account <c>cursor-agent</c> files its token under.</summary>
    public const string Account = "cursor-user";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IKeychain _keychain;
    private readonly CredentialCache<string> _cache;

    public CursorAgentKeychain(IKeychain keychain, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(keychain);
        ArgumentNullException.ThrowIfNull(time);

        this._keychain = keychain;

        // Swift builds this cache with only `isExpired`, so `isPermanentFailure` keeps its default
        // of "nothing is permanent": every failure waits out the retry window and is asked again.
        this._cache = new CredentialCache<string>(
            isExpired: token => CursorCredentials.AgentTokenIsExpired(token, time.GetUtcNow()),
            isPermanentFailure: _ => false,
            time: time);
    }

    /// <summary>The held token, re-read only when the keychain item has moved.</summary>
    public Task<string> LoadAsync() =>
        this._cache.ValueAsync(
            itemModifiedAt: () => KeychainQuery.ModifiedAt(this._keychain, [Service], Account),
            reload: () => Task.FromResult(this.Read()));

    /// <summary>Drop the held copy. Called when the server rejects the session.</summary>
    public void ForgetCached() => this._cache.Forget();

    /// <summary>
    /// Newest item under this service and account, then a targeted data read by persistent
    /// reference — attributes are free, the secret is not, and a single-match query has no ordering
    /// if a rotation left duplicates.
    /// </summary>
    public string Read()
    {
        if (KeychainQuery.Newest(this._keychain, [Service], Account) is not { } winner)
        {
            throw new ReaderException(ReaderError.NeedsAuth);
        }

        var read = this._keychain.ReadItem(winner.PersistentRef);
        if (read.Status != KeychainStatus.Success || read.Data is null)
        {
            if (KeychainStatus.WasTransient(read.Status))
            {
                throw new ReaderException(ReaderError.CredentialExpired);
            }

            throw new ReaderException(
                KeychainStatus.WasRefused(read.Status) ? ReaderError.AccessDenied : ReaderError.NeedsAuth);
        }

        string token;
        try
        {
            token = StrictUtf8.GetString(read.Data).Trim();
        }
        catch (DecoderFallbackException)
        {
            throw new ReaderException(ReaderError.NeedsAuth);
        }

        return token.Length == 0 ? throw new ReaderException(ReaderError.NeedsAuth) : token;
    }
}
