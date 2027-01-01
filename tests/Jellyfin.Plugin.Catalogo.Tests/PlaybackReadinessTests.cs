using System.Text.Json;
using Jellyfin.Plugin.Catalogo.Playback;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Xunit;

namespace Jellyfin.Plugin.Catalogo.Tests;

public class PlaybackReadinessTests
{
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement;

    [Theory]
    [InlineData("""{"progress": 1.0, "state": "DOWNLOADING"}""", true)]
    [InlineData("""{"progress": 0.42, "state": "DOWNLOADING"}""", false)]
    [InlineData("""{"progress": 0.0, "state": "COLD"}""", false)]
    [InlineData("""{"state": "SEEDING"}""", true)]
    [InlineData("""{"state": "AVAILABLE"}""", true)]
    [InlineData("""{"state": "SEEDING_LOCAL"}""", true)]
    [InlineData("""{"state": "COLD"}""", false)]
    [InlineData("""{"state": "UNAVAILABLE"}""", false)]
    [InlineData("""{}""", true)]
    public void IsComplete_ReflectsStatus(string raw, bool expected)
        => Assert.Equal(expected, CatalogoMediaSourceManager.IsComplete(Json(raw)));

    [Fact]
    public void HideTextSubtitles_StripsEmbeddedSubtitlesAndDisablesExtraction()
    {
        var source = new MediaSourceInfo
        {
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Codec = "eac3" },
                new()
                {
                    Index = 2,
                    Type = MediaStreamType.Subtitle,
                    Codec = "subrip",
                    IsExternal = false
                },
                new()
                {
                    Index = 3,
                    Type = MediaStreamType.Subtitle,
                    Codec = "pgssub",
                    IsExternal = false
                },
                new()
                {
                    Index = 4,
                    Type = MediaStreamType.Subtitle,
                    Codec = "subrip",
                    IsExternal = true
                }
            }
        };

        var result = CatalogoMediaSourceManager.HideTextSubtitles(new[] { source });

        var s = Assert.Single(result);
        var streams = s.MediaStreams;
        Assert.Equal(3, streams.Count);
        Assert.Contains(streams, stream => stream.Type == MediaStreamType.Video);
        Assert.Contains(streams, stream => stream.Type == MediaStreamType.Audio);
        Assert.Contains(streams, stream => stream.IsExternal);
        Assert.DoesNotContain(streams, stream => stream.Type == MediaStreamType.Subtitle && !stream.IsExternal);
    }

    [Fact]
    public void HideTextSubtitles_LeavesSourcesWithoutSubtitlesUntouched()
    {
        var source = new MediaSourceInfo
        {
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" }
            }
        };

        var result = CatalogoMediaSourceManager.HideTextSubtitles(new[] { source });

        Assert.Single(Assert.Single(result).MediaStreams);
    }

    [Fact]
    public void ApplyLocalPath_SwitchesHttpStrmToLocalFileProtocolWhenFileExists()
    {
        var source = new MediaSourceInfo
        {
            Path = "http://127.0.0.1:8773/play?key=movie%3Atmdb%3A587&download=0&release=17737",
            Protocol = MediaProtocol.Http,
            IsRemote = true,
            Container = "strm",
            SupportsDirectPlay = false,
            SupportsDirectStream = true
        };

        var applied = CatalogoMediaSourceManager.ApplyLocalPath(
            source,
            "/mnt/fichier/Peliculas/Big Fish (2003)/Big Fish (2003).mkv",
            container: null,
            fileExists: p => p == "/mnt/fichier/Peliculas/Big Fish (2003)/Big Fish (2003).mkv");

        Assert.True(applied);
        Assert.Equal("/mnt/fichier/Peliculas/Big Fish (2003)/Big Fish (2003).mkv", source.Path);
        Assert.Equal(MediaProtocol.File, source.Protocol);
        Assert.False(source.IsRemote);
        Assert.True(source.SupportsDirectPlay);
        Assert.True(source.SupportsDirectStream);
        Assert.Equal("mkv", source.Container);
    }

    [Fact]
    public void ApplyLocalPath_KeepsHttpProxyWhenFileIsMissingOrRelative()
    {
        var source = new MediaSourceInfo
        {
            Path = "http://127.0.0.1:8773/play?key=movie%3Atmdb%3A587&download=0",
            Protocol = MediaProtocol.Http,
            IsRemote = true,
            Container = "mkv"
        };

        Assert.False(CatalogoMediaSourceManager.ApplyLocalPath(
            source, "/mnt/fichier/missing.mkv", fileExists: _ => false));
        Assert.False(CatalogoMediaSourceManager.ApplyLocalPath(
            source, "relative/path.mkv", fileExists: _ => true));
        Assert.Equal(MediaProtocol.Http, source.Protocol);
        Assert.True(source.IsRemote);
        Assert.StartsWith("http://127.0.0.1:8773/play", source.Path);
    }

    [Fact]
    public void ExtractLocalFromMediaInfo_ReadsLocalPathAndNormalizesContainer()
    {
        var info = Json("{\"container\":\"matroska,webm\",\"local_path\":\"/mnt/fichier/Peliculas/Virus (2013)/Virus (2013).mkv\"}");
        var (localPath, container) = CatalogoMediaSourceManager.ExtractLocalFromMediaInfo(info);
        Assert.Equal("/mnt/fichier/Peliculas/Virus (2013)/Virus (2013).mkv", localPath);
        Assert.Equal("mkv", container);

        var torrentInfo = Json("{\"container\":\"matroska,webm\",\"source\":\"release\"}");
        var (noPath, _) = CatalogoMediaSourceManager.ExtractLocalFromMediaInfo(torrentInfo);
        Assert.Null(noPath);
    }

    [Fact]
    public void NormalizeStrmSources_FixesContainerAndStripsEmbeddedSubtitlesPreservingExternal()
    {
        var source = new MediaSourceInfo
        {
            Path = "http://127.0.0.1:8774/play?asset=123",
            Protocol = MediaProtocol.Http,
            Container = "strm",
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Codec = "eac3" },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Codec = "subrip", IsExternal = false },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Codec = "subrip", IsExternal = true }
            }
        };

        CatalogoMediaSourceManager.NormalizeStrmSources(new[] { source });

        Assert.Equal("mkv", source.Container);
        Assert.Equal(3, source.MediaStreams.Count);
        Assert.DoesNotContain(source.MediaStreams, s => s.Type == MediaStreamType.Subtitle && !s.IsExternal);
        Assert.Contains(source.MediaStreams, s => s.Type == MediaStreamType.Subtitle && s.IsExternal);
    }

    [Theory]
    [InlineData("/mnt/stream/movies/Titanic (1997).strm", null, false, true)]
    [InlineData("/mnt/catalogo/movies/Virus.mkv", "strm", false, true)]
    [InlineData("/mnt/catalogo/movies/Virus.mkv", "mkv", true, true)]
    [InlineData("/mnt/fichier/Peliculas/Virus.mkv", "mkv", false, false)]
    public void IsStrmPathOrContainer_IdentifiesStrmItems(string? path, string? container, bool isShortcut, bool expected)
        => Assert.Equal(expected, CatalogoMediaSourceManager.IsStrmPathOrContainer(path, container, isShortcut));

    [Fact]
    public void ReleaseForPrepare_OnlyPassesExplicitlyPinnedRelease()
    {
        Assert.Null(CatalogoMediaSourceManager.ReleaseForPrepare(null));
        Assert.Equal(999, CatalogoMediaSourceManager.ReleaseForPrepare(999));
    }

    [Fact]
    public void ShouldPinReleaseForMediaInfo_SkipsReleaseIdForUnpinnedLibraryStatus()
    {
        var libraryStatus = Json("{\"source\":\"library\",\"release_id\":23772}");
        var torrentStatus = Json("{\"source\":\"torrent\",\"release_id\":23772}");

        Assert.False(CatalogoMediaSourceManager.ShouldPinReleaseForMediaInfo(null, libraryStatus));
        Assert.True(CatalogoMediaSourceManager.ShouldPinReleaseForMediaInfo(999, libraryStatus));
        Assert.True(CatalogoMediaSourceManager.ShouldPinReleaseForMediaInfo(null, torrentStatus));
    }
}
