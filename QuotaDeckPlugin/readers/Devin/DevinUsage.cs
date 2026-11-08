namespace QuotaDeck.Readers.Devin;

using System.Globalization;
using System.Text.Json;
using QuotaDeck.Core.Model;
using QuotaDeck.Core.Readers;

/// <summary>
/// Parses the quota in Devin's GetUserStatus response.
///
/// Port of Codenotch <c>Sources/Providers/DevinUsage.swift</c> (<c>windows(fromJSON:)</c> lines
/// 26-62 and <c>number(_:)</c> lines 64-73), labels and groups verbatim (lines 20-24).
///
/// The response nests the plan under <c>userStatus.planStatus</c>; it is not the cached plan-info
/// JSON from Devin Desktop's local database.
/// <list type="bullet">
/// <item><description>Percentages are remaining allowance, not usage, and may be fractional.</description></item>
/// <item><description>Protobuf JSON encodes 64-bit reset timestamps and balances as strings; numeric
/// representations are accepted too.</description></item>
/// <item><description>Reset timestamps are kept exactly as reported. A timestamp in the past is not
/// permission to invent a new cycle with the old usage.</description></item>
/// <item><description>The service drops <c>*QuotaRemainingPercent</c> when it hits 0 (fully used),
/// leaving the reset timestamp as the signal the quota is still metered. A missing percent with a
/// reset is therefore 0% remaining, not "not metered"; only when both are absent is there no
/// reading to fabricate.</description></item>
/// </list>
/// </summary>
public static class DevinUsage
{
    public const string DailyLabel = "Daily quota";

    public const string WeeklyLabel = "Weekly quota";

    public const string OverageLabel = "Extra usage balance";

    public const string UsageGroup = "Usage";

    public const string ExtraGroup = "Extra usage";

    /// <summary>
    /// The daily and weekly quotas (unless hidden), then the overage balance when one is reported.
    /// Throws <see cref="ReaderError.BadResponse"/> with status 0 for a body that is not the
    /// expected shape or carries no reading at all — the Swift <c>badResponse(status: 0)</c>, not
    /// "nothing metered".
    /// </summary>
    public static IReadOnlyList<LimitWindow> Windows(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new ReaderException(ReaderError.BadResponse(0));
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("userStatus", out var user)
                || user.ValueKind != JsonValueKind.Object
                || !user.TryGetProperty("planStatus", out var plan)
                || plan.ValueKind != JsonValueKind.Object)
            {
                throw new ReaderException(ReaderError.BadResponse(0));
            }

            var windows = new List<LimitWindow>(3);
            foreach (var (id, label) in new[] { ("daily", DailyLabel), ("weekly", WeeklyLabel) })
            {
                var hidden = id == "daily" ? "hideDailyQuota" : "hideWeeklyQuota";
                if (IsTrue(Property(plan, hidden)))
                {
                    continue;
                }

                var reset = Number(Property(plan, $"{id}QuotaResetAtUnix")) is { } seconds && seconds > 0
                    ? FromUnixSeconds(seconds)
                    : (DateTimeOffset?)null;

                // The service omits *QuotaRemainingPercent at 0; a reset timestamp without it means
                // fully used, not unmetered. An out-of-range percent beside a reset reads the same
                // way, exactly as the Swift if/else-if falls through.
                double remaining;
                if (Number(Property(plan, $"{id}QuotaRemainingPercent")) is { } percent && percent is >= 0 and <= 100)
                {
                    remaining = percent;
                }
                else if (reset is not null)
                {
                    remaining = 0;
                }
                else
                {
                    continue;
                }

                windows.Add(new LimitWindow
                {
                    Id = id,
                    Group = UsageGroup,
                    Label = label,
                    UsedFraction = (100 - remaining) / 100,
                    ResetsAt = reset,
                });
            }

            // Overage is appended before the empty guard so a response that reports only an
            // overage balance is still a valid reading, not a bad response.
            if (Number(Property(plan, "overageBalanceMicros")) is { } micros && micros >= 0
                && Cents(micros) is { } cents)
            {
                var formatted = (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);
                windows.Add(new LimitWindow
                {
                    Id = "overage",
                    Group = ExtraGroup,
                    Label = OverageLabel,
                    Used = cents,
                    UsedText = "$" + formatted,
                });
            }

            if (windows.Count == 0)
            {
                throw new ReaderException(ReaderError.BadResponse(0));
            }

            return windows;
        }
    }

    /// <summary>
    /// <c>Int(exactly: (micros / 10_000).rounded())</c>: whole cents, half away from zero. Swift's
    /// <c>Int</c> is 64-bit and <see cref="LimitWindow.Used"/> is 32-bit, so a balance past
    /// <see cref="int.MaxValue"/> cents (about $21.4 million) is dropped here like the Swift
    /// reader drops one past <c>Int.max</c> — the quota windows are kept either way.
    /// </summary>
    private static int? Cents(double micros)
    {
        var cents = Math.Round(micros / 10_000, MidpointRounding.AwayFromZero);
        return cents is >= 0 and <= int.MaxValue ? (int)cents : null;
    }

    private static JsonElement? Property(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value : null;

    /// <summary>
    /// <c>plan[hidden] as? Bool == true</c>. A JSON <c>true</c>, and — through Foundation's
    /// NSNumber bridging, which casts an exact 1 to <c>true</c> — the number 1.
    /// </summary>
    private static bool IsTrue(JsonElement? value) => value switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.Number } number => number.TryGetDouble(out var one) && one == 1,
        _ => false,
    };

    /// <summary>
    /// A finite number from a JSON number or a numeric string; booleans, null, objects and
    /// non-finite values ("NaN", "Infinity", "1e999") are no number at all. Strings parse the way
    /// Swift's <c>Double.init</c> does: no surrounding whitespace, no thousands separators.
    /// </summary>
    private static double? Number(JsonElement? value)
    {
        double? result = value switch
        {
            { ValueKind: JsonValueKind.Number } number when number.TryGetDouble(out var parsed) => parsed,
            { ValueKind: JsonValueKind.String } text when double.TryParse(
                text.GetString(),
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => null,
        };

        return result is { } finite && double.IsFinite(finite) ? finite : null;
    }

    /// <summary>
    /// <c>Date(timeIntervalSince1970:)</c>. Swift's date holds any finite interval; one past
    /// <see cref="DateTimeOffset.MaxValue"/> reads as MaxValue — far future — rather than throwing.
    /// </summary>
    private static DateTimeOffset FromUnixSeconds(double seconds)
    {
        try
        {
            return DateTimeOffset.UnixEpoch.AddSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTimeOffset.MaxValue;
        }
    }
}
