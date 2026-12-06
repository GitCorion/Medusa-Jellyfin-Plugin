using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.Catalogo.Api;
using Jellyfin.Plugin.Catalogo.Playback;
using MediaBrowser.Model.Dto;
using Jellyfin.Plugin.Catalogo.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Catalogo.Tests;

public class LibraryChangeTrackerTests
{
    [Fact]
    public void Tracker_RecordsMediaChangesAndDeduplicatesPerItem()
    {
        var libraryManager = CreateLibraryManager();
        var tracker = new LibraryChangeTracker(libraryManager);

        var movieId = Guid.NewGuid();
        var deletedId = Guid.NewGuid();
        var folderId = Guid.NewGuid();

        tracker.Record(new Movie { Id = movieId, Name = "Ong Bak" }, isDelete: false);
        tracker.Record(new Folder { Id = folderId, Name = "movies" }, isDelete: false);
        tracker.Record(new Episode { Id = deletedId, Name = "E01" }, isDelete: false);
        tracker.Record(new Episode { Id = deletedId, Name = "E01" }, isDelete: true);

        Assert.Equal(3, tracker.CurrentRevision);

        var delta = tracker.GetChangesSince(0, tracker.InstanceId);
        Assert.False(delta.Reset);
        Assert.False(delta.Truncated);
        Assert.Equal(3, delta.Revision);
        Assert.Equal(new[] { movieId.ToString("N") }, delta.UpsertedIds);
        Assert.Equal(new[] { deletedId.ToString("N") }, delta.RemovedIds);

        var same = tracker.GetChangesSince(3, tracker.InstanceId);
        Assert.Empty(same.UpsertedIds);
        Assert.Empty(same.RemovedIds);

        var restarted = tracker.GetChangesSince(3, "other-instance");
        Assert.True(restarted.Reset);
    }

    [Fact]
    public async Task Capabilities_And_LibraryEndpoints_Work()
    {
        var libraryManager = CreateLibraryManager();
        var tracker = new LibraryChangeTracker(libraryManager);
        var monitor = new CapturingLibraryMonitor();
        var proxy = new CatalogoProxyClient(new HttpClient());
        var controller = new CatalogoController(
            libraryManager,
            proxy,
            NullLogger<CatalogoController>.Instance,
            changeTracker: tracker,
            libraryMonitor: monitor);

        var capsResult = Assert.IsType<OkObjectResult>(controller.Capabilities());
        var capsJson = JsonSerializer.SerializeToElement(capsResult.Value!);
        var features = capsJson.GetProperty("features")
            .EnumerateArray()
            .Select(v => v.GetString())
            .ToList();
        Assert.Contains("library-refresh", features);
        Assert.Contains("library-changes", features);

        var tempDir = Path.Combine(Path.GetTempPath(), $"medusa-refresh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var strmFile = Path.Combine(tempDir, "Ong Bak (2003).strm");
        File.WriteAllText(strmFile, "http://127.0.0.1:8773/play?key=movie%3Atmdb%3A9316\n");
        try
        {
            var refreshResult = Assert.IsType<OkObjectResult>(
                await controller.RefreshLibraryPaths(
                    new LibraryRefreshInput
                    {
                        Paths = new[] { strmFile }
                    }));
            var refreshJson = JsonSerializer.SerializeToElement(refreshResult.Value!);
            Assert.True(refreshJson.GetProperty("ok").GetBoolean());
            Assert.Equal(1, refreshJson.GetProperty("refreshed").GetInt32());
            Assert.Contains(tempDir, monitor.Paths);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        var movieId = Guid.NewGuid();
        tracker.Record(new Movie { Id = movieId, Name = "Ong Bak" }, isDelete: false);
        var changesResult = Assert.IsType<OkObjectResult>(
            controller.GetLibraryChanges(since: 0, instanceId: tracker.InstanceId));
        var changesJson = JsonSerializer.SerializeToElement(changesResult.Value!);
        Assert.Equal(1, changesJson.GetProperty("revision").GetInt64());
        Assert.Equal(
            movieId.ToString("N"),
            changesJson.GetProperty("upserted_ids")[0].GetString());
    }

    [Fact]
    public async Task RefreshLibraryPaths_DeletesMissingStrmByFilePath()
    {
        var missingDir = Path.Combine(Path.GetTempPath(), $"medusa-missing-{Guid.NewGuid():N}");
        var missingStrm = Path.Combine(missingDir, "Common Wealth (2000).strm");
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Common Wealth", Path = missingStrm };

        var stub = DispatchProxy.Create<ILibraryManager, LibraryManagerStub>();
        var proxy = (LibraryManagerStub)(object)stub;
        proxy.ItemsByPath[missingStrm] = movie;

        var tracker = new LibraryChangeTracker(stub);
        var monitor = new CapturingLibraryMonitor();
        var controller = new CatalogoController(
            stub,
            new CatalogoProxyClient(new HttpClient()),
            NullLogger<CatalogoController>.Instance,
            changeTracker: tracker,
            libraryMonitor: monitor);

        var result = Assert.IsType<OkObjectResult>(
            await controller.RefreshLibraryPaths(
                new LibraryRefreshInput
                {
                    Paths = new[] { missingStrm }
                }));
        var json = JsonSerializer.SerializeToElement(result.Value!);
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal(1, json.GetProperty("deleted").GetInt32());
        Assert.Contains(movie, proxy.DeletedItems);
        Assert.Empty(monitor.Paths);

        var changes = Assert.IsType<OkObjectResult>(
            controller.GetLibraryChanges(since: 0, instanceId: tracker.InstanceId));
        var changesJson = JsonSerializer.SerializeToElement(changes.Value!);
        Assert.Equal(
            movie.Id.ToString("N"),
            changesJson.GetProperty("removed_ids")[0].GetString());
    }

    private static ILibraryManager CreateLibraryManager()
        => DispatchProxy.Create<ILibraryManager, LibraryManagerStub>();

    [Fact]
    public async Task PersistEffectiveRunTimeTicks_UpdatesMissingAndFallbackSiblingVersions()
    {
        var primary = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Alojamiento",
            Path = "/mnt/catalogo/series/Widow/Season 01/Widow S01E02 - 1080p.strm",
            RunTimeTicks = TimeSpan.FromMinutes(45).Ticks
        };
        var sibling = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Alojamiento",
            Path = "/mnt/catalogo/series/Widow/Season 01/Widow S01E02.strm",
            RunTimeTicks = null
        };

        var stub = DispatchProxy.Create<ILibraryManager, LibraryManagerStub>();
        var proxy = (LibraryManagerStub)(object)stub;
        proxy.ItemsById[primary.Id] = primary;
        proxy.ItemsById[sibling.Id] = sibling;

        var sources = new[]
        {
            new MediaSourceInfo { Id = primary.Id.ToString("N") },
            new MediaSourceInfo { Id = sibling.Id.ToString("N") }
        };
        var infoDoc = JsonDocument.Parse("{\"duration_seconds\": 2220}");
        var persisted = new List<Guid>();

        await CatalogoMediaSourceManager.PersistEffectiveRunTimeTicksAsync(
            primary,
            sources,
            infoDoc.RootElement,
            stub,
            (target, _, _) =>
            {
                persisted.Add(target.Id);
                return Task.CompletedTask;
            },
            NullLogger.Instance,
            CancellationToken.None);

        var expectedTicks = TimeSpan.FromSeconds(2220).Ticks;
        Assert.Equal(expectedTicks, primary.RunTimeTicks);
        Assert.Equal(expectedTicks, sibling.RunTimeTicks);
        Assert.Contains(primary.Id, persisted);
        Assert.Contains(sibling.Id, persisted);
    }

    [Fact]
    public async Task BumpAddedDateCreatedIfNeeded_UpdatesOlderItemAndRecordsChangeButSkipsNewer()
    {
        var oldPath = "/mnt/catalogo/movies/Regreso al futuro (1985)/Regreso al futuro (1985).strm";
        var newPath = "/mnt/catalogo/movies/Bob Esponja (2020)/Bob Esponja (2020).strm";
        var oldMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Regreso al futuro",
            Path = oldPath,
            DateCreated = new DateTime(2026, 11, 28, 9, 1, 31, DateTimeKind.Utc)
        };
        var freshMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Bob Esponja",
            Path = newPath,
            DateCreated = new DateTime(2026, 12, 6, 10, 5, 0, DateTimeKind.Utc)
        };

        var stub = DispatchProxy.Create<ILibraryManager, LibraryManagerStub>();
        var proxy = (LibraryManagerStub)(object)stub;
        proxy.ItemsByPath[oldPath] = oldMovie;
        proxy.ItemsByPath[newPath] = freshMovie;
        proxy.ItemsById[oldMovie.Id] = oldMovie;
        proxy.ItemsById[freshMovie.Id] = freshMovie;

        var tracker = new LibraryChangeTracker(stub);
        var addedAt = new DateTimeOffset(2026, 12, 6, 9, 48, 10, TimeSpan.Zero);
        var persisted = new List<Guid>();

        var bumped = await CatalogoController.BumpAddedDateCreatedIfNeededAsync(
            new[] { oldPath, newPath },
            Array.Empty<BaseItem>(),
            stub,
            tracker,
            addedAt,
            (target, _, _) =>
            {
                persisted.Add(target.Id);
                return Task.CompletedTask;
            },
            NullLogger.Instance);

        Assert.Equal(1, bumped);
        Assert.Equal(addedAt.UtcDateTime, oldMovie.DateCreated);
        Assert.Equal(new DateTime(2026, 12, 6, 10, 5, 0, DateTimeKind.Utc), freshMovie.DateCreated);
        Assert.Equal(new[] { oldMovie.Id }, persisted);

        var delta = tracker.GetChangesSince(0, tracker.InstanceId);
        Assert.Equal(new[] { oldMovie.Id.ToString("N") }, delta.UpsertedIds);
        Assert.Empty(delta.RemovedIds);
    }

    [Fact]
    public async Task RefreshLibraryPaths_ExistingSeasonResolvesEpisodeDirectlyWithoutBlockingOnSeasonValidateChildren()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"medusa-season-{Guid.NewGuid():N}");
        var seasonDir = Path.Combine(tempRoot, "Jurassic World (2024)", "Season 03");
        Directory.CreateDirectory(seasonDir);
        var epPath = Path.Combine(seasonDir, "Jurassic World S03E05.strm");
        File.WriteAllText(epPath, "http://127.0.0.1:8773/play?key=series%3Atmdb%3A237512%3A3%3A5\n");

        try
        {
            var seriesId = Guid.NewGuid();
            var season = new Season { Id = Guid.NewGuid(), Name = "Temporada 3", Path = seasonDir, SeriesId = seriesId };
            var episode = new Episode
            {
                Id = Guid.NewGuid(),
                Name = "La gota que colma el vaso",
                Path = epPath
            };

            var libStub = DispatchProxy.Create<ILibraryManager, LibraryManagerStub>();
            var libProxy = (LibraryManagerStub)(object)libStub;
            libProxy.ItemsByPath[seasonDir] = season;
            libProxy.ResolvedByPath[epPath] = episode;

            var fsStub = DispatchProxy.Create<IFileSystem, FileSystemStub>();
            var dirStub = DispatchProxy.Create<IDirectoryService, NoopProxy>();
            var tracker = new LibraryChangeTracker(libStub);
            var controller = new CatalogoController(
                libStub,
                new CatalogoProxyClient(new HttpClient()),
                NullLogger<CatalogoController>.Instance,
                changeTracker: tracker,
                libraryMonitor: new CapturingLibraryMonitor(),
                directoryService: dirStub,
                fileSystem: fsStub);

            var result = Assert.IsType<OkObjectResult>(
                await controller.RefreshLibraryPaths(new LibraryRefreshInput { Paths = new[] { epPath } }));
            var json = JsonSerializer.SerializeToElement(result.Value!);

            Assert.True(json.GetProperty("ok").GetBoolean());
            Assert.Equal(1, json.GetProperty("created").GetInt32());
            Assert.Equal(1, json.GetProperty("targeted").GetInt32());
            Assert.Contains(episode, libProxy.CreatedItems);
            Assert.Equal(season.Id, episode.SeasonId);
            Assert.Equal(seriesId, episode.SeriesId);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private class LibraryManagerStub : DispatchProxy
    {
        public Dictionary<string, BaseItem> ItemsByPath { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, BaseItem> ResolvedByPath { get; } = new(StringComparer.Ordinal);
        public Dictionary<Guid, BaseItem> ItemsById { get; } = new();
        public List<BaseItem> DeletedItems { get; } = new();
        public List<BaseItem> CreatedItems { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ILibraryManager.FindByPath)
                && args is { Length: >= 1 }
                && args[0] is string path
                && ItemsByPath.TryGetValue(path, out var item))
            {
                return item;
            }

            if (targetMethod?.Name == nameof(ILibraryManager.ResolvePath)
                && args is { Length: >= 1 }
                && args[0] is FileSystemMetadata fsMeta
                && ResolvedByPath.TryGetValue(fsMeta.FullName, out var resolved))
            {
                return resolved;
            }

            if (targetMethod?.Name == nameof(ILibraryManager.CreateItem)
                && args is { Length: >= 1 }
                && args[0] is BaseItem created)
            {
                CreatedItems.Add(created);
                ItemsById[created.Id] = created;
                if (!string.IsNullOrWhiteSpace(created.Path))
                {
                    ItemsByPath[created.Path] = created;
                }
                return null;
            }

            if (targetMethod?.Name == nameof(ILibraryManager.GetItemById)
                && args is { Length: >= 1 }
                && args[0] is Guid id
                && ItemsById.TryGetValue(id, out var byId))
            {
                return byId;
            }

            if (targetMethod?.Name == nameof(ILibraryManager.DeleteItem)
                && args is { Length: >= 1 }
                && args[0] is BaseItem deleted)
            {
                DeletedItems.Add(deleted);
            }

            return null;
        }
    }

    private class FileSystemStub : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IFileSystem.GetFileInfo)
                && args is { Length: >= 1 }
                && args[0] is string path)
            {
                var info = new FileInfo(path);
                return new FileSystemMetadata
                {
                    FullName = path,
                    Name = info.Name,
                    Exists = info.Exists,
                    IsDirectory = false
                };
            }

            return null;
        }
    }

    private class NoopProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    private sealed class CapturingLibraryMonitor : ILibraryMonitor
    {
        public List<string> Paths { get; } = new();

        public void ReportFileSystemChangeBeginning(string path) { }
        public void ReportFileSystemChangeComplete(string path, bool refreshPath) { }
        public void ReportFileSystemChanged(string path) => Paths.Add(path);
        public void Start() { }
        public void Stop() { }
    }
}
