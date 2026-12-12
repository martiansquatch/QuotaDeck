namespace QuotaDeck.Readers.Muse;

using System.Globalization;
using System.Text.Json;
using QuotaDeck.Core.Model;
using QuotaDeck.Core.Text;

/// <summary>One billed request, as Muse's log recorded it: counts and timings only.</summary>
/// <remarks>No prompt, reasoning or reply text ever enters this type.</remarks>
public sealed record MuseSample(
    DateTimeOffset At,
    long InputTokens,
    long OutputTokens,
    long ReasoningTokens,
    long CachedTokens = 0,
    TimeSpan? Duration = null)
{
    /// <summary>
    /// Billed tokens for the request. Cached and reasoning tokens are reported separately and never
    /// added to the total.
    /// </summary>
    public long TotalTokens => this.InputTokens + this.OutputTokens;
}

/// <summary>One local day's billed tokens, filed under its <c>yyyy-MM-dd</c> key.</summary>
public sealed record MuseDailyBucket(string StartDate, long Tokens);

/// <summary>
/// The token-activity summary Codenotch shows under Muse's quota (<c>CodexTokenUsage.Summary</c>
/// there). <see cref="LifetimeTokens"/> is always null: a bounded scan cannot know it.
/// </summary>
public sealed record MuseTokenSummary(
    long? LifetimeTokens,
    long? PeakDailyTokens,
    TimeSpan? LongestRunningTurn,
    int CurrentStreakDays,
    int LongestStreakDays);

/// <summary>
/// Muse's quota frame, and the token usage its session logs add up to.
///
/// Port of Codenotch <c>Sources/Providers/MuseUsage.swift</c> (<c>enum MuseUsage</c>):
/// <c>subscriptionPayload(fromSSE:)</c> and <c>quotaWindows(from:)</c> (lines 186-247) are what the
/// reader shows; <c>samples(fromLines:)</c>, <c>dayKey</c>, <c>dailyBuckets</c>, <c>summary</c> and
/// <c>windows(from:now:calendar:)</c> (lines 13-184, 249-262) read the session logs.
///
/// The log half has no face on the keypad yet — <see cref="ProviderSnapshot"/> carries no token
/// activity — so the reader does not call it; it is ported and tested here for the follow-up, the
/// way the Codex reader keeps its reset-credit parser.
///
/// Where Swift says "calendar", this takes a <see cref="TimeZoneInfo"/>: a Gregorian calendar's only
/// variable in these rules is the zone that decides where a day starts.
/// </summary>
public static class MuseUsage
{
    /// <summary>The SSE event that carries the quota: the only place Meta publishes it.</summary>
    public const string SubscriptionEvent = "response.subscription_usage";

    private const string Marker = "model_completed";

    // MARK: - Quota

    /// <summary>
    /// The data of the <c>response.subscription_usage</c> event in a <c>/v1/responses</c> SSE
    /// stream — every <c>data: </c> line after the event line up to the blank line that ends it,
    /// joined with newlines — or null when the stream carried none.
    ///
    /// Lines are split on <c>\n</c> and a trailing <c>\r</c> is dropped, as the Swift comment
    /// intends ("SSE allows \r\n; the comparison below must not depend on it"). Swift's own
    /// <c>String.split(separator: "\n")</c> never matches inside a <c>\r\n</c> grapheme, so a CRLF
    /// stream would find no frame there; this port does what the comment says.
    /// </summary>
    public static string? SubscriptionPayload(string sse)
    {
        ArgumentNullException.ThrowIfNull(sse);

        var armed = false;
        var parts = new List<string>();
        foreach (var rawLine in sse.Split('\n'))
        {
            var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            if (line == "event: " + SubscriptionEvent)
            {
                armed = true;
                parts.Clear();
                continue;
            }

            if (!armed)
            {
                continue;
            }

            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                parts.Add(line["data: ".Length..]);
            }
            else if (line.Length == 0)
            {
                break;
            }
        }

        return parts.Count == 0 ? null : string.Join('\n', parts);
    }

    /// <summary>
    /// The 5-hour and weekly quota windows, verbatim: percentages over 100 stay over 100, the way
    /// the provider sent them. Throws <see cref="JsonException"/> when the payload is not the
    /// expected shape — every field Swift declares non-optional must be present as a number.
    /// </summary>
    public static IReadOnlyList<LimitWindow> QuotaWindows(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        using var document = JsonDocument.Parse(json);
        var subscription = RequiredObject(document.RootElement, "subscription");
        var weekly = RequiredObject(subscription, "weekly");
        var window = RequiredObject(subscription, "window");

        var windowResetsAt = RequiredNumber(window, "resets_at");
        var windowUsed = RequiredNumber(window, "used_percent");
        var windowMinutes = RequiredNumber(window, "window_duration_mins");
        var weeklyResetsAt = RequiredNumber(weekly, "resets_at");
        var weeklyUsed = RequiredNumber(weekly, "used_percent");

        return
        [
            new LimitWindow
            {
                Id = "window",
                Label = "5-hour",
                UsedFraction = windowUsed / 100,
                ResetsAt = EpochSeconds(windowResetsAt),
                Duration = TimeSpan.FromSeconds(windowMinutes * 60),
            },
            new LimitWindow
            {
                Id = "weekly",
                Label = "Weekly",
                UsedFraction = weeklyUsed / 100,
                ResetsAt = EpochSeconds(weeklyResetsAt),
                Duration = TimeSpan.FromDays(7),
            },
        ];
    }

    // MARK: - Session logs

    /// <summary>Parses newline-separated JSON lines into samples; see <see cref="Samples(IEnumerable{string})"/>.</summary>
    public static IReadOnlyList<MuseSample> Samples(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Samples(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Parses complete JSON lines into samples. Anything else — other events, malformed lines,
    /// records without a timestamp — is skipped: a usage total must never be padded with guesses.
    /// </summary>
    public static IReadOnlyList<MuseSample> Samples(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var samples = new List<MuseSample>();
        foreach (var line in lines)
        {
            // Most lines are tool calls and transcripts, not usage: one substring check before
            // paying for the parser. A line can mention the event without being one, so the decode
            // still verifies the shape.
            if (line.Contains(Marker, StringComparison.Ordinal) && Sample(line) is { } sample)
            {
                samples.Add(sample);
            }
        }

        return samples;
    }

    /// <summary>
    /// The <c>yyyy-MM-dd</c> key the daily buckets file under, in <paramref name="zone"/>.
    /// </summary>
    public static string DayKey(DateTimeOffset date, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return LocalDay(date, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Billed tokens per local day, oldest first. Local logs are complete, so an unsampled today is
    /// a real zero, not pending: today always has a bucket.
    /// </summary>
    public static IReadOnlyList<MuseDailyBucket> DailyBuckets(
        IEnumerable<MuseSample> samples,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        var days = TotalsByDay(samples, zone);
        var todayKey = DayKey(now, zone);
        if (!days.ContainsKey(todayKey))
        {
            days[todayKey] = new DayTotals();
        }

        return days
            .Select(day => new MuseDailyBucket(day.Key, day.Value.Input + day.Value.Output))
            .OrderBy(bucket => bucket.StartDate, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Peak day, longest turn and streaks over the scanned window. Lifetime is unknowable from a
    /// bounded scan, so it stays blank rather than zero.
    /// </summary>
    public static MuseTokenSummary Summary(
        IReadOnlyCollection<MuseSample> samples,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(samples);

        var days = TotalsByDay(samples, zone);
        var activeDays = samples
            .Where(sample => sample.TotalTokens > 0)
            .Select(sample => LocalDay(sample.At, zone))
            .ToHashSet();
        var turns = days.Values
            .Where(day => day.LongestTurn is not null)
            .Select(day => day.LongestTurn!.Value)
            .ToList();

        return new MuseTokenSummary(
            LifetimeTokens: null,
            PeakDailyTokens: days.Count == 0 ? null : days.Values.Max(day => day.Input + day.Output),
            LongestRunningTurn: turns.Count == 0 ? null : turns.Max(),
            CurrentStreakDays: CurrentStreak(activeDays, LocalDay(now, zone)),
            LongestStreakDays: LongestStreak(activeDays));
    }

    /// <summary>
    /// Today's tokens, requests and reasoning share as count rows — Codenotch's derived reading
    /// from the logs alone (<c>windows(from:now:calendar:)</c>).
    /// </summary>
    public static IReadOnlyList<LimitWindow> Windows(
        IEnumerable<MuseSample> samples,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        var today = TotalsByDay(samples, zone).TryGetValue(DayKey(now, zone), out var totals)
            ? totals
            : new DayTotals();
        double? share = today.Output > 0 ? (double)today.Reasoning / today.Output : null;

        return
        [
            new LimitWindow
            {
                Id = "today",
                Label = "Tokens today",
                Used = Clamp(today.Input + today.Output),
                Detail = $"{LimitWindow.Compact(Clamp(today.Input))} in · {LimitWindow.Compact(Clamp(today.Output))} out",
            },
            new LimitWindow { Id = "requests", Label = "Requests today", Used = today.Requests },
            new LimitWindow
            {
                Id = "reasoning",
                Label = "Reasoning share",
                Detail = share is { } value ? Percent.Text(value) + "%" : "—",
            },
        ];
    }

    /// <summary>One line, if it is a completed model call with a timestamp; null otherwise.</summary>
    private static MuseSample? Sample(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !OptionalLong(root, "recorded_at", out var micro)
                || !OptionalObject(root, "payload", out var payload))
            {
                return null;
            }

            JsonElement? @event = null;
            if (payload is { } payloadElement && !OptionalObject(payloadElement, "event", out @event))
            {
                return null;
            }

            string? kind = null;
            JsonElement? usage = null;
            long? durationMs = null;
            if (@event is { } eventElement
                && (!MuseCredentials.OptionalString(eventElement, "kind", out kind)
                    || !OptionalObject(eventElement, "usage", out usage)
                    || !OptionalLong(eventElement, "duration_ms", out durationMs)))
            {
                return null;
            }

            long? input = null, output = null, reasoning = null, cached = null;
            if (usage is { } usageElement
                && (!OptionalLong(usageElement, "input_tokens", out input)
                    || !OptionalLong(usageElement, "output_tokens", out output)
                    || !OptionalLong(usageElement, "reasoning_tokens", out reasoning)
                    || !OptionalLong(usageElement, "cached_tokens", out cached)))
            {
                return null;
            }

            if (micro is not { } recordedAt || kind != Marker || usage is null)
            {
                return null;
            }

            // `recorded_at` is microseconds since the epoch.
            return new MuseSample(
                At: DateTimeOffset.UnixEpoch.AddTicks(checked(recordedAt * 10)),
                InputTokens: input ?? 0,
                OutputTokens: output ?? 0,
                ReasoningTokens: reasoning ?? 0,
                CachedTokens: cached ?? 0,
                Duration: durationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
        }
        catch
        {
            // Not JSON, or a timestamp no date can hold: not a request.
            return null;
        }
    }

    private sealed class DayTotals
    {
        public long Input { get; set; }

        public long Output { get; set; }

        public long Reasoning { get; set; }

        public int Requests { get; set; }

        public TimeSpan? LongestTurn { get; set; }
    }

    private static Dictionary<string, DayTotals> TotalsByDay(IEnumerable<MuseSample> samples, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(zone);

        var days = new Dictionary<string, DayTotals>(StringComparer.Ordinal);
        foreach (var sample in samples)
        {
            var key = DayKey(sample.At, zone);
            if (!days.TryGetValue(key, out var day))
            {
                day = new DayTotals();
                days[key] = day;
            }

            day.Input += sample.InputTokens;
            day.Output += sample.OutputTokens;
            day.Reasoning += sample.ReasoningTokens;
            day.Requests += 1;
            if (sample.Duration is { } turn)
            {
                day.LongestTurn = day.LongestTurn is { } held && held > turn ? held : turn;
            }
        }

        return days;
    }

    /// <summary>
    /// Active days back from today — starting at yesterday when today is idle, so a day without
    /// prompts pauses the streak instead of ending it.
    /// </summary>
    private static int CurrentStreak(HashSet<DateOnly> activeDays, DateOnly today)
    {
        var cursor = activeDays.Contains(today) ? today : today.AddDays(-1);
        var streak = 0;
        while (activeDays.Contains(cursor))
        {
            streak += 1;
            cursor = cursor.AddDays(-1);
        }

        return streak;
    }

    /// <summary>
    /// The longest run of active days in the scan window. Bounded like everything else here: a run
    /// still going at the oldest scanned day may run further back than the logs reach.
    /// </summary>
    private static int LongestStreak(HashSet<DateOnly> activeDays)
    {
        var longest = 0;
        foreach (var day in activeDays)
        {
            // Only count from run starts.
            if (activeDays.Contains(day.AddDays(-1)))
            {
                continue;
            }

            var run = 0;
            var cursor = day;
            while (activeDays.Contains(cursor))
            {
                run += 1;
                cursor = cursor.AddDays(1);
            }

            longest = Math.Max(longest, run);
        }

        return longest;
    }

    private static DateOnly LocalDay(DateTimeOffset date, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(date, zone).DateTime);

    private static int Clamp(long value) => (int)Math.Clamp(value, int.MinValue, int.MaxValue);

    private static DateTimeOffset EpochSeconds(double seconds) =>
        DateTimeOffset.UnixEpoch.AddTicks(checked((long)Math.Round(seconds * TimeSpan.TicksPerSecond)));

    private static JsonElement RequiredObject(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object
        && owner.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Object
            ? value
            : throw new JsonException($"'{name}' is missing or not an object");

    private static double RequiredNumber(JsonElement owner, string name) =>
        owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : throw new JsonException($"'{name}' is missing or not a number");

    /// <summary>A Swift <c>Int?</c> field: absent or null is nil, an integer is itself, anything else fails.</summary>
    private static bool OptionalLong(JsonElement owner, string name, out long? value)
    {
        value = null;
        if (!owner.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt64(out var number))
        {
            return false;
        }

        value = number;
        return true;
    }

    /// <summary>A Swift optional nested struct: absent or null is nil, an object is itself, anything else fails.</summary>
    private static bool OptionalObject(JsonElement owner, string name, out JsonElement? value)
    {
        value = null;
        if (!owner.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        value = property;
        return true;
    }
}
