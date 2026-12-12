namespace QuotaDeck.Readers.Tests.Cursor;

using QuotaDeck.Core.Model;
using QuotaDeck.Core.Policy;
using QuotaDeck.Core.Readers;
using QuotaDeck.Core.Settings;
using QuotaDeck.Readers.Cursor;
using QuotaDeck.Readers.Shared;
using QuotaDeck.Readers.Tests.Support;
using Xunit.Abstractions;

/// <summary>
/// The one test that reads this machine: the real reader, the real transport, Cursor's real store
/// and the real keychain — all strictly read-only. Skipped unless <c>QUOTADECK_LIVE_CURSOR=1</c>, so
/// an ordinary run never touches the network, the store or the keychain.
///
/// It asserts only that a snapshot came back with the window its headline names. What it reports is
/// which session the reader would borrow and which window ids arrived — never percentages, dates,
/// addresses, tokens or account ids.
/// </summary>
public sealed class CursorLiveTests
{
    private readonly ITestOutputHelper _output;

    public CursorLiveTests(ITestOutputHelper output) => this._output = output;

    [CursorLiveFact]
    public async Task TheRealMachineServesACursorSnapshot()
    {
        var home = CursorCredentials.HomeDirectory;
        var source = File.Exists(CursorCredentials.StorePath(home)) ? "editor store (or cursor-agent fallback)" : "cursor-agent";

        var reader = new CursorReader(new ReaderContext
        {
            Config = new ReaderConfig(),
            StateStore = new InMemoryReaderStateStore(),
            TimeProvider = TimeProvider.System,
            DataDirectory = Path.Combine(Path.GetTempPath(), "quotadeck-cursor-live-" + Guid.NewGuid().ToString("N")),
            Http = new HttpClientTransport(),
            Process = new FakeProcessRunner(),
        });

        var snapshot = await reader.FetchAsync(Freshness.FromSource);

        this._output.WriteLine(
            $"live cursor: source={source} status={snapshot.Status.Kind} "
            + $"headline={snapshot.HeadlineId} windows=[{string.Join(", ", snapshot.Windows.Select(window => window.Id))}]");

        Assert.Equal(ProviderStatusKind.Ok, snapshot.Status.Kind);
        Assert.Contains(snapshot.Windows, window => window.Id == snapshot.HeadlineId);
    }
}

/// <summary>A fact that runs only when <c>QUOTADECK_LIVE_CURSOR=1</c>.</summary>
public sealed class CursorLiveFactAttribute : FactAttribute
{
    public CursorLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QUOTADECK_LIVE_CURSOR") != "1")
        {
            this.Skip = "live test: set QUOTADECK_LIVE_CURSOR=1 to read this machine's Cursor session";
        }
    }
}
