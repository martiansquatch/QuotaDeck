namespace QuotaDeck.Readers.Tests.Muse;

using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Muse;
using QuotaDeck.Readers.Tests.Claude;

/// <summary>
/// The provider-module surface of Codenotch <c>Sources/Providers/MuseLocalProvider.swift</c>: the
/// identity, Meta's blue, discovery by the assembly scan, and the "not installed" probe
/// (<c>MuseCredentials.anySourceExists</c>), which never touches the keychain.
/// </summary>
public sealed class MuseModuleTests : IDisposable
{
    private readonly MuseTempHome _home = new();

    public void Dispose() => this._home.Dispose();

    [Fact]
    public void IdentityAndPaletteAreMuse()
    {
        var module = new MuseModule();

        Assert.Equal("muse", module.ProviderId);
        Assert.Equal("Muse", module.DisplayName);
        Assert.Equal(new ProviderPalette(0x08, 0x66, 0xFF), module.Palette);
    }

    [Fact]
    public void TheAssemblyScanFindsTheModule()
    {
        var modules = ProviderModules.Discover(typeof(MuseModule).Assembly);

        Assert.Contains(modules, module => module is MuseModule && module.ProviderId == "muse");
    }

    [Fact]
    public void IsPresentFollowsTheSessionsDirectoryOrTheLoginRecord()
    {
        var keychain = new FakeKeychain();
        var module = new MuseModule { HomeDirectory = this._home.Root, Keychain = keychain };

        Assert.False(module.IsPresent(MuseFixtures.Context()));

        Directory.CreateDirectory(this._home.Sessions);
        Assert.True(module.IsPresent(MuseFixtures.Context()));

        Directory.Delete(this._home.Sessions);
        this._home.Write(".config/muse/auth.json", "{}");
        Assert.True(module.IsPresent(MuseFixtures.Context()));

        // Presence is a file-system question only: no keychain enumeration, no prompt.
        Assert.Empty(keychain.Enumerations);
    }

    [Fact]
    public void CreateReaderBuildsTheMuseReader()
    {
        var reader = new MuseModule { HomeDirectory = this._home.Root, Keychain = new FakeKeychain() }
            .CreateReader(MuseFixtures.Context());

        Assert.IsType<MuseReader>(reader);
        Assert.Equal("muse", reader.Id);
        Assert.Equal("Muse", reader.DisplayName);
    }
}
