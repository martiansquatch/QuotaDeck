namespace QuotaDeck.Core.Settings;

using System.Text.Json.Serialization;
using QuotaDeck.Core.Policy;

/// <summary>
/// One provider's slice of the schedule.
///
/// No direct Swift counterpart: Codenotch's tick intervals are global constants on <c>UsageStore</c>
/// (<c>Sources/Model/UsageStore.swift</c>, initialiser lines 225-250). QuotaDeck makes them
/// per-reader — one provider costs a request per call and another is a local file read — with the
/// Codenotch values as the defaults.
/// </summary>
public sealed class ReaderConfig
{
    /// <summary>A switched-off provider is not fetched and keeps no reading.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>Poll spacing while work is running. Defaults to <see cref="RefreshSchedule.BusyIntervalSeconds"/>.</summary>
    [JsonPropertyName("busyIntervalSeconds")]
    public double BusyIntervalSeconds { get; set; } = RefreshSchedule.BusyIntervalSeconds;

    /// <summary>Poll spacing while nothing is running. Defaults to <see cref="RefreshSchedule.IdleIntervalSeconds"/>.</summary>
    [JsonPropertyName("idleIntervalSeconds")]
    public double IdleIntervalSeconds { get; set; } = RefreshSchedule.IdleIntervalSeconds;

    /// <summary>How old a kept reading may be before it is dimmed. Defaults to 15 minutes.</summary>
    [JsonPropertyName("staleAfterMinutes")]
    public double StaleAfterMinutes { get; set; } = RefreshSchedule.StaleAfterMinutes;

    /// <summary>
    /// How this reader waits after a 429: <see cref="RateLimitBackoff.Ladder"/> (the default),
    /// <see cref="RateLimitBackoff.LadderCapped"/> or <see cref="RateLimitBackoff.Flat"/>. Written as
    /// a name in config.json. A reader whose provider's Swift counterpart pins a choice overrides
    /// <c>UsageReaderBase.RateLimitBackoffStyle</c> and this value is not consulted: Codex pins
    /// <c>Flat</c> and OpenCode pins <c>LadderCapped</c>. Claude and Antigravity do not pin, so they
    /// follow this value and get the ladder by default (Claude's reader takes the
    /// <c>ReaderManaged</c> hold-off scope, which changes where the deadline is checked, not how long
    /// the wait is). Devin and Muse would want <c>Flat</c>, and Cursor, which has no backoff logic of
    /// its own, would follow this value, but none of the three has a reader yet.
    /// </summary>
    [JsonPropertyName("rateLimitBackoff")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public RateLimitBackoff RateLimitBackoff { get; set; } = RateLimitBackoff.Ladder;

    /// <summary>
    /// The provider's own options, read by its reader module with its own defaults (for example
    /// Codex's <c>showExtraLimits</c>). Missing or malformed means every option takes its default;
    /// see <see cref="ProviderOptions"/>.
    /// </summary>
    [JsonPropertyName("options")]
    public ProviderOptions Options { get; set; } = new();

    public TimeSpan BusyInterval => TimeSpan.FromSeconds(this.BusyIntervalSeconds);

    public TimeSpan IdleInterval => TimeSpan.FromSeconds(this.IdleIntervalSeconds);

    public TimeSpan StaleAfter => TimeSpan.FromMinutes(this.StaleAfterMinutes);

    /// <summary>
    /// Repairs values a hand-edited config could carry. Not a Swift port: the intervals are
    /// QuotaDeck's own surface, and a zero or negative one would either busy-poll or never poll.
    /// The backoff choice is repaired too — the string reader refuses a name it does not know, but
    /// a bare number can still land outside the enum.
    /// </summary>
    public void Normalize()
    {
        this.BusyIntervalSeconds = Positive(this.BusyIntervalSeconds, RefreshSchedule.BusyIntervalSeconds);
        this.IdleIntervalSeconds = Positive(this.IdleIntervalSeconds, RefreshSchedule.IdleIntervalSeconds);
        this.StaleAfterMinutes = Positive(this.StaleAfterMinutes, RefreshSchedule.StaleAfterMinutes);
        this.RateLimitBackoff = Enum.IsDefined(this.RateLimitBackoff)
            ? this.RateLimitBackoff
            : RateLimitBackoff.Ladder;
        this.Options ??= new ProviderOptions();
    }

    private static double Positive(double value, double fallback) =>
        double.IsFinite(value) && value > 0 ? value : fallback;
}
