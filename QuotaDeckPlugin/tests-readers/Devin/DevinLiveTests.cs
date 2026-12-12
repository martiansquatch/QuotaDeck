namespace QuotaDeck.Readers.Tests.Devin;

using QuotaDeck.Core.Model;
using QuotaDeck.Core.Policy;
using QuotaDeck.Core.Readers;
using QuotaDeck.Core.Settings;
using QuotaDeck.Readers.Devin;
using QuotaDeck.Readers.Shared;
using QuotaDeck.Readers.Tests.Support;
using Xunit.Abstractions;

/// <summary>
/// The live read: the real reader, the real transport, this machine's own Devin Desktop store or
/// Devin CLI file, read-only. Skipped unless <c>QUOTADECK_LIVE_DEVIN=1</c> — the counterpart of
/// Codenotch's <c>testLiveDevinUsageWhenExplicitlyEnabled</c> (<c>CODENOTCH_TEST_DEVIN_LIVE</c>) —
/// so an ordinary run never opens a credential or touches the network.
///
/// It asserts only that an Ok snapshot with a headline came back, and reports which window ids
/// arrived — never percentages, dates, balances, addresses or keys.
/// </summary>
public sealed class DevinLiveTests
{
    private readonly ITestOutputHelper _output;

    public DevinLiveTests(ITestOutputHelper output) => this._output = output;

    [DevinLiveFact]
    public async Task TheRealSessionAnswersWithAReading()
    {
        var context = new ReaderContext
        {
            Config = new ReaderConfig(),
            StateStore = new InMemoryReaderStateStore(),
            TimeProvider = TimeProvider.System,
            DataDirectory = Path.Combine(Path.GetTempPath(), "quotadeck-live-devin"),
            Http = new HttpClientTransport(),
            Process = new FakeProcessRunner(),
        };

        var snapshot = await new DevinModule().CreateReader(context).FetchAsync(Freshness.FromSource);

        this._output.WriteLine($"live: status {snapshot.Status.Kind}");
        this._output.WriteLine($"live: windows {string.Join(", ", snapshot.Windows.Select(window => window.Id))}");
        Assert.Equal(ProviderStatusKind.Ok, snapshot.Status.Kind);
        Assert.NotNull(snapshot.Headline);
    }
}

/// <summary>Skips the live test unless <c>QUOTADECK_LIVE_DEVIN=1</c>, the same gate shape as the Claude live test.</summary>
public sealed class DevinLiveFactAttribute : FactAttribute
{
    public DevinLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QUOTADECK_LIVE_DEVIN") != "1")
        {
            this.Skip = "live test: set QUOTADECK_LIVE_DEVIN=1 to read this machine's Devin session";
        }
    }
}
