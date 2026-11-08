namespace QuotaDeck.Readers.Tests.Muse;

using QuotaDeck.Readers.Muse;

/// <summary>
/// Parsing Muse's session logs: one <c>model_completed</c> event per billed request, counts and
/// timestamps only — no prompt or reply text ever enters a sample. Ported from Codenotch
/// <c>Tests/MuseUsageTests.swift</c> (<c>MuseUsageParsingTests</c>).
/// </summary>
public class MuseUsageParsingTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public void ParsesACompletedModelCall()
    {
        var samples = MuseUsage.Samples(MuseFixtures.Record(At) + "\n");

        var sample = Assert.Single(samples);
        Assert.Equal(At, sample.At);
        Assert.Equal(100, sample.InputTokens);
        Assert.Equal(10, sample.OutputTokens);
        Assert.Equal(2, sample.ReasoningTokens);
        Assert.Equal(0, sample.CachedTokens);
        Assert.Equal(110, sample.TotalTokens);
        Assert.Equal(TimeSpan.FromSeconds(1), sample.Duration);
    }

    [Fact]
    public void SkipsAnythingThatIsNotACompletedCall()
    {
        var lines = new[]
        {
            MuseFixtures.Record(At),
            """{"recorded_at":1800000000000000,"payload_type":"runtime.session","payload":{"kind":"run","event":{"kind":"model_started"}}}""",
            """{"kind":"goal_usage_attribution","record":{"usage_id":"usage-1"}}""",
            "not json at all",
            string.Empty,

            // A usage-shaped object outside a model_completed event is not a request.
            """{"recorded_at":1800000000000000,"payload":{"event":{"kind":"status","usage":{"input_tokens":5,"output_tokens":5}}}}""",
        };

        Assert.Single(MuseUsage.Samples(string.Join("\n", lines)));
    }

    [Fact]
    public void SkipsRecordsWithoutATimestamp()
    {
        const string line = """{"payload_type":"runtime.session","payload":{"kind":"run","event":{"kind":"model_completed","usage":{"input_tokens":5,"output_tokens":5}}}}""";

        Assert.Empty(MuseUsage.Samples(line));
    }

    [Fact]
    public void MissingCountsReadAsZero()
    {
        const string line = """{"recorded_at":1800000000000000,"payload_type":"runtime.session","payload":{"kind":"run","event":{"kind":"model_completed","usage":{"input_tokens":5}}}}""";

        var sample = Assert.Single(MuseUsage.Samples(line));
        Assert.Equal(5, sample.TotalTokens);
        Assert.Equal(0, sample.OutputTokens);
        Assert.Null(sample.Duration);
    }

    [Fact]
    public void MentionsOfTheEventElsewhereAreNotRequests()
    {
        // The prefilter looks for the event name; only a real event decodes.
        const string line = """{"recorded_at":1800000000000000,"payload_type":"transcript","payload":{"text":"the model_completed event fired twice"}}""";

        Assert.Empty(MuseUsage.Samples(line));
    }

    /// <summary>
    /// Swift's Decodable fails the whole record on a mistyped field it declares; the port skips
    /// the line the same way rather than reading half of it.
    /// </summary>
    [Fact]
    public void AMistypedFieldSkipsTheLine()
    {
        const string stringTimestamp = """{"recorded_at":"1800000000000000","payload":{"event":{"kind":"model_completed","usage":{"input_tokens":5}}}}""";
        const string stringCount = """{"recorded_at":1800000000000000,"payload":{"event":{"kind":"model_completed","usage":{"input_tokens":"5"}}}}""";

        Assert.Empty(MuseUsage.Samples(stringTimestamp + "\n" + stringCount));
    }
}

/// <summary>
/// The incremental scan of <c>~/.local/share/muse/sessions</c>. Ported from Codenotch
/// <c>Tests/MuseUsageTests.swift</c> (<c>MuseUsageLogTests</c>) on a temp directory.
/// </summary>
public sealed class MuseUsageLogTests : IDisposable
{
    private readonly MuseTempHome _root = new();

    public void Dispose() => this._root.Dispose();

    private string Sessions => Path.Combine(this._root.Root, "sessions");

    [Fact]
    public void CollectsSessionsAndSubagentsSkippingViewsAndStrays()
    {
        var now = DateTimeOffset.UtcNow;
        this._root.Write("sessions/2026/09/25/aaa/session.jsonl", MuseFixtures.Record(now) + "\n");
        this._root.Write("sessions/2026/09/25/aaa/subagent/bbb/session.jsonl", MuseFixtures.Record(now, input: 50) + "\n");

        // The materialised views are binary projections, not logs.
        this._root.Write("sessions/.msp-view-v1/aaa/session.jsonl", MuseFixtures.Record(now, input: 999) + "\n");

        // Only session logs count, whatever else lands beside them.
        this._root.Write("sessions/2026/09/25/aaa/cli-x.log", MuseFixtures.Record(now, input: 999) + "\n");

        var samples = new MuseUsageLog().Scan(this.Sessions, now);

        Assert.Equal(new long[] { 50, 100 }, samples.Select(sample => sample.InputTokens).Order());
    }

    [Fact]
    public void ReadsOnlyAppendsAndHoldsPartialLines()
    {
        var now = DateTimeOffset.UtcNow;
        var path = this._root.Write("sessions/2026/09/25/aaa/session.jsonl", MuseFixtures.Record(now) + "\n");
        var log = new MuseUsageLog();
        Assert.Single(log.Scan(this.Sessions, now));

        // An unterminated line is still being written: hold it, don't parse it.
        var next = MuseFixtures.Record(now, input: 50);
        MuseTempHome.Append(path, next[..60]);
        Assert.Single(log.Scan(this.Sessions, now));

        MuseTempHome.Append(path, next[60..] + "\n");
        var samples = log.Scan(this.Sessions, now);
        Assert.Equal(new long[] { 50, 100 }, samples.Select(sample => sample.InputTokens).Order());
    }

    [Fact]
    public void RescansFilesThatShrank()
    {
        var now = DateTimeOffset.UtcNow;
        var path = this._root.Write(
            "sessions/2026/09/25/aaa/session.jsonl",
            MuseFixtures.Record(now) + "\n" + MuseFixtures.Record(now, input: 50) + "\n");
        var log = new MuseUsageLog();
        Assert.Equal(2, log.Scan(this.Sessions, now).Count);

        File.WriteAllText(path, MuseFixtures.Record(now, input: 7) + "\n");
        var samples = log.Scan(this.Sessions, now);

        Assert.Equal(new long[] { 7 }, samples.Select(sample => sample.InputTokens));
    }

    [Fact]
    public void SkipsFilesUntouchedPastTheWindow()
    {
        var now = DateTimeOffset.UtcNow;
        this._root.Write(
            "sessions/2026/09/25/aaa/session.jsonl",
            MuseFixtures.Record(now) + "\n",
            mtime: now.AddDays(-40));

        Assert.Empty(new MuseUsageLog().Scan(this.Sessions, now));
    }

    [Fact]
    public void PrunesSamplesPastTheWindow()
    {
        var now = DateTimeOffset.UtcNow;
        this._root.Write(
            "sessions/2026/09/25/aaa/session.jsonl",
            MuseFixtures.Record(now.AddDays(-50), input: 999) + "\n" + MuseFixtures.Record(now) + "\n");

        var samples = new MuseUsageLog().Scan(this.Sessions, now);

        Assert.Equal(new long[] { 100 }, samples.Select(sample => sample.InputTokens));
    }

    /// <summary>Deleted sessions take their samples with them; a missing root reads as nothing.</summary>
    [Fact]
    public void DeletedSessionsAndAMissingRootReadAsNothing()
    {
        var now = DateTimeOffset.UtcNow;
        var path = this._root.Write("sessions/2026/09/25/aaa/session.jsonl", MuseFixtures.Record(now) + "\n");
        var log = new MuseUsageLog();
        Assert.Single(log.Scan(this.Sessions, now));

        File.Delete(path);
        Assert.Empty(log.Scan(this.Sessions, now));
        Assert.Empty(log.Scan(Path.Combine(this._root.Root, "nowhere"), now));
    }
}

/// <summary>
/// Per-day totals, streaks and today's count rows. Ported from Codenotch
/// <c>Tests/MuseUsageTests.swift</c> (<c>MuseAggregationTests</c>) with a UTC zone.
/// </summary>
public class MuseAggregationTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private static readonly DateTimeOffset Today = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static MuseSample Sample(int daysAgo, long input, long output = 10, long reasoning = 0, double? duration = null) =>
        new(
            Today.AddDays(-daysAgo).AddHours(1),
            input,
            output,
            reasoning,
            Duration: duration is { } seconds ? TimeSpan.FromSeconds(seconds) : null);

    [Fact]
    public void DailyBucketsFileUnderLocalDays()
    {
        var buckets = MuseUsage.DailyBuckets(
            [Sample(1, 100), Sample(1, 50), Sample(0, 200)],
            Today,
            Utc);
        var keyed = buckets.ToDictionary(bucket => bucket.StartDate, bucket => bucket.Tokens);

        Assert.Equal(210, keyed[MuseUsage.DayKey(Today, Utc)]);
        Assert.Equal(170, keyed[MuseUsage.DayKey(Today.AddDays(-1), Utc)]);
        Assert.Equal(buckets.Select(bucket => bucket.StartDate).Order(StringComparer.Ordinal), buckets.Select(bucket => bucket.StartDate));
    }

    [Fact]
    public void TodayBucketIsPresentEvenWhenIdle()
    {
        // Local logs are complete: a missing today is a real zero, not pending.
        var buckets = MuseUsage.DailyBuckets([Sample(3, 100)], Today, Utc);
        var keyed = buckets.ToDictionary(bucket => bucket.StartDate, bucket => bucket.Tokens);

        Assert.Equal(0, keyed[MuseUsage.DayKey(Today, Utc)]);
    }

    [Fact]
    public void SummaryReportsPeakLongestTurnAndStreaks()
    {
        var samples = new[]
        {
            Sample(0, 100, duration: 2),
            Sample(1, 500, duration: 9),
            Sample(2, 300),
            Sample(5, 50),
        };

        var summary = MuseUsage.Summary(samples, Today, Utc);

        // Lifetime is unknowable from a bounded scan, so it stays blank.
        Assert.Null(summary.LifetimeTokens);
        Assert.Equal(510, summary.PeakDailyTokens);
        Assert.Equal(TimeSpan.FromSeconds(9), summary.LongestRunningTurn);
        Assert.Equal(3, summary.CurrentStreakDays);
        Assert.Equal(3, summary.LongestStreakDays);
    }

    [Fact]
    public void CurrentStreakSurvivesAnIdleToday()
    {
        var summary = MuseUsage.Summary([Sample(1, 100), Sample(2, 100)], Today, Utc);

        Assert.Equal(2, summary.CurrentStreakDays);
    }

    [Fact]
    public void WindowsCountToday()
    {
        var samples = new[]
        {
            Sample(0, 12_400, output: 3_100, reasoning: 310),
            Sample(0, 100, output: 10),
            Sample(1, 999),
        };

        var windows = MuseUsage.Windows(samples, Today, Utc);

        var today = Assert.Single(windows, window => window.Id == "today");
        Assert.Equal(15_610, today.Used);
        Assert.Equal("12k in · 3110 out", today.Detail);
        Assert.Equal(2, Assert.Single(windows, window => window.Id == "requests").Used);
        Assert.Equal("10%", Assert.Single(windows, window => window.Id == "reasoning").Detail);

        var snapshot = new QuotaDeck.Core.Model.ProviderSnapshot
        {
            Id = "muse",
            DisplayName = "Muse",
            Fidelity = QuotaDeck.Core.Model.Fidelity.Derived,
            Windows = windows,
            HeadlineId = "today",
        };
        Assert.Equal("15k", snapshot.HeadlineText());
    }
}
