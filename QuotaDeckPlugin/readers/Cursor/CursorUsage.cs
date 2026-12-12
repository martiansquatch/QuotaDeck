namespace QuotaDeck.Readers.Cursor;

using System.Globalization;
using System.Text.Json;
using QuotaDeck.Core.Model;
using QuotaDeck.Core.Readers;

/// <summary>
/// Parses Cursor's <c>GET /api/usage-summary</c>.
///
/// Port of Codenotch <c>Sources/Providers/CursorUsage.swift</c> (<c>enum CursorUsage</c>:
/// <c>modelsLabel</c>, <c>plan(fromJSON:)</c>, <c>headlineID(in:)</c>, <c>windows(fromJSON:)</c>,
/// <c>spendWindow(...)</c>, <c>percent(_:)</c>, <c>date(_:)</c>). The labels are Codenotch's English
/// strings; QuotaDeck has no localisation layer.
///
/// Recorded from a live free account:
/// <code>
/// { "billingCycleStart": "2026-08-24T03:32:15.933Z",
///   "billingCycleEnd":   "2026-09-24T03:32:15.933Z",
///   "membershipType": "free", "isUnlimited": false,
///   "individualUsage": {
///     "plan": { "enabled": true, "used": 0, "limit": 0, "remaining": 0,
///               "breakdown": { "included": 0, "bonus": 19, "total": 19 },
///               "autoPercentUsed": 0, "apiPercentUsed": 19,
///               "totalPercentUsed": 9.5 },
///     "onDemand": { "enabled": false, "used": 0, "limit": null } } }
/// </code>
/// Enterprise / team plans ship a different shape — no <c>plan</c> percentages, just a hard
/// <c>overall</c> ceiling:
/// <code>
/// { "membershipType": "enterprise", "limitType": "team",
///   "individualUsage": {
///     "overall": { "enabled": true, "used": 6907, "limit": 45000, "remaining": 38093 } },
///   "teamUsage": {
///     "onDemand": { "enabled": true, "used": 0, "limit": 1000000 } } }
/// </code>
///
/// Cursor meters an <b>allowance, not a request count</b>. Plan &amp; Usage has two bars. The ring
/// follows <b>Auto</b> (<c>autoPercentUsed</c>) — Cursor Models, Grok, Composer. API
/// (<c>apiPercentUsed</c>) is a separate bucket. <c>totalPercentUsed</c> is a blend of the two and is
/// not a row here.
///
/// The <c>used</c>/<c>limit</c> pair sits at zero on a free plan even while real usage is happening,
/// because the allowance arrives as <c>breakdown.bonus</c> rather than as a dollar limit. Enterprise
/// is the opposite: there is no percentage field, so <c>used</c>/<c>limit</c> on <c>overall</c> is
/// the reading.
/// </summary>
public static class CursorUsage
{
    /// <summary>The Auto bar: Cursor Models, Grok, Composer.</summary>
    public const string ModelsLabel = "Auto usage";

    public const string ApiLabel = "API usage";

    public const string OnDemandLabel = "On demand";

    public const string IncludedLabel = "Included usage";

    public const string TeamOnDemandLabel = "Team on demand";

    /// <summary>
    /// The account's named tier from the response's <c>membershipType</c>, trimmed; nil when the
    /// field is missing, blank or the text is not a JSON object.
    /// </summary>
    public static string? Plan(string json)
    {
        if (ParseObject(json) is not { } root)
        {
            return null;
        }

        return root.TryGetProperty("membershipType", out var membership)
            && membership.ValueKind == JsonValueKind.String
            && membership.GetString()?.Trim() is { Length: > 0 } plan
                ? plan
                : null;
    }

    /// <summary>
    /// The window the ring should mean. Cursor Models when that window exists, never the blended
    /// total, never API — and on an enterprise/team plan, which reports neither, the hard
    /// <c>included</c> ceiling. "api" is Swift's last resort, kept as it is.
    /// </summary>
    public static string HeadlineId(IReadOnlyList<LimitWindow> windows)
    {
        ArgumentNullException.ThrowIfNull(windows);

        if (windows.Any(window => window.Id == "auto"))
        {
            return "auto";
        }

        if (windows.Any(window => window.Id == "included"))
        {
            return "included";
        }

        return "api";
    }

    /// <summary>
    /// The windows the response meters. Text that is not a JSON object is
    /// <see cref="ReaderError.BadResponse"/> with status 0; a readable response with nothing to meter
    /// is <see cref="ReaderError.NothingMetered"/>, never a silent zero.
    /// </summary>
    public static IReadOnlyList<LimitWindow> Windows(string json)
    {
        if (ParseObject(json) is not { } root)
        {
            throw new ReaderException(ReaderError.BadResponse(0));
        }

        var resetsAt = Date(root, "billingCycleEnd");
        TimeSpan? duration = Date(root, "billingCycleStart") is { } start && resetsAt is { } end
            ? end - start
            : null;
        var usage = Object(root, "individualUsage");
        var plan = Object(usage, "plan");
        var team = Object(root, "teamUsage");

        var windows = new List<LimitWindow>();

        // Zero is a reading, not an absence — a fresh month is 0% on this bar.
        if (Percent(plan, "autoPercentUsed") is { } models)
        {
            windows.Add(new LimitWindow
            {
                Id = "auto",
                Label = ModelsLabel,
                UsedFraction = models,
                ResetsAt = resetsAt,
                Duration = duration,
            });
        }

        // It is only worth a row when it has actually been touched.
        if (Percent(plan, "apiPercentUsed") is { } api && api > 0)
        {
            windows.Add(new LimitWindow
            {
                Id = "api",
                Label = ApiLabel,
                UsedFraction = api,
                ResetsAt = resetsAt,
                Duration = duration,
            });
        }

        if (SpendWindow(Object(usage, "onDemand"), "on_demand", OnDemandLabel, resetsAt, duration) is { } onDemand)
        {
            windows.Add(onDemand);
        }

        // Enterprise / team plans omit `plan` entirely and meter a hard `overall` ceiling instead.
        // The window id stays `included` so the headline id still resolves.
        if (windows.Count == 0
            && SpendWindow(Object(usage, "overall"), "included", IncludedLabel, resetsAt, duration) is { } overall)
        {
            windows.Add(overall);
        }

        if (SpendWindow(Object(team, "onDemand"), "team_on_demand", TeamOnDemandLabel, resetsAt, duration) is { } teamOnDemand
            && (teamOnDemand.UsedFraction ?? 0) > 0)
        {
            windows.Add(teamOnDemand);
        }

        if (windows.Count > 0)
        {
            return windows;
        }

        var membership = root.TryGetProperty("membershipType", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString() ?? "this"
            : "this";
        if (root.TryGetProperty("isUnlimited", out var unlimited) && unlimited.ValueKind == JsonValueKind.True)
        {
            throw new ReaderException(
                ReaderError.NothingMetered($"Unlimited on the {membership} plan — nothing to meter"));
        }

        throw new ReaderException(
            ReaderError.NothingMetered($"The {membership} plan has nothing for Cursor to meter yet"));
    }

    /// <summary>
    /// A dollar-denominated bucket, used where a plan states a real ceiling: switched on, with a
    /// positive limit and a numeric <c>used</c>.
    /// </summary>
    private static LimitWindow? SpendWindow(
        JsonElement? bucket,
        string id,
        string label,
        DateTimeOffset? resetsAt,
        TimeSpan? duration)
    {
        if (bucket is not { } value
            || !value.TryGetProperty("enabled", out var enabled)
            || enabled.ValueKind != JsonValueKind.True
            || Number(value, "limit") is not { } limit
            || limit <= 0
            || Number(value, "used") is not { } used)
        {
            return null;
        }

        return new LimitWindow
        {
            Id = id,
            Label = label,
            UsedFraction = used / limit,
            ResetsAt = resetsAt,
            Duration = duration,
        };
    }

    /// <summary>Cursor reports 0–100; the rest of the app works in 0–1.</summary>
    private static double? Percent(JsonElement? parent, string name) =>
        Number(parent, name) is { } percent ? percent / 100 : null;

    /// <summary>
    /// A JSON number, or nil for a missing field, <c>null</c> or any other type — Swift's
    /// <c>as? NSNumber</c>.
    /// </summary>
    private static double? Number(JsonElement? parent, string name)
    {
        if (parent is not { } value
            || !value.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.Number
            || !property.TryGetDouble(out var number)
            || !double.IsFinite(number))
        {
            return null;
        }

        return number;
    }

    /// <summary>A child object, or nil when the parent is absent or the field is another type.</summary>
    private static JsonElement? Object(JsonElement? parent, string name) =>
        parent is { } value
        && value.TryGetProperty(name, out var property)
        && property.ValueKind == JsonValueKind.Object
            ? property
            : null;

    private static JsonElement? ParseObject(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// An internet date-time, fractional seconds first and plain second — each of Swift's two
    /// <c>ISO8601DateFormatter</c>s refuses the other's form. A stamp without a zone designator is
    /// nil, as <c>.withInternetDateTime</c> rejects it: it is not local time.
    /// </summary>
    private static DateTimeOffset? Date(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.String
            || property.GetString() is not { } text
            || !HasZoneDesignator(text))
        {
            return null;
        }

        foreach (var format in new[] { "yyyy-MM-dd'T'HH:mm:ss'.'FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK" })
        {
            if (DateTimeOffset.TryParseExact(
                    text,
                    format,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    /// <summary>
    /// A 'Z', or a '+'/'-' offset after the seconds. Everything before position 19 is the date and
    /// time themselves, where '-' is a separator.
    /// </summary>
    private static bool HasZoneDesignator(string text)
    {
        if (text.EndsWith('Z') || text.EndsWith('z'))
        {
            return true;
        }

        return text.Length > 19 && text.IndexOfAny(['+', '-'], 19) >= 0;
    }
}
