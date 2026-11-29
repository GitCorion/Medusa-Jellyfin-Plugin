using System.Text.Json;
using Jellyfin.Plugin.Catalogo.Services;
using Xunit;

namespace Jellyfin.Plugin.Catalogo.Tests;

/// <summary>
/// Contrato del parámetro opcional <c>device</c>: snake_case, tolerante con
/// campos desconocidos y acotado en tamaño.
/// </summary>
public class DeviceCapabilitiesTests
{
    [Fact]
    public void Parse_ReadsAllSnakeCaseFieldsAndIgnoresUnknown()
    {
        const string json = """
            {
              "max_width": 1920,
              "video_codecs": ["h264", "hevc"],
              "supports_4k": false,
              "supports_dv": false,
              "supports_hdr10": true,
              "audio_codecs": ["aac", "ac3"],
              "audio_passthrough": "off",
              "preferred_audio": ["castellano"],
              "max_bitrate_bps": 120000000,
              "future_field": {"nested": true}
            }
            """;

        var capabilities = Assert.IsType<DeviceCapabilities>(DeviceCapabilities.Parse(json));

        Assert.Equal(1920, capabilities.MaxWidth);
        Assert.Equal(new[] { "h264", "hevc" }, capabilities.VideoCodecs);
        Assert.False(capabilities.Supports4k);
        Assert.False(capabilities.SupportsDv);
        Assert.True(capabilities.SupportsHdr10);
        Assert.Equal(new[] { "aac", "ac3" }, capabilities.AudioCodecs);
        Assert.Equal("off", capabilities.AudioPassthrough);
        Assert.Equal(new[] { "castellano" }, capabilities.PreferredAudio);
        Assert.Equal(120000000, capabilities.MaxBitrateBps);
    }

    [Fact]
    public void Parse_MissingFieldsDegradeToNull()
    {
        var capabilities = Assert.IsType<DeviceCapabilities>(DeviceCapabilities.Parse("{}"));

        Assert.Null(capabilities.MaxWidth);
        Assert.Null(capabilities.VideoCodecs);
        Assert.Null(capabilities.Supports4k);
        Assert.Null(capabilities.SupportsDv);
        Assert.Null(capabilities.SupportsHdr10);
        Assert.Null(capabilities.AudioCodecs);
        Assert.Null(capabilities.AudioPassthrough);
        Assert.Null(capabilities.PreferredAudio);
        Assert.Null(capabilities.MaxBitrateBps);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("\"texto\"")]
    public void Parse_InvalidOrAbsentValueDegradesToNull(string? json)
        => Assert.Null(DeviceCapabilities.Parse(json));

    [Fact]
    public void Parse_IgnoresIllTypedFieldsInsteadOfFailing()
    {
        var capabilities = Assert.IsType<DeviceCapabilities>(DeviceCapabilities.Parse(
            """
            {"max_width":"1920","supports_4k":"false","video_codecs":[1,"h264"],"max_bitrate_bps":120000000}
            """));

        Assert.Null(capabilities.MaxWidth);
        Assert.Null(capabilities.Supports4k);
        Assert.Equal(new[] { "h264" }, capabilities.VideoCodecs);
        Assert.Equal(120000000, capabilities.MaxBitrateBps);
    }

    [Fact]
    public void Parse_OversizedValueIsRejected()
    {
        var json = "{\"audio_passthrough\":\"" + new string('a', DeviceCapabilities.MaxJsonLength) + "\"}";

        Assert.Null(DeviceCapabilities.Parse(json));
    }

    [Fact]
    public void ToJson_ForwardsOriginalValidatedJson()
    {
        const string json = "{\"max_width\":1920,\"future_field\":1}";

        var capabilities = Assert.IsType<DeviceCapabilities>(DeviceCapabilities.Parse(json));

        Assert.Equal(json, capabilities.ToJson());
    }

    [Fact]
    public void ToJson_ProgrammaticValueUsesSnakeCaseAndOmitsNulls()
    {
        var json = JsonDocument.Parse(new DeviceCapabilities
        {
            MaxWidth = 1920,
            Supports4k = false,
            PreferredAudio = new List<string> { "castellano" }
        }.ToJson()).RootElement;

        Assert.Equal(1920, json.GetProperty("max_width").GetInt32());
        Assert.False(json.GetProperty("supports_4k").GetBoolean());
        Assert.Equal("castellano", json.GetProperty("preferred_audio")[0].GetString());
        Assert.False(json.TryGetProperty("supports_dv", out _));
        Assert.False(json.TryGetProperty("RawJson", out _));
    }
}
