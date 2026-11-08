namespace QuotaDeck.Core.Tests;

using System.Text.Json;
using QuotaDeck.Core.Settings;

/// <summary>
/// The threshold and order rules of Codenotch <c>Sources/Settings/Preferences.swift</c> (the
/// watch/critical <c>didSet</c> clamps and the load-time repair) and
/// <c>Tests/ProviderOrderTests.swift</c> (a stored order is reconciled with the providers that
/// actually exist, never obeyed blindly).
/// </summary>
public class SettingsTests
{
    [Fact]
    public void TheDefaultsAreTheShippedOnes()
    {
        var settings = new QuotaDeckSettings();

        Assert.True(settings.ShowRemaining);
        Assert.Equal(0.50, settings.WatchLimit);
        Assert.Equal(0.70, settings.CriticalLimit);
    }

    [Fact]
    public void ClampingKeepsTheWatchLimitBelowTheCriticalOne()
    {
        Assert.Equal(0.60, QuotaDeckSettings.ClampWatchLimit(0.60, 0.70));

        // The two edges: a hair above zero and a hair below the critical limit.
        Assert.Equal(0.01, QuotaDeckSettings.ClampWatchLimit(0.001, 0.70));
        Assert.Equal(0.69, QuotaDeckSettings.ClampWatchLimit(0.80, 0.70));
    }

    [Fact]
    public void ClampingKeepsTheCriticalLimitAboveTheWatchOne()
    {
        Assert.Equal(0.70, QuotaDeckSettings.ClampCriticalLimit(0.70, 0.50));

        Assert.Equal(0.71, QuotaDeckSettings.ClampCriticalLimit(0.20, 0.70));
        Assert.Equal(1.0, QuotaDeckSettings.ClampCriticalLimit(2.0, 0.50));
    }

    /// <summary>A stored pair that crossed over is repaired the moment it is read: the critical
    /// limit is kept and the watch limit drops under it.</summary>
    [Fact]
    public void NormalizeRepairsACrossedPairOnLoad()
    {
        var settings = Load("""{ "watchLimit": 0.90, "criticalLimit": 0.40 }""");

        settings.Normalize();

        Assert.Equal(0.40, settings.CriticalLimit);
        Assert.Equal(0.39, settings.WatchLimit);
    }

    [Fact]
    public void NormalizeRepairsNonFiniteAndOutOfRangeLimits()
    {
        var settings = new QuotaDeckSettings { WatchLimit = double.NaN, CriticalLimit = double.PositiveInfinity };
        settings.Normalize();
        Assert.Equal(0.50, settings.WatchLimit);
        Assert.Equal(0.70, settings.CriticalLimit);

        settings = Load("""{ "watchLimit": -3, "criticalLimit": 5 }""");
        settings.Normalize();
        Assert.Equal(0.01, settings.WatchLimit);
        Assert.Equal(1.0, settings.CriticalLimit);
    }

    [Fact]
    public void NormalizeFillsInMissingCollections()
    {
        var settings = Load("""{ "showRemaining": false }""");

        settings.Normalize();

        Assert.False(settings.ShowRemaining);
        Assert.NotNull(settings.Providers);
        Assert.NotNull(settings.Order);
    }

    /// <summary>A stored id no provider claims is not corruption — a profile not on this machine
    /// today — and a provider the order has never seen must still appear, at the end.</summary>
    [Fact]
    public void UnknownStoredProviderIdsAreDroppedAndNewIdsAreAppended()
    {
        var settings = new QuotaDeckSettings { Order = ["cursor", "claude-work", "claude"] };
        Assert.Equal(
            new[] { "cursor", "claude" },
            ProviderOrder.Arrange(new[] { "claude", "cursor" }, settings.Order, id => id));

        settings.Order = ["codex", "claude"];
        var arranged = ProviderOrder.Arrange(new[] { "claude", "cursor", "codex" }, settings.Order, id => id);
        Assert.Equal(new[] { "codex", "claude", "cursor" }, arranged);
        Assert.Equal(3, arranged.Count);
    }

    [Fact]
    public void ProviderConfigurationLoadsAndDefaultsOnFirstUse()
    {
        var settings = Load("""{ "providers": { "claude": { "enabled": false, "busyIntervalSeconds": 45 } } }""");
        settings.Normalize();

        Assert.False(settings.Providers["claude"].Enabled);
        Assert.Equal(45, settings.Providers["claude"].BusyIntervalSeconds);

        var created = settings.ForProvider("codex");
        Assert.True(created.Enabled);
        Assert.Equal(30, created.BusyIntervalSeconds);
        Assert.Equal(300, created.IdleIntervalSeconds);
        Assert.Equal(15, created.StaleAfterMinutes);
    }

    /// <summary>
    /// The 429 wait is a per-provider setting, written as a name: absent means the ladder (Codenotch's
    /// Claude/OpenCode behaviour), and a bare number outside the enum is repaired to it too.
    /// </summary>
    [Fact]
    public void TheRateLimitBackoffDefaultsToTheLadderAndRoundTripsByName()
    {
        Assert.Equal(RateLimitBackoff.Ladder, new ReaderConfig().RateLimitBackoff);

        var settings = Load("""{ "providers": { "codex": { "rateLimitBackoff": "Flat" } } }""");
        settings.Normalize();
        Assert.Equal(RateLimitBackoff.Flat, settings.Providers["codex"].RateLimitBackoff);

        var json = JsonSerializer.Serialize(settings);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(
            "Flat",
            document.RootElement
                .GetProperty("providers")
                .GetProperty("codex")
                .GetProperty("rateLimitBackoff")
                .GetString());
        var roundTrip = Load(json);
        roundTrip.Normalize();
        Assert.Equal(RateLimitBackoff.Flat, roundTrip.Providers["codex"].RateLimitBackoff);

        var repaired = new ReaderConfig { RateLimitBackoff = (RateLimitBackoff)7 };
        repaired.Normalize();
        Assert.Equal(RateLimitBackoff.Ladder, repaired.RateLimitBackoff);

        var capped = Load("""{ "providers": { "opencode": { "rateLimitBackoff": "LadderCapped" } } }""");
        capped.Normalize();
        Assert.Equal(RateLimitBackoff.LadderCapped, capped.Providers["opencode"].RateLimitBackoff);
    }

    /// <summary>
    /// The corner countdown's unit: Codenotch's hours form is the default, "Days" is the option,
    /// written as a name, and a hand-edited number outside the enum is repaired to the default.
    /// </summary>
    [Fact]
    public void TheCountdownStyleDefaultsToHoursAndRoundTripsByName()
    {
        Assert.Equal(CountdownStyle.Hours, new QuotaDeckSettings().CountdownStyle);

        var settings = Load("""{ "countdownStyle": "Days" }""");
        settings.Normalize();
        Assert.Equal(CountdownStyle.Days, settings.CountdownStyle);

        var json = JsonSerializer.Serialize(settings);
        using var document = JsonDocument.Parse(json);
        Assert.Equal("Days", document.RootElement.GetProperty("countdownStyle").GetString());
        var roundTrip = Load(json);
        roundTrip.Normalize();
        Assert.Equal(CountdownStyle.Days, roundTrip.CountdownStyle);

        var repaired = new QuotaDeckSettings { CountdownStyle = (CountdownStyle)5 };
        repaired.Normalize();
        Assert.Equal(CountdownStyle.Hours, repaired.CountdownStyle);
    }

    /// <summary>
    /// A provider's <c>options</c> bag, present: booleans and strings are read by key (ignoring
    /// case), unknown keys are kept and written back, and the bag round-trips.
    /// </summary>
    [Fact]
    public void ProviderOptionsArePresentReadByKeyAndRoundTrip()
    {
        var settings = Load("""{ "providers": { "codex": { "options": { "showExtraLimits": false, "someFutureKey": "x" } } } }""");
        settings.Normalize();

        var options = settings.Providers["codex"].Options;
        Assert.False(options.GetBool("showExtraLimits", true));
        Assert.False(options.GetBool("ShowExtraLimits", true));
        Assert.Equal("x", options.GetString("someFutureKey", "fallback"));
        Assert.True(options.GetBool("notThere", true));

        var json = JsonSerializer.Serialize(settings);
        using var document = JsonDocument.Parse(json);
        var written = document.RootElement.GetProperty("providers").GetProperty("codex").GetProperty("options");
        Assert.False(written.GetProperty("showExtraLimits").GetBoolean());
        Assert.Equal("x", written.GetProperty("someFutureKey").GetString());

        var roundTrip = Load(json);
        roundTrip.Normalize();
        Assert.False(roundTrip.Providers["codex"].Options.GetBool("showExtraLimits", true));
    }

    /// <summary>
    /// No <c>options</c> key, or no provider entry at all, is an empty bag: every option takes the
    /// reader's own default.
    /// </summary>
    [Fact]
    public void AbsentProviderOptionsAreAnEmptyBag()
    {
        Assert.Equal(0, new ReaderConfig().Options.Count);

        var settings = Load("""{ "providers": { "codex": { "enabled": true } } }""");
        settings.Normalize();
        Assert.Equal(0, settings.Providers["codex"].Options.Count);
        Assert.True(settings.Providers["codex"].Options.GetBool("showExtraLimits", true));

        Assert.Equal(0, settings.ForProvider("opencode").Options.Count);

        var explicitNull = Load("""{ "providers": { "codex": { "options": null } } }""");
        explicitNull.Normalize();
        Assert.NotNull(explicitNull.Providers["codex"].Options);
        Assert.True(explicitNull.Providers["codex"].Options.GetBool("showExtraLimits", true));
    }

    /// <summary>
    /// A malformed bag never fails the load: a non-object <c>options</c> is empty, and a value of the
    /// wrong type reads as the default while the rest of the provider's settings still apply.
    /// </summary>
    [Theory]
    [InlineData("\"yes\"")]
    [InlineData("[true]")]
    [InlineData("42")]
    [InlineData("true")]
    public void ANonObjectProviderOptionsIsAnEmptyBag(string options)
    {
        var settings = Load($$"""{ "providers": { "codex": { "busyIntervalSeconds": 45, "options": {{options}} } } }""");
        settings.Normalize();

        Assert.Equal(45, settings.Providers["codex"].BusyIntervalSeconds);
        Assert.Equal(0, settings.Providers["codex"].Options.Count);
        Assert.True(settings.Providers["codex"].Options.GetBool("showExtraLimits", true));
    }

    [Theory]
    [InlineData("\"false\"")]
    [InlineData("0")]
    [InlineData("null")]
    [InlineData("{}")]
    public void AWrongTypedOptionValueReadsAsTheDefault(string value)
    {
        var settings = Load($$"""{ "providers": { "codex": { "options": { "showExtraLimits": {{value}} } } } }""");
        settings.Normalize();

        Assert.True(settings.Providers["codex"].Options.GetBool("showExtraLimits", true));
        Assert.False(settings.Providers["codex"].Options.GetBool("showExtraLimits", false));
    }

    [Fact]
    public void AWrongTypedStringOptionReadsAsTheDefault()
    {
        var settings = Load("""{ "providers": { "antigravity": { "options": { "mode": 3, "other": true } } } }""");
        settings.Normalize();

        Assert.Equal("d", settings.Providers["antigravity"].Options.GetString("mode", "d"));
        Assert.Equal("d", settings.Providers["antigravity"].Options.GetString("other", "d"));
    }

    private static QuotaDeckSettings Load(string json) =>
        JsonSerializer.Deserialize<QuotaDeckSettings>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
}
