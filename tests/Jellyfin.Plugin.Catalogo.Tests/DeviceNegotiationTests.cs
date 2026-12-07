using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Catalogo.Api;
using Jellyfin.Plugin.Catalogo.Playback;
using Jellyfin.Plugin.Catalogo.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Catalogo.Tests;

/// <summary>
/// Negociación consciente del dispositivo: selección de TOD, match_score y
/// correspondencia MediaSource.Id -&gt; release aunque Path ya sea local.
/// </summary>
public class DeviceNegotiationTests
{
    private const string DeviceJson = """
        {"max_width":1920,"video_codecs":["h264","hevc"],"supports_4k":false,"supports_dv":false,"supports_hdr10":false,"audio_codecs":["aac","ac3"],"audio_passthrough":"off","preferred_audio":["castellano"],"max_bitrate_bps":120000000}
        """;

    private const string SelectedStatus = """
        {
          "key": "movie:tmdb:1",
          "release_id": 109,
          "recommended_release_id": 777,
          "selection": {
            "matched_release_id": 109,
            "reason": "device_match",
            "score_breakdown": [{"rule":"audio_language","points":5}]
          },
          "versions": [
            {"release_id":109,"label":"1080p Cast","available":true,"compatible":true,"match_score":12.5},
            {"release_id":777,"label":"4K HDR","available":true,"compatible":true,"match_score":3.0}
          ],
          "stream_ready": true
        }
        """;

    [Fact]
    public async Task Status_SelectionMatchedReleaseIsPrimaryAndStatusIsUnchanged()
    {
        var (controller, _, path) = CreateController(SelectedStatus);
        try
        {
            var result = await controller.Status(Guid.NewGuid(), null, CancellationToken.None);

            var json = ToJson(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal(109, json.GetProperty("recommended_release_id").GetInt32());
            Assert.Equal(
                12.5,
                json.GetProperty("versions")[0].GetProperty("match_score").GetDouble());
            Assert.Equal(
                3.0,
                json.GetProperty("versions")[1].GetProperty("match_score").GetDouble());
            // El status se reenvía sin reescribirlo.
            var status = json.GetProperty("status");
            Assert.Equal(777, status.GetProperty("recommended_release_id").GetInt32());
            Assert.Equal(
                "device_match",
                status.GetProperty("selection").GetProperty("reason").GetString());
            Assert.Equal(
                "audio_language",
                status.GetProperty("selection").GetProperty("score_breakdown")[0]
                    .GetProperty("rule").GetString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Status_WithoutSelection_KeepsExistingRecommendationHeuristic()
    {
        const string body = """
            {
              "key": "movie:tmdb:1",
              "release_id": 109,
              "recommended_release_id": 777,
              "versions": [
                {"release_id":777,"label":"4K HDR","available":true,"compatible":true,"match_score":9},
                {"release_id":109,"label":"1080p Cast","available":false,"compatible":true,"match_score":1}
              ]
            }
            """;
        var (controller, _, path) = CreateController(body);
        try
        {
            var result = await controller.Status(Guid.NewGuid(), null, CancellationToken.None);

            var json = ToJson(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal(777, json.GetProperty("recommended_release_id").GetInt32());
            Assert.Equal(
                9,
                json.GetProperty("versions")[0].GetProperty("match_score").GetDouble());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Status_WithNullSelection_FallsBackToHeuristics()
    {
        const string body = """
            {
              "key": "movie:tmdb:1",
              "release_id": 109,
              "recommended_release_id": 777,
              "selection": {"matched_release_id": null, "reason": "none", "score_breakdown": []},
              "versions": [
                {"release_id":777,"label":"4K HDR","available":true,"compatible":true}
              ]
            }
            """;
        var (controller, _, path) = CreateController(body);
        try
        {
            var result = await controller.Status(Guid.NewGuid(), null, CancellationToken.None);

            var json = ToJson(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal(777, json.GetProperty("recommended_release_id").GetInt32());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Status_MapsMediaSourcesToReleasesAfterApplyLocalPath()
    {
        const string localPath = "/mnt/fichier/Peliculas/Big Fish (2003)/Big Fish (2003).mkv";
        var rewritten = new MediaSourceInfo
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "1080p Cast",
            Path = "http://127.0.0.1:8773/play?key=movie%3Atmdb%3A1&release=109&download=0",
            Protocol = MediaProtocol.Http,
            IsRemote = true,
            Container = "strm"
        };
        Assert.True(CatalogoMediaSourceManager.ApplyLocalPath(
            rewritten, localPath, "mkv", fileExists: p => p == localPath));
        Assert.Equal(localPath, rewritten.Path);
        Assert.DoesNotContain("release=", rewritten.Path, StringComparison.Ordinal);
        Assert.Equal(109, CatalogoMediaSourceManager.ReleaseOf(rewritten));

        var second = new MediaSourceInfo
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "4K HDR",
            Path = "http://127.0.0.1:8773/play?key=movie%3Atmdb%3A1&release=777&download=0",
            Protocol = MediaProtocol.Http,
            Container = "strm"
        };
        var (controller, _, path) = CreateController(
            SelectedStatus, new[] { rewritten, second }, "movie%3Atmdb%3A1");
        try
        {
            var result = await controller.Status(Guid.NewGuid(), null, CancellationToken.None);

            var json = ToJson(Assert.IsType<OkObjectResult>(result).Value);
            var map = json.GetProperty("media_source_versions").EnumerateArray().ToList();
            Assert.Equal(2, map.Count);
            // Sin reordenar: se respeta el orden de MediaSources de Jellyfin.
            Assert.Equal(rewritten.Id, map[0].GetProperty("media_source_id").GetString());
            Assert.Equal(109, map[0].GetProperty("release_id").GetInt32());
            Assert.Equal(second.Id, map[1].GetProperty("media_source_id").GetString());
            Assert.Equal(777, map[1].GetProperty("release_id").GetInt32());
            Assert.Equal(109, json.GetProperty("recommended_release_id").GetInt32());
            Assert.Equal(rewritten.Id, json.GetProperty("recommended_media_source_id").GetString());
            Assert.Equal(
                rewritten.Id,
                json.GetProperty("versions")[0].GetProperty("media_source_id").GetString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Status_SelectionWithoutMatchingSource_DoesNotPickUnrelatedSource()
    {
        const string body = """
            {
              "key": "movie:tmdb:1",
              "release_id": 109,
              "selection": {"matched_release_id": 999, "reason": "device_match", "score_breakdown": []},
              "versions": [
                {"release_id":999,"label":"Versión no montada","available":true,"compatible":true,"match_score":20}
              ]
            }
            """;
        var source = new MediaSourceInfo
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "1080p Cast",
            Path = "http://127.0.0.1:8773/play?key=movie%3Atmdb%3A1&release=109&download=0",
            Protocol = MediaProtocol.Http,
            Container = "strm"
        };
        var (controller, _, path) = CreateController(body, new[] { source });
        try
        {
            var result = await controller.Status(Guid.NewGuid(), null, CancellationToken.None);

            var json = ToJson(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal(999, json.GetProperty("recommended_release_id").GetInt32());
            Assert.Equal(
                JsonValueKind.Null,
                json.GetProperty("recommended_media_source_id").ValueKind);
            Assert.True(json.GetProperty("recommendation_pending").GetBoolean());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Status_ForwardsDeviceParamAndDerivesLegacyParams()
    {
        var (controller, handler, path) = CreateController(SelectedStatus);
        try
        {
            var result = await controller.Status(
                Guid.NewGuid(), null, CancellationToken.None, device: DeviceJson);

            Assert.IsType<OkObjectResult>(result);
            var url = Assert.Single(handler.Requests).RequestUri!.ToString();
            Assert.Contains("&max_width=1920", url);
            Assert.Contains("&supports_4k=0", url);
            Assert.Contains("&supports_dv=0", url);
            var device = DeviceFromUrl(url);
            Assert.Equal("h264", device.GetProperty("video_codecs")[0].GetString());
            Assert.Equal("castellano", device.GetProperty("preferred_audio")[0].GetString());
            Assert.Equal(120000000, device.GetProperty("max_bitrate_bps").GetInt64());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Prepare_ForwardsDeviceParamAndDerivesLegacyParams()
    {
        var (controller, handler, path) = CreateController(
            """{"prepared":true,"release_id":109}""");
        try
        {
            var result = await controller.Prepare(
                Guid.NewGuid(), null, CancellationToken.None, device: DeviceJson);

            Assert.Equal(202, Assert.IsType<ObjectResult>(result).StatusCode);
            var url = Assert.Single(handler.Requests).RequestUri!.ToString();
            Assert.Contains("/prepare?key=movie%3Atmdb%3A1", url);
            Assert.Contains("&max_width=1920", url);
            Assert.Contains("&supports_4k=0", url);
            Assert.Contains("&supports_dv=0", url);
            Assert.True(DeviceFromUrl(url).GetProperty("supports_hdr10").ValueKind == JsonValueKind.False);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Status_ExplicitLegacyParamOverridesDeviceValue()
    {
        var (controller, handler, path) = CreateController(SelectedStatus);
        try
        {
            await controller.Status(
                Guid.NewGuid(), null, CancellationToken.None,
                maxWidth: 1280, supports4k: true, device: DeviceJson);

            var url = Assert.Single(handler.Requests).RequestUri!.ToString();
            Assert.Contains("&max_width=1280", url);
            Assert.Contains("&supports_4k=1", url);
            Assert.Contains("&supports_dv=0", url);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static (CatalogoController Controller, RecordingHandler Handler, string Path)
        CreateController(
            string body,
            IReadOnlyList<MediaSourceInfo>? sources = null,
            string encodedKey = "movie%3Atmdb%3A1")
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.strm");
        File.WriteAllText(
            path,
            $"http://127.0.0.1:8773/play?key={encodedKey}&release=109&download=0\n");

        var handler = new RecordingHandler(body);
        var proxy = new CatalogoProxyClient(new HttpClient(handler));
        var item = new MovieWithSources
        {
            Id = Guid.NewGuid(),
            Path = path,
            RunTimeTicks = 3224L * TimeSpan.TicksPerSecond,
            Sources = sources ?? Array.Empty<MediaSourceInfo>()
        };
        var library = DispatchProxy.Create<ILibraryManager, MedusaContractTests.LibraryManagerProxy>();
        ((MedusaContractTests.LibraryManagerProxy)(object)library).Handler =
            (method, _) => method.Name == nameof(ILibraryManager.GetItemById)
                ? item
                : throw new NotSupportedException(method.Name);

        var controller = new CatalogoController(
            library, proxy, NullLogger<CatalogoController>.Instance);
        return (controller, handler, path);
    }

    private static JsonElement ToJson(object? value)
    {
        Assert.NotNull(value);
        return JsonSerializer.SerializeToElement(value, value!.GetType());
    }

    private static JsonElement DeviceFromUrl(string url)
    {
        const string marker = "&device=";
        var start = url.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, url);
        var value = url[(start + marker.Length)..];
        var end = value.IndexOf('&', StringComparison.Ordinal);
        if (end >= 0)
        {
            value = value[..end];
        }
        return JsonDocument.Parse(Uri.UnescapeDataString(value)).RootElement;
    }

    private sealed class MovieWithSources : Movie
    {
        public IReadOnlyList<MediaSourceInfo> Sources { get; set; } = Array.Empty<MediaSourceInfo>();

        public override IReadOnlyList<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution)
            => Sources;
    }

    [Fact]
    public void HideUnsupportedAudio_Keeps_Decodable_Tracks()
    {
        var source = new MediaSourceInfo
        {
            Id = "source-1",
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Codec = "eac3" },
                new() { Index = 2, Type = MediaStreamType.Audio, Codec = "truehd" },
            }
        };

        var result = CatalogoMediaSourceManager.HideUnsupportedAudio(new[] { source });

        Assert.Equal(2, source.MediaStreams!.Count);
        Assert.DoesNotContain(source.MediaStreams, stream => stream.Codec == "truehd");
        Assert.Contains(source.MediaStreams, stream => stream.Codec == "eac3");
        Assert.Single(result);
    }

    [Fact]
    public void HideUnsupportedAudio_Keeps_Everything_When_No_Compatible_Track()
    {
        var source = new MediaSourceInfo
        {
            Id = "source-2",
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 1, Type = MediaStreamType.Audio, Codec = "truehd" },
            }
        };

        CatalogoMediaSourceManager.HideUnsupportedAudio(new[] { source });
        Assert.Single(source.MediaStreams!);
    }

    [Fact]
    public async Task Status_LibrarySourceDoesNotRecommendColdReleaseVariant()
    {
        const string libraryBody = """
            {
              "key": "movie:tmdb:258509",
              "source": "library",
              "stream_ready": true,
              "release_id": null,
              "recommended_release_id": null,
              "selection": {"matched_release_id": null, "reason": "library"},
              "versions": [
                {"release_id":81604,"label":"1080p DTS 5.1","available":true,"compatible":true},
                {"release_id":81606,"label":"1080p DTS-HD MA 7.1","available":false,"compatible":true}
              ]
            }
            """;
        var coldRemux = new MediaSourceInfo
        {
            Id = "ms-cold-81606",
            Name = "Alvin - 1080p - DTS-HD MA 7.1",
            Path = "http://127.0.0.1:8773/play?key=movie%3Atmdb%3A258509&download=0&release=81606",
            Protocol = MediaProtocol.Http,
            Container = "strm"
        };
        var mainStrm = new MediaSourceInfo
        {
            Id = "ms-main",
            Name = "Alvin (2015)",
            Path = "http://127.0.0.1:8773/play?key=movie%3Atmdb%3A258509&download=0",
            Protocol = MediaProtocol.Http,
            Container = "strm"
        };
        var mainStrmPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.strm");
        File.WriteAllText(
            mainStrmPath,
            "http://127.0.0.1:8773/play?key=movie%3Atmdb%3A258509&download=0\n");
        var handler = new RecordingHandler(libraryBody);
        var proxy = new CatalogoProxyClient(new HttpClient(handler));
        var item = new MovieWithSources
        {
            Id = Guid.NewGuid(),
            Path = mainStrmPath,
            RunTimeTicks = 5160L * TimeSpan.TicksPerSecond,
            Sources = new[] { coldRemux, mainStrm }
        };
        var library = DispatchProxy.Create<ILibraryManager, MedusaContractTests.LibraryManagerProxy>();
        ((MedusaContractTests.LibraryManagerProxy)(object)library).Handler =
            (method, _) => method.Name == nameof(ILibraryManager.GetItemById)
                ? item
                : throw new NotSupportedException(method.Name);
        var controller = new CatalogoController(
            library, proxy, NullLogger<CatalogoController>.Instance);

        try
        {
            var result = await controller.Status(
                Guid.NewGuid(), null, CancellationToken.None, supports4k: false);

            var json = ToJson(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal("ms-main", json.GetProperty("recommended_media_source_id").GetString());
            Assert.Equal(
                JsonValueKind.Null,
                json.GetProperty("recommended_release_id").ValueKind);
            Assert.False(json.GetProperty("recommendation_pending").GetBoolean());
        }
        finally
        {
            File.Delete(mainStrmPath);
        }
    }

    private sealed class RecordingHandler(string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
        }
    }
}
