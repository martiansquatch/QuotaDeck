namespace QuotaDeck.Readers.Tests.Devin;

using QuotaDeck.Core.Model;
using QuotaDeck.Core.Policy;
using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Devin;
using QuotaDeck.Readers.Shared;

/// <summary>
/// The provider-module surface of Codenotch <c>Sources/Providers/DevinLocalProvider.swift</c>:
/// identity (lines 10-12) and <c>isVisibleWhenAbsent</c> (lines 28-30) as the "not installed"
/// probe, plus the host's reflection scan finding the module.
/// </summary>
public class DevinModuleTests
{
    [Fact]
    public void IdentityAndPaletteAreDevin()
    {
        var module = new DevinModule();

        Assert.Equal("devin", module.ProviderId);
        Assert.Equal("Devin", module.DisplayName);
        Assert.Equal(new ProviderPalette(0x7B, 0x61, 0xFF), module.Palette);
    }

    [Fact]
    public void TheHostsScanFindsTheModule()
    {
        var modules = ProviderModules.Discover(typeof(HttpClientTransport).Assembly);

        Assert.Contains(modules, module => module is DevinModule && module.ProviderId == "devin");
    }

    [Fact]
    public void IsPresentFollowsEitherSourceFile()
    {
        using var home = new DevinTestHome();
        var module = new DevinModule { HomeDirectory = home.Root };
        var context = DevinTestReader.Context(new DevinEndpoint());

        // Neither file: "not installed".
        Assert.False(module.IsPresent(context));

        home.WriteCli(string.Empty);
        Assert.True(module.IsPresent(context));

        File.Delete(home.CliPath);
        home.WriteDatabase(authStatus: null);
        Assert.True(module.IsPresent(context));
    }

    [Fact]
    public async Task CreateReaderReadsTheModulesHome()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase();
        var endpoint = new DevinEndpoint();
        endpoint.Respond(System.Net.HttpStatusCode.OK, DevinTestReader.Recorded);
        var module = new DevinModule { HomeDirectory = home.Root };

        var reader = module.CreateReader(DevinTestReader.Context(endpoint));
        var snapshot = await reader.FetchAsync(Freshness.Standard);

        Assert.Equal("devin", reader.Id);
        Assert.Equal("Devin", reader.DisplayName);
        Assert.Equal(ProviderStatusKind.Ok, snapshot.Status.Kind);
        Assert.Equal("user@example.com", snapshot.AccountLabel);
    }

    [Fact]
    public async Task AnInstalledButSignedOutMachineReadsAsNeedsAuth()
    {
        using var home = new DevinTestHome();
        home.WriteDatabase(authStatus: null);
        var endpoint = new DevinEndpoint();
        var module = new DevinModule { HomeDirectory = home.Root };

        Assert.True(module.IsPresent(DevinTestReader.Context(endpoint)));
        var snapshot = await module.CreateReader(DevinTestReader.Context(endpoint)).FetchAsync(Freshness.Standard);

        Assert.Equal(ProviderStatusKind.NeedsAuth, snapshot.Status.Kind);
        Assert.Equal(0, endpoint.RequestCount);
    }
}
