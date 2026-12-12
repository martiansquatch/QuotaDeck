namespace QuotaDeck.Core.Settings;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// A provider's own options: the free-form <c>options</c> object under a provider in config.json.
///
/// Not a Swift port. Codenotch keeps per-provider preferences as individual <c>Preferences</c>
/// fields (for example <c>storedShowCodexExtraLimits()</c>); QuotaDeck's core does not know each
/// reader's options, so it carries them as a bag and each reader module reads its own keys with a
/// default. Parsing is tolerant on purpose — a hand-edited file must never take the whole config
/// down: a missing or non-object <c>options</c> is an empty bag, keys are matched ignoring case, a
/// key no reader asks for is kept (and written back) but otherwise ignored, and a value of the wrong
/// type reads as the default.
/// </summary>
[JsonConverter(typeof(ProviderOptionsConverter))]
public sealed class ProviderOptions
{
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The keys present in the file, in no particular order.</summary>
    public IReadOnlyCollection<string> Keys => this._values.Keys;

    /// <summary>The number of keys present.</summary>
    public int Count => this._values.Count;

    /// <summary>
    /// A boolean option. <c>true</c>/<c>false</c> are honoured; anything else — absent, a string,
    /// a number, null — is <paramref name="fallback"/>.
    /// </summary>
    public bool GetBool(string key, bool fallback) =>
        this._values.TryGetValue(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    /// <summary>A string option; anything but a JSON string is <paramref name="fallback"/>.</summary>
    public string GetString(string key, string fallback) =>
        this._values.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

    /// <summary>Sets a boolean option (used by tests and by code that writes a default back).</summary>
    public void Set(string key, bool value) =>
        this._values[key] = JsonSerializer.SerializeToElement(value);

    /// <summary>Sets a string option.</summary>
    public void Set(string key, string value) =>
        this._values[key] = JsonSerializer.SerializeToElement(value);

    internal void SetRaw(string key, JsonElement value) => this._values[key] = value;

    internal IEnumerable<KeyValuePair<string, JsonElement>> Raw => this._values;
}

/// <summary>
/// Reads an <c>options</c> object into a <see cref="ProviderOptions"/>, and reads anything that is
/// not an object (a string, an array, a number, null) as an empty bag instead of failing the load.
/// </summary>
public sealed class ProviderOptionsConverter : JsonConverter<ProviderOptions>
{
    public override bool HandleNull => true;

    public override ProviderOptions Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var result = new ProviderOptions();
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return result;
        }

        using var document = JsonDocument.ParseValue(ref reader);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            result.SetRaw(property.Name, property.Value.Clone());
        }

        return result;
    }

    public override void Write(Utf8JsonWriter writer, ProviderOptions value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value is not null)
        {
            foreach (var (key, element) in value.Raw)
            {
                writer.WritePropertyName(key);
                element.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }
}
