namespace QuotaDeck.Readers.Tests.Cursor;

using Microsoft.Data.Sqlite;
using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Cursor;

/// <summary>
/// Borrowing the editor's session is what stops the key reporting a different account's usage —
/// signing into cursor.com separately made a second, empty one. The CLI session is the same cookie,
/// reached only when the editor has none.
///
/// Port of Codenotch <c>Tests/CursorUsageTests.swift</c> (<c>CursorCredentialsTests</c>), on
/// synthetic stores and configs in a temp home; the sign-in-route tests have no counterpart because
/// QuotaDeck has no sign-in button. The rest pin what the Swift source says but its tests do not:
/// the JWT <c>sub</c> fallback for an editor without a cached id, the editor-side identity, and that
/// reading the store never writes beside it.
/// </summary>
public class CursorCredentialsTests
{
    private static readonly DateTimeOffset Now = CursorFixtures.Now;

    [Fact]
    public void TheCookieIsTheAccountAndTokenPair()
    {
        var credentials = new CursorCredentials("google-oauth2|user_ABC", "tok");

        Assert.Equal("WorkosCursorSessionToken=google-oauth2|user_ABC::tok", credentials.SessionCookie);
    }

    [Fact]
    public void FormattingNeverPrintsTheSecret()
    {
        var text = new CursorCredentials("acct-secret", "token-secret").ToString();

        Assert.DoesNotContain("acct-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("token-secret", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingStoreMeansSignedOutRatherThanAnError()
    {
        using var home = new CursorTestHome();

        var exception = Assert.Throws<ReaderException>(() => CursorCredentials.LoadFromEditor(home.StorePath));

        Assert.Equal(ReaderErrorKind.NeedsAuth, exception.Error.Kind);
    }

    /// <summary>
    /// The editor path must not become a live keychain read. A missing store with no agent token is
    /// still signed out, even on a machine that has <c>cursor-agent</c> installed.
    /// </summary>
    [Fact]
    public void AMissingEditorAndNoAgentTokenIsSignedOut()
    {
        using var home = new CursorTestHome();

        var exception = Assert.Throws<ReaderException>(
            () => CursorCredentials.Load(home.StorePath, agentToken: null, home.AgentConfigPath, Now));

        Assert.Equal(ReaderErrorKind.NeedsAuth, exception.Error.Kind);
    }

    [Fact]
    public void TheEditorStoreSuppliesTheTokenAndTheCachedAuthId()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "auth0|user_EDITOR");

        var credentials = CursorCredentials.LoadFromEditor(home.StorePath);

        Assert.Equal("auth0|user_EDITOR", credentials.AccountId);
        Assert.Equal("editor-tok", credentials.AccessToken);
        Assert.Equal("WorkosCursorSessionToken=auth0|user_EDITOR::editor-tok", credentials.SessionCookie);
    }

    /// <summary>
    /// Recent Cursor builds (Auth0 / enterprise in particular) often omit
    /// <c>stripeMembershipAuthId</c> even while signed in; the JWT <c>sub</c> is the same value the
    /// cookie needs.
    /// </summary>
    [Fact]
    public void AnEditorWithoutACachedAuthIdUsesTheJwtSubject()
    {
        using var home = new CursorTestHome();
        var token = CursorFixtures.LiveJwt("auth0|user_SUB");
        home.WriteEditorStore(token: token);

        var credentials = CursorCredentials.LoadFromEditor(home.StorePath);

        Assert.Equal("auth0|user_SUB", credentials.AccountId);
        Assert.Equal(token, credentials.AccessToken);
    }

    [Fact]
    public void AnEmptyCachedAuthIdAlsoFallsBackToTheJwtSubject()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: CursorFixtures.LiveJwt("auth0|user_SUB"), authId: string.Empty);

        Assert.Equal("auth0|user_SUB", CursorCredentials.LoadFromEditor(home.StorePath).AccountId);
    }

    [Fact]
    public void AnEditorTokenWithNoAccountAnywhereIsSignedOut()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "opaque-not-a-jwt");

        var exception = Assert.Throws<ReaderException>(() => CursorCredentials.LoadFromEditor(home.StorePath));

        Assert.Equal(ReaderErrorKind.NeedsAuth, exception.Error.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ASignedOutEditorHasNoSession(string? token)
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: token, authId: "auth0|user_EDITOR", email: "editor@example.com");

        var exception = Assert.Throws<ReaderException>(() => CursorCredentials.LoadFromEditor(home.StorePath));

        Assert.Equal(ReaderErrorKind.NeedsAuth, exception.Error.Kind);
    }

    [Fact]
    public void AFileThatIsNotADatabaseIsSignedOut()
    {
        using var home = new CursorTestHome();
        Directory.CreateDirectory(Path.GetDirectoryName(home.StorePath)!);
        File.WriteAllText(home.StorePath, "not a database");

        var exception = Assert.Throws<ReaderException>(() => CursorCredentials.LoadFromEditor(home.StorePath));

        Assert.Equal(ReaderErrorKind.NeedsAuth, exception.Error.Kind);
    }

    /// <summary>
    /// QuotaDeck's rule is "never write under another tool's state": the read leaves no
    /// <c>-wal</c>/<c>-shm</c> beside an idle store, and the store keeps its every byte.
    /// </summary>
    [Fact]
    public void ReadingTheStoreNeverWritesBesideIt()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "auth0|user_EDITOR", email: "editor@example.com", plan: "pro");
        var directory = Path.GetDirectoryName(home.StorePath)!;
        var before = home.FilesUnder(directory);
        var modified = File.GetLastWriteTimeUtc(home.StorePath);
        var length = new FileInfo(home.StorePath).Length;

        CursorCredentials.LoadFromEditor(home.StorePath);
        CursorCredentials.EditorAccount(home.StorePath);

        Assert.Equal(before, home.FilesUnder(directory));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(home.StorePath));
        Assert.Equal(length, new FileInfo(home.StorePath).Length);
    }

    /// <summary>
    /// Read-only but not <c>immutable</c> while the editor runs: Cursor keeps the store in WAL mode,
    /// and ignoring the log would serve a token the editor has already rotated.
    /// </summary>
    [Fact]
    public void ARunningEditorsRotatedTokenIsSeen()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "old-tok", authId: "auth0|user_EDITOR");

        using var editor = new SqliteConnection($"Data Source={home.StorePath};Pooling=False");
        editor.Open();
        CursorTestHome.Execute(editor, "PRAGMA journal_mode=WAL");
        CursorTestHome.Execute(editor, "PRAGMA wal_autocheckpoint=0");
        CursorTestHome.Insert(editor, CursorCredentials.AccessTokenKey, "rotated-tok");
        Assert.True(File.Exists(home.StorePath + "-wal"));
        Assert.True(File.Exists(home.StorePath + "-shm"));

        Assert.Equal("rotated-tok", CursorCredentials.LoadFromEditor(home.StorePath).AccessToken);
    }

    [Fact]
    public void TheAgentCookieUsesTheAuthIdFromTheCliConfig()
    {
        using var home = new CursorTestHome();
        var token = CursorFixtures.LiveJwt();
        home.WriteAgentConfig(authId: "auth0|user_CLI", userId: 42, email: "cli@example.com");

        var credentials = CursorCredentials.SessionFromAgentToken(token, home.AgentConfigPath, Now);

        Assert.Equal("auth0|user_CLI", credentials.AccountId);
        Assert.Equal($"WorkosCursorSessionToken=auth0|user_CLI::{token}", credentials.SessionCookie);
    }

    /// <summary>
    /// Numeric <c>userId</c> is accepted by the same endpoint, and is what remains when an older
    /// config has no <c>authId</c>; the JWT <c>sub</c> is the last resort.
    /// </summary>
    [Fact]
    public void TheAgentAccountIdFallsBackToUserIdThenTheJwtSubject()
    {
        using var home = new CursorTestHome();
        var token = CursorFixtures.LiveJwt();

        Assert.Equal("auth0|user_JWT", CursorCredentials.AgentAccountId(token, home.AgentConfigPath));

        home.WriteAgentConfig(authId: null, userId: 99, email: "cli@example.com");
        Assert.Equal("99", CursorCredentials.AgentAccountId(token, home.AgentConfigPath));

        home.WriteAgentConfig(authId: null, userId: "user_text", email: null);
        Assert.Equal("user_text", CursorCredentials.AgentAccountId(token, home.AgentConfigPath));

        // A number too wide for 32 bits keeps every digit.
        home.WriteAgentConfig(authId: null, userId: 12345678901234L, email: null);
        Assert.Equal("12345678901234", CursorCredentials.AgentAccountId(token, home.AgentConfigPath));

        home.WriteAgentConfig(authId: string.Empty, userId: string.Empty, email: null);
        Assert.Equal("auth0|user_JWT", CursorCredentials.AgentAccountId(token, home.AgentConfigPath));
    }

    [Fact]
    public void AnUnreadableCliConfigFallsBackToTheJwtSubject()
    {
        using var home = new CursorTestHome();
        Directory.CreateDirectory(Path.GetDirectoryName(home.AgentConfigPath)!);
        File.WriteAllText(home.AgentConfigPath, "{ not json");

        Assert.Equal("auth0|user_JWT", CursorCredentials.AgentAccountId(CursorFixtures.LiveJwt(), home.AgentConfigPath));
    }

    [Fact]
    public void AnExpiredAgentTokenKeepsTheLastReading()
    {
        using var home = new CursorTestHome();
        var token = CursorFixtures.Jwt("auth0|user_JWT", exp: 1);

        var exception = Assert.Throws<ReaderException>(
            () => CursorCredentials.SessionFromAgentToken(token, home.AgentConfigPath, Now));

        Assert.Equal(ReaderErrorKind.CredentialExpired, exception.Error.Kind);
    }

    [Fact]
    public void ExpiryIsTheJwtsOwnExpClaim()
    {
        var exp = Now.ToUnixTimeSeconds();
        var token = CursorFixtures.Jwt("auth0|user_JWT", exp);

        Assert.False(CursorCredentials.AgentTokenIsExpired(token, Now.AddSeconds(-1)));
        Assert.True(CursorCredentials.AgentTokenIsExpired(token, Now));
        Assert.True(CursorCredentials.AgentTokenIsExpired(token, Now.AddSeconds(1)));

        // No exp to judge by is not expired: the server is the one that validates.
        Assert.False(CursorCredentials.AgentTokenIsExpired("opaque", Now));
    }

    [Fact]
    public void AnAgentTokenIsTrimmedAndABlankOneIsSignedOut()
    {
        using var home = new CursorTestHome();
        var token = CursorFixtures.LiveJwt();

        Assert.Equal(token, CursorCredentials.SessionFromAgentToken($"  {token}\n", home.AgentConfigPath, Now).AccessToken);

        var exception = Assert.Throws<ReaderException>(
            () => CursorCredentials.SessionFromAgentToken(" \n", home.AgentConfigPath, Now));
        Assert.Equal(ReaderErrorKind.NeedsAuth, exception.Error.Kind);
    }

    [Fact]
    public void AnAgentTokenWithNoAccountAnywhereIsSignedOut()
    {
        using var home = new CursorTestHome();

        var exception = Assert.Throws<ReaderException>(
            () => CursorCredentials.SessionFromAgentToken("opaque-not-a-jwt", home.AgentConfigPath, Now));

        Assert.Equal(ReaderErrorKind.NeedsAuth, exception.Error.Kind);
    }

    [Fact]
    public void TheAgentAccountReadsTheEmailFromTheCliConfig()
    {
        using var home = new CursorTestHome();
        home.WriteAgentConfig(authId: "auth0|user_CLI", userId: 1, email: "cli@example.com");

        var account = CursorCredentials.AgentAccount(home.AgentConfigPath);

        Assert.NotNull(account);
        Assert.Equal("cli@example.com", account.Label);
        Assert.Equal("cursor-agent", account.Source);
        Assert.Null(account.Plan);
    }

    [Fact]
    public void AnAgentConfigWithNeitherEmailNorAuthIdIsNoAccount()
    {
        using var home = new CursorTestHome();
        home.WriteAgentConfig(authId: null, userId: 7, email: null);

        Assert.Null(CursorCredentials.AgentAccount(home.AgentConfigPath));
    }

    [Fact]
    public void TheEditorAccountIsTheCachedEmailAndPlan()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "a", email: "editor@example.com", plan: "pro");
        home.WriteAgentConfig(authId: "auth0|user_CLI", userId: 1, email: "cli@example.com");

        var account = CursorCredentials.Account(home.StorePath, home.AgentConfigPath);

        Assert.NotNull(account);
        Assert.Equal("editor@example.com", account.Label);
        Assert.Equal("pro", account.Plan);
        Assert.Equal("Cursor", account.Source);
    }

    /// <summary>A machine with only <c>cursor-agent</c> has no <c>cachedEmail</c> row.</summary>
    [Fact]
    public void WithoutAnEditorEmailTheAccountIsTheAgents()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "a");
        home.WriteAgentConfig(authId: "auth0|user_CLI", userId: 1, email: "cli@example.com");

        var account = CursorCredentials.Account(home.StorePath, home.AgentConfigPath);

        Assert.NotNull(account);
        Assert.Equal("cli@example.com", account.Label);
        Assert.Equal("cursor-agent", account.Source);
    }

    [Fact]
    public void NoStoreAndNoConfigIsNoAccount()
    {
        using var home = new CursorTestHome();

        Assert.Null(CursorCredentials.Account(home.StorePath, home.AgentConfigPath));
    }

    /// <summary>
    /// A signed-in editor wins so a laptop with both tools cannot flip accounts depending on which
    /// file happened to be read.
    /// </summary>
    [Fact]
    public void TheEditorSessionIsPreferredOverTheAgent()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: "editor-tok", authId: "auth0|user_EDITOR");
        home.WriteAgentConfig(authId: "auth0|user_CLI", userId: 1, email: "cli@example.com");

        var credentials = CursorCredentials.Load(home.StorePath, CursorFixtures.LiveJwt(), home.AgentConfigPath, Now);

        Assert.Equal("WorkosCursorSessionToken=auth0|user_EDITOR::editor-tok", credentials.SessionCookie);
    }

    [Fact]
    public void AMissingEditorFallsThroughToTheAgent()
    {
        using var home = new CursorTestHome();
        var token = CursorFixtures.LiveJwt();
        home.WriteAgentConfig(authId: "auth0|user_CLI", userId: 1, email: "cli@example.com");

        var credentials = CursorCredentials.Load(home.StorePath, token, home.AgentConfigPath, Now);

        Assert.Equal("auth0|user_CLI", credentials.AccountId);
        Assert.Equal(token, credentials.AccessToken);
    }

    [Fact]
    public void ASignedOutEditorAlsoFallsThroughToTheAgent()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: string.Empty, email: "old@example.com");
        home.WriteAgentConfig(authId: "auth0|user_CLI", userId: 1, email: "cli@example.com");

        var credentials = CursorCredentials.Load(home.StorePath, CursorFixtures.LiveJwt(), home.AgentConfigPath, Now);

        Assert.Equal("auth0|user_CLI", credentials.AccountId);
    }

    [Fact]
    public void TheSubjectIsReadFromTheAccessTokenJwt()
    {
        Assert.Equal("auth0|user_ABC", CursorCredentials.Subject(CursorFixtures.LiveJwt("auth0|user_ABC")));
        Assert.Null(CursorCredentials.Subject("only-one-part"));
        Assert.Null(CursorCredentials.Subject("a.!!!not-base64!!!.c"));
    }
}
