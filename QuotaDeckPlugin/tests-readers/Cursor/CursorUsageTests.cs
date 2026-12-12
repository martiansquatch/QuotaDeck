namespace QuotaDeck.Readers.Tests.Cursor;

using System.Globalization;
using QuotaDeck.Core.Model;
using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Cursor;

/// <summary>
/// Pinned to a response recorded from a live free account. <c>/api/usage-summary</c> is not a
/// documented API, so this is what fails first if it changes.
///
/// Port of Codenotch <c>Tests/CursorUsageTests.swift</c> (<c>CursorUsageTests</c>,
/// <c>CursorZeroUsageTests</c>, <c>CursorEnterpriseUsageTests</c>), with the fixtures verbatim. The
/// monthly-pace test keeps its duration half only: QuotaDeck's <c>LimitWindow</c> has no
/// <c>usagePace</c>.
/// </summary>
public class CursorUsageTests
{
    private static IReadOnlyList<LimitWindow> Windows(string json) => CursorUsage.Windows(json);

    [Fact]
    public void ReadsTheAutoBar()
    {
        var w = Windows(CursorFixtures.Recorded);

        Assert.Equal("auto", w[0].Id);
        Assert.Equal(CursorUsage.ModelsLabel, w[0].Label);
        Assert.Equal("Auto usage", w[0].Label);
        Assert.Equal(0, w[0].UsedFraction!.Value, 4);
        Assert.Equal(TimeSpan.FromDays(31), w[0].Duration);
        Assert.Equal("auto", CursorUsage.HeadlineId(w));
    }

    [Theory]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(31)]
    public void MonthlyDurationUsesTheActualBillingDates(int days)
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var end = start.AddDays(days);
        var json =
            "{\"billingCycleStart\":\"" + Iso(start) + "\","
            + "\"billingCycleEnd\":\"" + Iso(end) + "\","
            + "\"individualUsage\":{\"plan\":{\"autoPercentUsed\":80}}}";

        var window = Assert.Single(Windows(json));

        Assert.Equal(TimeSpan.FromDays(days), window.Duration);
        Assert.Equal(end, window.ResetsAt);
        Assert.Equal(0.8, window.UsedFraction!.Value, 10);
    }

    [Fact]
    public void ApiUsageIsReportedSeparately()
    {
        var w = Windows(CursorFixtures.Recorded);

        Assert.Equal(["auto", "api"], w.Select(window => window.Id));
        Assert.Equal("API usage", w[1].Label);
        Assert.Equal(0.19, w[1].UsedFraction!.Value, 4);
    }

    /// <summary>It is only worth a row when it has actually been touched.</summary>
    [Fact]
    public void ZeroApiUsageIsOmitted()
    {
        const string json = """{"individualUsage":{"plan":{"autoPercentUsed":4,"apiPercentUsed":0}}}""";

        Assert.Equal(["auto"], Windows(json).Select(window => window.Id));
    }

    /// <summary>
    /// The reset is Cursor's own <c>billingCycleEnd</c> — Sep 24 here, which is what the dashboard
    /// prints, and is not a month after <c>billingCycleStart</c>.
    /// </summary>
    [Fact]
    public void ResetComesFromTheBillingCycleEnd()
    {
        var reset = Windows(CursorFixtures.Recorded)[0].ResetsAt!.Value.ToUniversalTime();

        Assert.Equal(9, reset.Month);
        Assert.Equal(24, reset.Day);
        Assert.Equal(new DateTimeOffset(2026, 9, 24, 3, 32, 15, 933, TimeSpan.Zero), reset);
    }

    [Fact]
    public void AStampWithoutFractionalSecondsStillReads()
    {
        const string json =
            """
            {"billingCycleStart":"2026-08-24T03:32:15Z","billingCycleEnd":"2026-09-24T03:32:15Z",
             "individualUsage":{"plan":{"autoPercentUsed":1}}}
            """;

        var window = Assert.Single(Windows(json));

        Assert.Equal(new DateTimeOffset(2026, 9, 24, 3, 32, 15, TimeSpan.Zero), window.ResetsAt);
        Assert.Equal(TimeSpan.FromDays(31), window.Duration);
    }

    /// <summary>
    /// <c>.withInternetDateTime</c> refuses a stamp with no zone: it is not local time, so there is
    /// no reset rather than a guessed one.
    /// </summary>
    [Fact]
    public void AStampWithoutAZoneIsNoReset()
    {
        const string json =
            """{"billingCycleEnd":"2026-09-24T03:32:15","individualUsage":{"plan":{"autoPercentUsed":1}}}""";

        var window = Assert.Single(Windows(json));

        Assert.Null(window.ResetsAt);
        Assert.Null(window.Duration);
    }

    [Fact]
    public void OnDemandOnlyCountsWhenSwitchedOnWithACeiling()
    {
        const string on =
            """
            {"individualUsage":{"plan":{"autoPercentUsed":5},
                                "onDemand":{"enabled":true,"used":3,"limit":50}}}
            """;
        var onWindows = Windows(on);
        Assert.Equal(["auto", "on_demand"], onWindows.Select(window => window.Id));
        Assert.Equal("On demand", onWindows[1].Label);
        Assert.Equal(0.06, onWindows[1].UsedFraction!.Value, 10);

        const string off =
            """
            {"individualUsage":{"plan":{"autoPercentUsed":5},
                                "onDemand":{"enabled":false,"used":0,"limit":null}}}
            """;
        Assert.Equal(["auto"], Windows(off).Select(window => window.Id));
    }

    [Fact]
    public void NothingMeteredRatherThanAFalseZero()
    {
        const string json = """{"membershipType":"free","individualUsage":{"plan":{}}}""";

        var exception = Assert.Throws<ReaderException>(() => Windows(json));

        Assert.Equal(ReaderErrorKind.NothingMetered, exception.Error.Kind);
        Assert.Equal("The free plan has nothing for Cursor to meter yet", exception.Error.Reason);
    }

    [Fact]
    public void AnUnlimitedPlanSaysSoRatherThanAFalseZero()
    {
        const string json = """{"membershipType":"ultra","isUnlimited":true,"individualUsage":{}}""";

        var exception = Assert.Throws<ReaderException>(() => Windows(json));

        Assert.Equal(ReaderErrorKind.NothingMetered, exception.Error.Kind);
        Assert.Equal("Unlimited on the ultra plan — nothing to meter", exception.Error.Reason);
    }

    [Fact]
    public void AMissingMembershipIsCalledThisPlan()
    {
        var exception = Assert.Throws<ReaderException>(() => Windows("{}"));

        Assert.Equal("The this plan has nothing for Cursor to meter yet", exception.Error.Reason);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("")]
    public void RejectsRubbish(string body)
    {
        var exception = Assert.Throws<ReaderException>(() => Windows(body));

        Assert.Equal(ReaderErrorKind.BadResponse, exception.Error.Kind);
        Assert.Equal(0, exception.Error.Status);
    }

    /// <summary>
    /// The blended total is not a dashboard row. A Pro+ account at 19.87% Cursor Models / 100% API
    /// used to print 25% because the ring followed <c>totalPercentUsed</c>.
    /// </summary>
    [Fact]
    public void TheBlendIsNotARow()
    {
        const string json =
            """
            {"individualUsage":{"plan":{
              "autoPercentUsed":19.870833333333334,
              "apiPercentUsed":100,
              "totalPercentUsed":25.123586744639375}}}
            """;

        var w = Windows(json);

        Assert.Equal(["auto", "api"], w.Select(window => window.Id));
        Assert.Equal(CursorUsage.ModelsLabel, w[0].Label);
        Assert.Equal("auto", CursorUsage.HeadlineId(w));
        Assert.Equal("20% Used · 80% left", w[0].Summary());

        var snapshot = new ProviderSnapshot
        {
            Id = "cursor",
            DisplayName = "Cursor",
            Fidelity = Fidelity.Official,
            Status = ProviderStatus.Ok,
            Windows = w,
            HeadlineId = CursorUsage.HeadlineId(w),
        };
        Assert.Equal("20%", snapshot.HeadlineText());
    }

    [Fact]
    public void ThePlanIsTheMembershipType()
    {
        Assert.Equal("free", CursorUsage.Plan(CursorFixtures.Recorded));
        Assert.Equal("enterprise", CursorUsage.Plan(CursorFixtures.Enterprise));
        Assert.Equal("pro", CursorUsage.Plan("""{"membershipType":"  pro  "}"""));
        Assert.Null(CursorUsage.Plan("""{"membershipType":"   "}"""));
        Assert.Null(CursorUsage.Plan("""{"membershipType":7}"""));
        Assert.Null(CursorUsage.Plan("{}"));
        Assert.Null(CursorUsage.Plan("not json"));
    }

    /// <summary>
    /// Confirmed against a real account switched mid-cycle: Cursor reports 0% and means it. An
    /// earlier Codenotch version suppressed this as "no allowance to be a percentage of", which hid a
    /// correct reading (<c>CursorZeroUsageTests</c>).
    /// </summary>
    [Fact]
    public void ZeroPercentIsShownRatherThanSuppressed()
    {
        var windows = Windows(CursorFixtures.FreePlan);

        Assert.Equal("auto", windows[0].Id);
        Assert.Equal(0.0, windows[0].UsedFraction);
        Assert.Equal(["auto"], windows.Select(window => window.Id));
    }

    [Fact]
    public void ItStillReadsARealPercentage()
    {
        var used = CursorFixtures.FreePlan.Replace("\"autoPercentUsed\":0", "\"autoPercentUsed\":34", StringComparison.Ordinal);

        var windows = Windows(used);

        Assert.Equal(0.34, windows[0].UsedFraction!.Value, 4);
    }

    /// <summary>
    /// Enterprise / team plans omit <c>plan.totalPercentUsed</c> and meter a hard <c>overall</c>
    /// ceiling instead (<c>CursorEnterpriseUsageTests</c>).
    /// </summary>
    [Fact]
    public void OverallCeilingIsTheIncludedWindow()
    {
        var windows = Windows(CursorFixtures.Enterprise);

        Assert.Equal(["included"], windows.Select(window => window.Id));
        Assert.Equal("Included usage", windows[0].Label);
        Assert.Equal(6907.0 / 45000.0, windows[0].UsedFraction!.Value, 4);
        Assert.Equal(TimeSpan.FromDays(30), windows[0].Duration);
    }

    [Fact]
    public void UnusedTeamOnDemandIsOmitted()
    {
        Assert.DoesNotContain(Windows(CursorFixtures.Enterprise), window => window.Id == "team_on_demand");
    }

    [Fact]
    public void TeamOnDemandAppearsOnceTouched()
    {
        var touched = CursorFixtures.Enterprise.Replace(
            "\"onDemand\":{\"enabled\":true,\"used\":0,\"limit\":1000000,\"remaining\":1000000}",
            "\"onDemand\":{\"enabled\":true,\"used\":250000,\"limit\":1000000,\"remaining\":750000}",
            StringComparison.Ordinal);

        var windows = Windows(touched);

        Assert.Equal(["included", "team_on_demand"], windows.Select(window => window.Id));
        Assert.Equal("Team on demand", windows[1].Label);
        Assert.Equal(0.25, windows[1].UsedFraction!.Value, 4);
    }

    /// <summary>
    /// The headline resolves the declared id by exact match and shows nothing if it does not
    /// appear — the enterprise shape has no "auto" or "api" window at all, so the headline has to
    /// name "included" or the ring reads as unmetered despite the windows holding a real reading.
    /// </summary>
    [Fact]
    public void TheHeadlineResolvesToTheEnterpriseCeiling()
    {
        Assert.Equal("included", CursorUsage.HeadlineId(Windows(CursorFixtures.Enterprise)));
    }

    /// <summary>
    /// The overall ceiling is the fallback only: a plan that reports the Auto bar keeps it, even when
    /// it also reports an overall bucket.
    /// </summary>
    [Fact]
    public void OverallIsIgnoredWhenThePlanBarsExist()
    {
        const string json =
            """
            {"individualUsage":{"plan":{"autoPercentUsed":12},
              "overall":{"enabled":true,"used":10,"limit":100}}}
            """;

        Assert.Equal(["auto"], Windows(json).Select(window => window.Id));
    }

    /// <summary>
    /// A spend bucket needs a positive ceiling and a numeric <c>used</c>: a zero limit cannot be a
    /// denominator, and a string where a number belongs is not one.
    /// </summary>
    [Theory]
    [InlineData("""{"enabled":true,"used":5,"limit":0}""")]
    [InlineData("""{"enabled":true,"used":"5","limit":50}""")]
    [InlineData("""{"enabled":true,"limit":50}""")]
    [InlineData("""{"used":5,"limit":50}""")]
    [InlineData("""{"enabled":"true","used":5,"limit":50}""")]
    public void ASpendBucketWithoutARealCeilingIsNoWindow(string bucket)
    {
        var json = """{"membershipType":"team","individualUsage":{"overall":""" + bucket + "}}";

        var exception = Assert.Throws<ReaderException>(() => Windows(json));

        Assert.Equal(ReaderErrorKind.NothingMetered, exception.Error.Kind);
    }

    [Fact]
    public void APercentThatIsNotANumberIsNoReading()
    {
        const string json =
            """{"membershipType":"free","individualUsage":{"plan":{"autoPercentUsed":"12","apiPercentUsed":null}}}""";

        Assert.Equal(ReaderErrorKind.NothingMetered, Assert.Throws<ReaderException>(() => Windows(json)).Error.Kind);
    }

    /// <summary>Swift's last resort is kept as it is: with neither Auto nor included, the headline names "api".</summary>
    [Fact]
    public void TheHeadlineFallsBackToApi()
    {
        const string json =
            """{"individualUsage":{"plan":{"apiPercentUsed":40},"onDemand":{"enabled":true,"used":1,"limit":10}}}""";

        var windows = Windows(json);

        Assert.Equal(["api", "on_demand"], windows.Select(window => window.Id));
        Assert.Equal("api", CursorUsage.HeadlineId(windows));
    }

    private static string Iso(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
