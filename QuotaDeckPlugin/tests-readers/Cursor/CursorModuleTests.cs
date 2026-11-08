namespace QuotaDeck.Readers.Tests.Cursor;

using System.Text;
using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Cursor;
using QuotaDeck.Readers.Shared;
using QuotaDeck.Readers.Tests.Claude;
using QuotaDeck.Readers.Tests.Support;

/// <summary>
/// The provider module: who it says it is, that the plugin's scan finds it, and the cheap presence
/// probe that decides between "not installed" and a reader. The probe never reads a secret — the
/// keychain is asked for attributes only.
/// </summary>
public class CursorModuleTests
{
    private static ReaderContext Context() =>
        CursorFixtures.Context(new FakeTransport(), new InMemoryReaderStateStore(), new FakeClock(CursorFixtures.Now));

    private static CursorModule Module(CursorTestHome home, FakeKeychain? keychain = null, string? path = "") => new()
    {
        HomeDirectory = home.Root,
        Keychain = keychain ?? new FakeKeychain(),
        Applications = [Path.Combine(home.Root, "Applications")],
        PathEnvironment = path,
    };

    [Fact]
    public void TheIdentityIsTheOneTheKeyExpects()
    {
        var module = new CursorModule();

        Assert.Equal("cursor", module.ProviderId);
        Assert.Equal("Cursor", module.DisplayName);
        Assert.Equal(new ProviderPalette(0xE3, 0xE3, 0xE3), module.Palette);
    }

    /// <summary>The plugin has no registration list: the readers assembly scan is the registration.</summary>
    [Fact]
    public void ThePluginsScanFindsIt()
    {
        var modules = ProviderModules.Discover(typeof(CursorModule).Assembly);

        Assert.Contains(modules, module => module is CursorModule && module.ProviderId == "cursor");
    }

    [Fact]
    public void CreateReaderBuildsTheCursorReader()
    {
        using var home = new CursorTestHome();

        var reader = Module(home).CreateReader(Context());

        Assert.IsType<CursorReader>(reader);
        Assert.Equal("cursor", reader.Id);
        Assert.Equal("Cursor", reader.DisplayName);
    }

    [Fact]
    public void AnEmptyMachineIsNotPresent()
    {
        using var home = new CursorTestHome();

        Assert.False(Module(home).IsPresent(Context()));
    }

    [Fact]
    public void TheEditorStoreMakesItPresent()
    {
        using var home = new CursorTestHome();
        home.WriteEditorStore(token: null);

        Assert.True(Module(home).IsPresent(Context()));
    }

    [Fact]
    public void TheCliConfigMakesItPresent()
    {
        using var home = new CursorTestHome();
        home.WriteAgentConfig(authId: "a", userId: null, email: null);

        Assert.True(Module(home).IsPresent(Context()));
    }

    [Fact]
    public void AnInstalledEditorMakesItPresent()
    {
        using var home = new CursorTestHome();
        Directory.CreateDirectory(Path.Combine(home.Root, "Applications", "Cursor.app"));

        Assert.True(Module(home).IsPresent(Context()));
    }

    [Fact]
    public void TheCliOnPathMakesItPresent()
    {
        using var home = new CursorTestHome();
        var bin = Path.Combine(home.Root, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "cursor-agent"), string.Empty);

        Assert.True(Module(home, path: bin).IsPresent(Context()));
    }

    [Fact]
    public void AnAgentKeychainItemMakesItPresentWithoutReadingIt()
    {
        using var home = new CursorTestHome();
        var keychain = new FakeKeychain();
        keychain.AddAgentToken("secret");

        Assert.True(Module(home, keychain).IsPresent(Context()));
        Assert.Equal(0, keychain.ReadCount);
    }

    [Fact]
    public void AnUnrelatedKeychainItemDoesNot()
    {
        using var home = new CursorTestHome();
        var keychain = new FakeKeychain();
        keychain.Add("Claude Code-credentials", Encoding.UTF8.GetBytes("x"), CursorFixtures.Now, CursorAgentKeychain.Account);

        Assert.False(Module(home, keychain).IsPresent(Context()));
    }
}
