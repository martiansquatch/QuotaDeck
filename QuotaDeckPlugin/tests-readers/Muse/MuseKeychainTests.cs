namespace QuotaDeck.Readers.Tests.Muse;

using System.Text;
using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Muse;
using QuotaDeck.Readers.Shared;
using QuotaDeck.Readers.Tests.Claude;
using QuotaDeck.Readers.Tests.Support;

/// <summary>
/// The CLI's minted API key: which item is read, what each failure turns into, and how rarely the
/// data read happens. Ported from Codenotch <c>Tests/MuseUsageTests.swift</c>
/// (<c>MuseKeychainTests</c>) and the failure mapping of
/// <c>Sources/Providers/MuseCredentials.swift</c> (<c>read(interactive:)</c>, lines 70-98), on the
/// shared scripted keychain.
/// </summary>
public class MuseKeychainTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private readonly FakeKeychain _keychain = new();

    private readonly FakeProcessRunner _process = new();

    private readonly FakeClock _clock = new(Now);

    private MuseKeychain Keychain() => new(this._keychain, this._process, this._clock);

    private static async Task<ReaderErrorKind> FailureOf(Task task)
    {
        var error = await Assert.ThrowsAsync<ReaderException>(() => task);
        return error.Error.Kind;
    }

    [Fact]
    public async Task LoadCachesUntilForgotten()
    {
        this._keychain.Add(MuseFixtures.Service, MuseFixtures.Secret("k"), Now, MuseFixtures.Account);
        var keychain = this.Keychain();

        Assert.Equal("k", await keychain.LoadAsync());
        Assert.Equal("k", await keychain.LoadAsync());
        Assert.Equal(1, this._keychain.ReadCount);

        keychain.ForgetCached();
        Assert.Equal("k", await keychain.LoadAsync());
        Assert.Equal(2, this._keychain.ReadCount);
    }

    [Fact]
    public async Task ARemintedItemIsReadAgain()
    {
        var item = this._keychain.Add(MuseFixtures.Service, MuseFixtures.Secret("old"), Now, MuseFixtures.Account);
        var keychain = this.Keychain();
        Assert.Equal("old", await keychain.LoadAsync());

        // The CLI re-mints into the same item; the held copy is only replaced once the server
        // rejects it (the key never expires on a clock).
        item.Data = MuseFixtures.Secret("new");
        item.Modified = Now.AddMinutes(1);
        Assert.Equal("old", await keychain.LoadAsync());

        keychain.ForgetCached();
        Assert.Equal("new", await keychain.LoadAsync());
    }

    [Fact]
    public async Task TheNewestItemUnderTheCliAccountWins()
    {
        this._keychain.Add(MuseFixtures.Service, MuseFixtures.Secret("older"), Now.AddDays(-1), MuseFixtures.Account);
        this._keychain.Add(MuseFixtures.Service, MuseFixtures.Secret("newer"), Now, MuseFixtures.Account);
        this._keychain.Add(MuseFixtures.Service, MuseFixtures.Secret("someone-else"), Now.AddDays(1), "other");

        Assert.Equal("newer", await this.Keychain().LoadAsync());
    }

    [Fact]
    public async Task NoItemNeedsAuth()
    {
        Assert.Equal(ReaderErrorKind.NeedsAuth, await FailureOf(this.Keychain().LoadAsync()));
        Assert.Equal(0, this._keychain.ReadCount);
    }

    [Fact]
    public async Task AnUnreadableSecretNeedsAuth()
    {
        this._keychain.Add(MuseFixtures.Service, Encoding.UTF8.GetBytes("""{"access_token":"x"}"""), Now, MuseFixtures.Account);

        Assert.Equal(ReaderErrorKind.NeedsAuth, await FailureOf(this.Keychain().LoadAsync()));
    }

    [Fact]
    public async Task ARefusalIsRescuedThroughTheSecurityTool()
    {
        var item = this._keychain.Add(MuseFixtures.Service, MuseFixtures.Secret("ignored"), Now, MuseFixtures.Account);
        item.ReadStatus = KeychainStatus.InteractionNotAllowed;
        this._process.Respond(
            "/usr/bin/security",
            0,
            Encoding.UTF8.GetString(MuseFixtures.Secret("rescued")) + "\n",
            arguments: ["find-generic-password", "-a", MuseFixtures.Account, "-s", MuseFixtures.Service, "-w"]);

        Assert.Equal("rescued", await this.Keychain().LoadAsync());
        Assert.Single(this._process.Requests);
    }

    /// <summary>
    /// A refusal the rescue cannot get past is a real "no", and the only permanent failure: it is
    /// not asked again while the item has not moved.
    /// </summary>
    [Fact]
    public async Task AnUnrescuedRefusalIsAccessDeniedAndIsNotAskedAgain()
    {
        var item = this._keychain.Add(MuseFixtures.Service, MuseFixtures.Secret("k"), Now, MuseFixtures.Account);
        item.ReadStatus = KeychainStatus.AuthFailed;
        var keychain = this.Keychain();

        Assert.Equal(ReaderErrorKind.AccessDenied, await FailureOf(keychain.LoadAsync()));
        this._clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(ReaderErrorKind.AccessDenied, await FailureOf(keychain.LoadAsync()));
        Assert.Equal(1, this._keychain.ReadCount);
    }

    [Fact]
    public async Task DarkWakeIsNotRightNowAndIsRetriedAfterTheWindow()
    {
        var item = this._keychain.Add(MuseFixtures.Service, MuseFixtures.Secret("k"), Now, MuseFixtures.Account);
        item.ReadStatus = KeychainStatus.InDarkWake;
        var keychain = this.Keychain();

        Assert.Equal(ReaderErrorKind.CredentialExpired, await FailureOf(keychain.LoadAsync()));
        Assert.Empty(this._process.Requests);

        item.ReadStatus = KeychainStatus.Success;
        Assert.Equal(ReaderErrorKind.CredentialExpired, await FailureOf(keychain.LoadAsync()));
        Assert.Equal(1, this._keychain.ReadCount);

        this._clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal("k", await keychain.LoadAsync());
    }
}
