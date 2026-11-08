namespace QuotaDeck.Readers.Tests.Devin;

using QuotaDeck.Core.Model;
using QuotaDeck.Core.Readers;
using QuotaDeck.Readers.Devin;

/// <summary>
/// The parse of Codenotch <c>Sources/Providers/DevinUsage.swift</c>, pinned with the fixtures of
/// <c>Tests/DevinUsageTests.swift</c> (lines 8-13 and 43-137). The glyph, archive and SwiftUI
/// rendering tests (lines 19-72) have no QuotaDeck counterpart and are not ported.
/// </summary>
public class DevinUsageTests
{
    private const string Recorded = DevinTestReader.Recorded;

    [Fact]
    public void ReadsLiveResponseAndFormatsBalance()
    {
        var w = DevinUsage.Windows(Recorded);

        Assert.Equal(new[] { "daily", "weekly", "overage" }, w.Select(window => window.Id));
        Assert.Equal(0.01, w[0].UsedFraction!.Value, precision: 5);
        Assert.Equal(0.50, w[1].UsedFraction);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1789113600), w[0].ResetsAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1789286400), w[1].ResetsAt);
        Assert.Equal("$14.28", w[2].UsedText);
        Assert.Equal("$14.28", w[2].Summary());
    }

    [Fact]
    public void LabelsAndGroupsAreCodenotchs()
    {
        var w = DevinUsage.Windows(Recorded);

        Assert.Equal(new[] { "Daily quota", "Weekly quota", "Extra usage balance" }, w.Select(window => window.Label));
        Assert.Equal(new[] { "Usage", "Usage", "Extra usage" }, w.Select(window => window.Group));
        Assert.Equal(1428, w[2].Used);
        Assert.Null(w[2].UsedFraction);
        Assert.Null(w[2].ResetsAt);
    }

    [Fact]
    public void PastResetIsNotRolledForward()
    {
        // An expired timestamp must remain expired, not disguise an old reading.
        var w = DevinUsage.Windows(Recorded.Replace("1789113600", "100"));

        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(100), w[0].ResetsAt);
        Assert.Equal(0.01, w[0].UsedFraction!.Value, precision: 5);
    }

    [Fact]
    public void FractionalPercentAndNumericTimestamps()
    {
        var w = DevinUsage.Windows(
            """{"userStatus":{"planStatus":{"dailyQuotaRemainingPercent":99.5,"dailyQuotaResetAtUnix":1789113600}}}""");

        Assert.Equal(0.005, w[0].UsedFraction!.Value, precision: 5);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1789113600), w[0].ResetsAt);
    }

    [Fact]
    public void ZeroBalanceIsAReading()
    {
        var w = DevinUsage.Windows(Recorded.Replace("14277951", "0"));

        Assert.Equal("$0.00", w[^1].UsedText);
    }

    [Fact]
    public void HiddenQuotaAndMissingReset()
    {
        var w = DevinUsage.Windows(
            """{"userStatus":{"planStatus":{"hideDailyQuota":true,"dailyQuotaRemainingPercent":99,"weeklyQuotaRemainingPercent":50}}}""");

        Assert.Equal(new[] { "weekly" }, w.Select(window => window.Id));
        Assert.Null(w[0].ResetsAt);
    }

    [Fact]
    public void HiddenWeeklyQuotaIsSkippedToo()
    {
        var w = DevinUsage.Windows(
            """{"userStatus":{"planStatus":{"hideWeeklyQuota":true,"dailyQuotaRemainingPercent":99,"weeklyQuotaRemainingPercent":50}}}""");

        Assert.Equal(new[] { "daily" }, w.Select(window => window.Id));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("-1")]
    [InlineData("101")]
    [InlineData("\"NaN\"")]
    [InlineData("\"Infinity\"")]
    public void RejectsMissingOrInvalidQuotaInsteadOfInventingZero(string value)
    {
        AssertBadResponse("""{"userStatus":{"planStatus":{"dailyQuotaRemainingPercent":""" + value + "}}}");
    }

    [Theory]
    [InlineData("""{"dailyRemainingPercent":100}""")]
    [InlineData("""{"userStatus":{"planStatus":{}}}""")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"userStatus":{"planStatus":[]}}""")]
    public void RejectsTheWrongShape(string json)
    {
        AssertBadResponse(json);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("true")]
    [InlineData("1e100")]
    [InlineData("\"Infinity\"")]
    public void InvalidBalanceDoesNotDiscardQuotaOrTrap(string value)
    {
        var w = DevinUsage.Windows(Recorded.Replace("\"14277951\"", value));

        Assert.Equal(new[] { "daily", "weekly" }, w.Select(window => window.Id));
    }

    /// <summary>
    /// The service drops *QuotaRemainingPercent at 0 (fully used) but keeps the reset timestamp. A
    /// missing percent with a reset is 100% used, not absent.
    /// </summary>
    [Fact]
    public void MissingRemainingWithResetMeansFullyUsed()
    {
        var w = DevinUsage.Windows(
            """{"userStatus":{"planStatus":{"dailyQuotaResetAtUnix":"1789113600","weeklyQuotaResetAtUnix":"1789286400","overageBalanceMicros":"4632524"}}}""");

        Assert.Equal(new[] { "daily", "weekly", "overage" }, w.Select(window => window.Id));
        Assert.Equal(1.0, w[0].UsedFraction);
        Assert.Equal(1.0, w[1].UsedFraction);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1789113600), w[0].ResetsAt);
        Assert.Equal("$4.63", w[2].UsedText);
    }

    /// <summary>
    /// The Swift if/else-if falls through on an out-of-range percent too: with a reset beside it the
    /// window still reads fully used rather than disappearing.
    /// </summary>
    [Fact]
    public void AnOutOfRangePercentBesideAResetReadsFullyUsed()
    {
        var w = DevinUsage.Windows(
            """{"userStatus":{"planStatus":{"dailyQuotaRemainingPercent":101,"dailyQuotaResetAtUnix":"1789113600"}}}""");

        Assert.Equal(1.0, Assert.Single(w).UsedFraction);
    }

    [Fact]
    public void OnlyAnOverageBalanceIsStillAReading()
    {
        var w = DevinUsage.Windows("""{"userStatus":{"planStatus":{"overageBalanceMicros":"5000"}}}""");

        var overage = Assert.Single(w);
        Assert.Equal("overage", overage.Id);
        Assert.Equal("$0.01", overage.UsedText);
    }

    [Fact]
    public void NonPositiveOrNonNumericResetsAreNoReset()
    {
        foreach (var reset in new[] { "0", "-5", "\"soon\"", "\" 1789113600\"" })
        {
            var w = DevinUsage.Windows(
                """{"userStatus":{"planStatus":{"dailyQuotaRemainingPercent":40,"dailyQuotaResetAtUnix":""" + reset + "}}}");
            Assert.Null(Assert.Single(w).ResetsAt);
        }
    }

    [Fact]
    public void AStringPercentIsAcceptedLikeProtobufJson()
    {
        var w = DevinUsage.Windows("""{"userStatus":{"planStatus":{"weeklyQuotaRemainingPercent":"25.5"}}}""");

        Assert.Equal(0.745, Assert.Single(w).UsedFraction!.Value, precision: 5);
    }

    [Fact]
    public void BalanceRoundsHalfAwayFromZero()
    {
        // 5000 micros is exactly half a cent: Swift's .rounded() goes up, not to even.
        Assert.Equal(1, DevinUsage.Windows("""{"userStatus":{"planStatus":{"overageBalanceMicros":5000}}}""")[0].Used);
        Assert.Equal(0, DevinUsage.Windows("""{"userStatus":{"planStatus":{"overageBalanceMicros":4999}}}""")[0].Used);
    }

    private static void AssertBadResponse(string json)
    {
        var thrown = Assert.Throws<ReaderException>(() => DevinUsage.Windows(json));
        Assert.Equal(ReaderErrorKind.BadResponse, thrown.Error.Kind);
        Assert.Equal(0, thrown.Error.Status);
    }
}
