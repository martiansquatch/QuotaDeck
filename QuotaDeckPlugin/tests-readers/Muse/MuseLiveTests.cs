namespace QuotaDeck.Readers.Tests.Muse;

using QuotaDeck.Core.Model;
using QuotaDeck.Core.Policy;
using QuotaDeck.Core.Readers;
using QuotaDeck.Core.Settings;
using QuotaDeck.Readers.Muse;
using QuotaDeck.Readers.Shared;

/// <summary>
/// The live read: the real reader, the real transport, the real login keychain and this machine's
/// own Muse CLI login — Codenotch's <c>testLiveQuotaWhenExplicitlyEnabled</c>. Skipped unless
/// <c>QUOTADECK_LIVE_MUSE=1</c>, because it reads a real credential and spends one small metered
/// request (~30 tokens). It asserts only that both percentages came back; nothing about the
/// account, and no figure, is printed or recorded.
/// </summary>
public sealed class MuseLiveTests
{
    [MuseLiveFact]
    public async Task LiveQuotaCarriesBothPercentages()
    {
        var context = new ReaderContext
        {
            Config = new ReaderConfig(),
            StateStore = new InMemoryReaderStateStore(),
            TimeProvider = TimeProvider.System,
            DataDirectory = Path.Combine(Path.GetTempPath(), "quotadeck-live-muse"),
            Http = new HttpClientTransport(),
            Process = new ProcessRunner(),
        };

        var snapshot = await new MuseModule().CreateReader(context).FetchAsync(Freshness.FromSource);

        Assert.Equal(ProviderStatusKind.Ok, snapshot.Status.Kind);
        Assert.NotNull(snapshot.UsedFraction);
        Assert.NotNull(snapshot.WeeklyFraction);
    }
}

/// <summary>A fact that runs only when <c>QUOTADECK_LIVE_MUSE=1</c>.</summary>
public sealed class MuseLiveFactAttribute : FactAttribute
{
    public MuseLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QUOTADECK_LIVE_MUSE") != "1")
        {
            this.Skip = "live test: set QUOTADECK_LIVE_MUSE=1 to read the real Muse login (spends ~30 tokens)";
        }
    }
}
