namespace QuotaDeck.Readers.Tests.Muse;

using System.Text.Json;
using QuotaDeck.Readers.Muse;

/// <summary>
/// The quota % arrives only inside a model response's SSE stream, as a
/// <c>response.subscription_usage</c> frame — there is no passive endpoint for it. Ported from
/// Codenotch <c>Tests/MuseUsageTests.swift</c> (<c>MuseQuotaParsingTests</c>, and
/// <c>testAccountReadsTheLoginEmail</c> of <c>MuseLocalProviderTests</c>).
/// </summary>
public class MuseQuotaParsingTests
{
    [Fact]
    public void ExtractsTheSubscriptionFrame()
    {
        var sse = "event: response.created\ndata: {\"x\":1}\n\nevent: response.subscription_usage\n"
            + MuseFixtures.Frame + "\n\nevent: response.completed\ndata: [DONE]\n\n";

        var payload = MuseUsage.SubscriptionPayload(sse);

        Assert.NotNull(payload);
        Assert.Contains("used_percent", payload);
        Assert.DoesNotContain("[DONE]", payload);
    }

    [Fact]
    public void MissingFrameYieldsNothing()
    {
        Assert.Null(MuseUsage.SubscriptionPayload("event: response.created\ndata: {}\n\n"));
    }

    /// <summary>
    /// SSE allows <c>\r\n</c>, and the Swift comment says the comparison must not depend on it; the
    /// port honours that (see <see cref="MuseUsage.SubscriptionPayload"/>).
    /// </summary>
    [Fact]
    public void ACrlfStreamStillYieldsTheFrame()
    {
        var sse = MuseFixtures.QuotaSse.Replace("\n", "\r\n", StringComparison.Ordinal);

        var payload = MuseUsage.SubscriptionPayload(sse);

        Assert.Equal(MuseFixtures.Frame["data: ".Length..], payload);
    }

    /// <summary>Multi-line data joins with newlines, and only the last frame of several counts.</summary>
    [Fact]
    public void DataLinesJoinAndALaterFrameReplacesAnEarlierOne()
    {
        var sse = "event: response.subscription_usage\ndata: {\"old\":1}\nevent: response.subscription_usage\n"
            + "data: {\"a\":\ndata: 1}\n\ndata: ignored\n";

        Assert.Equal("{\"a\":\n1}", MuseUsage.SubscriptionPayload(sse));
    }

    [Fact]
    public void QuotaWindowsReadFiveHourAndWeekly()
    {
        var windows = MuseUsage.QuotaWindows(MuseFixtures.Frame["data: ".Length..]);

        var fiveHour = Assert.Single(windows, window => window.Id == "window");
        Assert.Equal("5-hour", fiveHour.Label);
        Assert.Equal(0.34, fiveHour.UsedFraction);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1790370963), fiveHour.ResetsAt);
        Assert.Equal(TimeSpan.FromMinutes(300), fiveHour.Duration);
        Assert.True(fiveHour.IsFiveHour);

        var weekly = Assert.Single(windows, window => window.Id == "weekly");
        Assert.Equal("Weekly", weekly.Label);
        Assert.Equal(0.12, weekly.UsedFraction);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1790553600), weekly.ResetsAt);
        Assert.Equal(TimeSpan.FromDays(7), weekly.Duration);
    }

    [Fact]
    public void OverQuotaPercentsStayVerbatim()
    {
        const string json = """{"subscription":{"tier":"t","weekly":{"resets_at":1790553600,"used_percent":3},"window":{"resets_at":1790370963,"used_percent":128,"window_duration_mins":300}}}""";

        var windows = MuseUsage.QuotaWindows(json);

        Assert.Equal(1.28, Assert.Single(windows, window => window.Id == "window").UsedFraction);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("{}")]
    [InlineData("""{"subscription":{"weekly":{"resets_at":1,"used_percent":3}}}""")]
    [InlineData("""{"subscription":{"weekly":{"resets_at":1,"used_percent":3},"window":{"resets_at":1,"used_percent":4}}}""")]
    [InlineData("""{"subscription":{"weekly":{"resets_at":1,"used_percent":"3"},"window":{"resets_at":1,"used_percent":4,"window_duration_mins":300}}}""")]
    public void MalformedQuotaThrows(string json)
    {
        Assert.ThrowsAny<JsonException>(() => MuseUsage.QuotaWindows(json));
    }

    [Fact]
    public void SecretParsingReadsOnlyTheApiKey()
    {
        Assert.Equal(
            "minted-key",
            MuseCredentials.ParseApiKey("""{"access_token":"oauth-secret","api_key":"minted-key","secret_schema_version":1}"""));
        Assert.Null(MuseCredentials.ParseApiKey("""{"access_token":"x"}"""));
        Assert.Null(MuseCredentials.ParseApiKey("""{"api_key":""}"""));
        Assert.Null(MuseCredentials.ParseApiKey("""{"api_key":42}"""));
        Assert.Null(MuseCredentials.ParseApiKey("nope"));
    }

    [Fact]
    public void AccountReadsTheLoginEmail()
    {
        using var home = new MuseTempHome();
        var auth = home.Write(
            "auth.json",
            """{"schema_version":2,"providers":{"meta":{"mechanism":"oauth","user_full_name":"Ada","user_email":"ada@example.com"}}}""");
        var sessions = Path.Combine(home.Root, "sessions");
        var missing = Path.Combine(home.Root, "missing.json");

        Assert.Equal("ada@example.com", MuseCredentials.Account(auth));
        Assert.True(MuseCredentials.AnySourceExists(sessions, auth));
        Assert.Null(MuseCredentials.Account(missing));
        Assert.False(MuseCredentials.AnySourceExists(sessions, missing));
    }

    [Fact]
    public void AccountFallsBackToTheNameAndToAnotherProvider()
    {
        using var home = new MuseTempHome();
        var nameOnly = home.Write("name.json", """{"providers":{"meta":{"user_full_name":"Ada"}}}""");
        var other = home.Write("other.json", """{"providers":{"other":{"user_email":"grace@example.com"}}}""");
        var malformed = home.Write("malformed.json", """{"providers":{"meta":{"user_email":7}}}""");

        Assert.Equal("Ada", MuseCredentials.Account(nameOnly));
        Assert.Equal("grace@example.com", MuseCredentials.Account(other));
        Assert.Null(MuseCredentials.Account(malformed));
    }
}
