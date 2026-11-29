using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Catalogo.Services;

/// <summary>
/// Optional, bounded representation of the device capabilities that Medusa
/// sends to <c>/Medusa/Status</c> and <c>/Medusa/Prepare</c> as a URL-encoded
/// JSON object. Unknown, missing or ill-typed fields are ignored so old
/// clients keep working exactly as before.
/// </summary>
public sealed class DeviceCapabilities
{
    /// <summary>
    /// Maximum accepted length of the <c>device</c> query value, in characters.
    /// </summary>
    public const int MaxJsonLength = 4096;

    private const int MaxListItems = 64;
    private const int MaxStringLength = 256;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [JsonPropertyName("max_width")]
    public int? MaxWidth { get; set; }

    [JsonPropertyName("video_codecs")]
    public List<string>? VideoCodecs { get; set; }

    [JsonPropertyName("supports_4k")]
    public bool? Supports4k { get; set; }

    [JsonPropertyName("supports_dv")]
    public bool? SupportsDv { get; set; }

    [JsonPropertyName("supports_hdr10")]
    public bool? SupportsHdr10 { get; set; }

    [JsonPropertyName("audio_codecs")]
    public List<string>? AudioCodecs { get; set; }

    [JsonPropertyName("audio_passthrough")]
    public string? AudioPassthrough { get; set; }

    [JsonPropertyName("preferred_audio")]
    public List<string>? PreferredAudio { get; set; }

    [JsonPropertyName("max_bitrate_bps")]
    public long? MaxBitrateBps { get; set; }

    /// <summary>
    /// Gets the validated JSON as received. When present it is forwarded to
    /// TOD verbatim so future fields also survive the round trip.
    /// </summary>
    [JsonIgnore]
    public string? RawJson { get; private set; }

    /// <summary>
    /// Parses a <c>device</c> query value. Returns <c>null</c> for absent,
    /// empty, oversized or malformed input.
    /// </summary>
    /// <param name="json">URL-decoded query value.</param>
    /// <returns>The parsed capabilities, or <c>null</c>.</returns>
    public static DeviceCapabilities? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxJsonLength)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 8
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var result = new DeviceCapabilities
            {
                MaxWidth = ReadInt32(root, "max_width"),
                VideoCodecs = ReadStrings(root, "video_codecs"),
                Supports4k = ReadBool(root, "supports_4k"),
                SupportsDv = ReadBool(root, "supports_dv"),
                SupportsHdr10 = ReadBool(root, "supports_hdr10"),
                AudioCodecs = ReadStrings(root, "audio_codecs"),
                AudioPassthrough = ReadString(root, "audio_passthrough"),
                PreferredAudio = ReadStrings(root, "preferred_audio"),
                MaxBitrateBps = ReadInt64(root, "max_bitrate_bps"),
                RawJson = json.Trim()
            };
            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses a <c>device</c> query value into <paramref name="capabilities"/>.
    /// </summary>
    /// <param name="json">URL-decoded query value.</param>
    /// <param name="capabilities">Parsed value, or <c>null</c>.</param>
    /// <returns><c>true</c> when the value was valid.</returns>
    public static bool TryParse(string? json, out DeviceCapabilities? capabilities)
    {
        capabilities = Parse(json);
        return capabilities is not null;
    }

    /// <summary>
    /// Returns the JSON forwarded to TOD. A parsed value keeps its original
    /// (validated) JSON; a programmatically built value is serialized with
    /// snake_case names and null fields omitted.
    /// </summary>
    /// <returns>JSON object text.</returns>
    public string ToJson()
        => string.IsNullOrWhiteSpace(RawJson)
            ? JsonSerializer.Serialize(this, SerializerOptions)
            : RawJson;

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static int? ReadInt32(JsonElement element, string name)
        => TryGetProperty(element, name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
                ? number
                : null;

    private static long? ReadInt64(JsonElement element, string name)
        => TryGetProperty(element, name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var number)
                ? number
                : null;

    private static bool? ReadBool(JsonElement element, string name)
        => TryGetProperty(element, name, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean()
                : null;

    private static string? ReadString(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return text.Length > MaxStringLength
            ? text[..MaxStringLength]
            : text;
    }

    private static List<string>? ReadStrings(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)
            || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<string>? result = null;
        foreach (var item in value.EnumerateArray())
        {
            if (result is null)
            {
                result = new List<string>();
            }

            if (result.Count >= MaxListItems || item.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var text = item.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                result.Add(text.Length > MaxStringLength ? text[..MaxStringLength] : text);
            }
        }

        return result;
    }
}
