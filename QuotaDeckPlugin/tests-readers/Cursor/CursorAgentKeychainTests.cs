namespace QuotaDeck.Readers.Tests.Cursor;

using System.Text;
using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Cursor;
using QuotaDeck.Readers.Shared;
using QuotaDeck.Readers.Tests.Claude;
using QuotaDeck.Readers.Tests.Support;

/// <summary>
/// The <c>cursor-agent</c> token in the login keychain, read through the shared scripted keychain:
/// the newest item wins, each refusal status keeps its own meaning, and the cache asks the keychain
/// again only when the item has moved or the server rejected the copy in hand.
///
/// Port of the read half of Codenotch <c>CursorAgentKeychain</c>
/// (<c>Sources/Providers/CursorCredentials.swift</c>) — Swift's tests reach it only through the
/// injected-token loader, so these pin its status mapping directly.
/// </summary>
public class CursorAgentKeychainTests
{
    private static CursorAgentKeychain Agent(FakeKeychain keychain, FakeClock? clock = null) =>
        new(keychain, clock ?? new FakeClock(CursorFixtures.Now));

    [Fact]
    public void NoItemIsSignedOut()
    {
        var keychain = new FakeKeychain();

        var exception = Assert.Throws<ReaderException>(() => Agent(keychain).Read());

        Assert.Equal(ReaderErrorKind.NeedsAuth, exception.Error.Kind);
        Assert.Equal(0, keychain.ReadCount);
    }

    [Fact]
    public void TheItemIsLookedUpByItsServiceAndAccount()
    {
        var keychain = new FakeKeychain();
        keychain.Add(CursorAgentKeychain.Service, Encoding.UTF8.GetBytes("wrong-account"), CursorFixtures.Now, account: "someone-else");
        keychain.Add("another-service", Encoding.UTF8.GetBytes("wrong-service"), CursorFixtures.Now, CursorAgentKeychain.Account);
        keychain.AddAgentToken("right-token");

        Assert.Equal("right-token", Agent(keychain).Read());
        Assert.Equal(["cursor-access-token"], keychain.Enumerations.Distinct());
    }

    [Fact]
    public void TheNewestItemWinsAndIsTrimmed()
    {
        var keychain = new FakeKeychain();
        keychain.AddAgentToken("older", CursorFixtures.Now.AddDays(-3));
        keychain.AddAgentToken("  newer\n", CursorFixtures.Now.AddDays(-1));

        Assert.Equal("newer", Agent(keychain).Read());
    }

    [Theory]
    [InlineData(KeychainStatus.AuthFailed, ReaderErrorKind.AccessDenied)]
    [InlineData(KeychainStatus.UserCanceled, ReaderErrorKind.AccessDenied)]
    [InlineData(KeychainStatus.InteractionNotAllowed, ReaderErrorKind.AccessDenied)]
    [InlineData(KeychainStatus.InDarkWake, ReaderErrorKind.CredentialExpired)]
    [InlineData(KeychainStatus.AuthorizationInternal, ReaderErrorKind.CredentialExpired)]
    [InlineData(KeychainStatus.ItemNotFound, ReaderErrorKind.NeedsAuth)]
    [InlineData(-1, ReaderErrorKind.NeedsAuth)]
    public void EachFailureStatusKeepsItsMeaning(int status, ReaderErrorKind expected)
    {
        var keychain = new FakeKeychain();
        keychain.AddAgentToken("token").ReadStatus = status;

        var exception = Assert.Throws<ReaderException>(() => Agent(keychain).Read());

        Assert.Equal(expected, exception.Error.Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n")]
    public void AnEmptyItemIsSignedOut(string stored)
    {
        var keychain = new FakeKeychain();
        keychain.AddAgentToken(stored);

        Assert.Equal(ReaderErrorKind.NeedsAuth, Assert.Throws<ReaderException>(() => Agent(keychain).Read()).Error.Kind);
    }

    [Fact]
    public void BytesThatAreNotUtf8AreSignedOut()
    {
        var keychain = new FakeKeychain();
        keychain.Add(CursorAgentKeychain.Service, [0xFF, 0xFE, 0x80], CursorFixtures.Now, CursorAgentKeychain.Account);

        Assert.Equal(ReaderErrorKind.NeedsAuth, Assert.Throws<ReaderException>(() => Agent(keychain).Read()).Error.Kind);
    }

    [Fact]
    public async Task AnUnchangedItemIsReadOnce()
    {
        var keychain = new FakeKeychain();
        keychain.AddAgentToken(CursorFixtures.LiveJwt());
        var agent = Agent(keychain);

        await agent.LoadAsync();
        await agent.LoadAsync();
        await agent.LoadAsync();

        Assert.Equal(1, keychain.ReadCount);
    }

    /// <summary>
    /// An aged-out token whose item has not moved cannot become a different token by asking again —
    /// the cache hands back what it holds and the caller judges the expiry.
    /// </summary>
    [Fact]
    public async Task AnExpiredTokenIsNotReReadUntilTheItemMoves()
    {
        var keychain = new FakeKeychain();
        var item = keychain.AddAgentToken(CursorFixtures.Jwt("auth0|user_JWT", exp: 1));
        var agent = Agent(keychain);

        await agent.LoadAsync();
        await agent.LoadAsync();
        Assert.Equal(1, keychain.ReadCount);

        var fresh = CursorFixtures.LiveJwt();
        item.Data = Encoding.UTF8.GetBytes(fresh);
        item.Modified = CursorFixtures.Now;

        Assert.Equal(fresh, await agent.LoadAsync());
        Assert.Equal(2, keychain.ReadCount);
    }

    [Fact]
    public async Task ForgettingSendsTheNextLoadToTheKeychain()
    {
        var keychain = new FakeKeychain();
        keychain.AddAgentToken(CursorFixtures.LiveJwt());
        var agent = Agent(keychain);

        await agent.LoadAsync();
        agent.ForgetCached();
        await agent.LoadAsync();

        Assert.Equal(2, keychain.ReadCount);
    }

    /// <summary>
    /// Swift builds this cache without <c>isPermanentFailure</c>, so even a refusal is a failure that
    /// waits out the five-minute retry window and is then asked again.
    /// </summary>
    [Fact]
    public async Task ARefusalIsRememberedForTheRetryWindowThenAskedAgain()
    {
        var keychain = new FakeKeychain();
        var item = keychain.AddAgentToken(CursorFixtures.LiveJwt());
        item.ReadStatus = KeychainStatus.InteractionNotAllowed;
        var clock = new FakeClock(CursorFixtures.Now);
        var agent = Agent(keychain, clock);

        await Assert.ThrowsAsync<ReaderException>(agent.LoadAsync);
        var replay = await Assert.ThrowsAsync<ReaderException>(agent.LoadAsync);
        Assert.Equal(ReaderErrorKind.AccessDenied, replay.Error.Kind);
        Assert.Equal(1, keychain.ReadCount);

        item.ReadStatus = KeychainStatus.Success;
        clock.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(CursorFixtures.LiveJwt(), await agent.LoadAsync());
        Assert.Equal(2, keychain.ReadCount);
    }
}
