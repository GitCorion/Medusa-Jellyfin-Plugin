using System.Net;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Catalogo.Api;
using Jellyfin.Plugin.Catalogo.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.MediaSegments;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Catalogo.Tests;

public class MediaSegmentScanTests
{
    [Fact]
    public void Capabilities_IncludesSegmentScanFeature()
    {
        var library = CreateLibraryManager(item: null);
        var proxy = new CatalogoProxyClient(new HttpClient(new NoopHandler()));
        var controller = new CatalogoController(
            library,
            proxy,
            NullLogger<CatalogoController>.Instance);

        var ok = Assert.IsType<OkObjectResult>(controller.Capabilities());
        var json = ToJson(ok.Value);
        var features = json.GetProperty("features")
            .EnumerateArray()
            .Select(v => v.GetString())
            .ToList();

        Assert.Contains("segment-scan", features);
    }

    [Fact]
    public async Task ScanSegments_ReturnsBadRequestForEmptyGuid()
    {
        var library = CreateLibraryManager(item: null);
        var segments = CreateSegmentManager(
            isSupported: _ => true,
            getSegments: _ => Task.FromResult<IEnumerable<MediaSegmentDto>>([]),
            runProviders: (_, _, _) => Task.CompletedTask);
        using var service = new MediaSegmentScanService(
            library, segments, NullLogger<MediaSegmentScanService>.Instance);
        var controller = new CatalogoController(
            library,
            new CatalogoProxyClient(new HttpClient(new NoopHandler())),
            NullLogger<CatalogoController>.Instance,
            segmentScan: service);

        var result = await controller.ScanSegments(Guid.Empty, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task ScanSegments_ReturnsNotFoundWhenItemMissing()
    {
        var library = CreateLibraryManager(item: null);
        var segments = CreateSegmentManager(
            isSupported: _ => true,
            getSegments: _ => Task.FromResult<IEnumerable<MediaSegmentDto>>([]),
            runProviders: (_, _, _) => Task.CompletedTask);
        using var service = new MediaSegmentScanService(
            library, segments, NullLogger<MediaSegmentScanService>.Instance);
        var controller = new CatalogoController(
            library,
            new CatalogoProxyClient(new HttpClient(new NoopHandler())),
            NullLogger<CatalogoController>.Instance,
            segmentScan: service);

        var result = await controller.ScanSegments(Guid.NewGuid(), CancellationToken.None);
        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task ScanSegments_WhenIntroAndOutroExist_ReturnsReadyWithoutScanning()
    {
        var item = new Episode { Id = Guid.NewGuid(), Name = "Pilot" };
        var library = CreateLibraryManager(item);
        var runCalls = 0;
        var existing = new List<MediaSegmentDto>
        {
            new() { Id = Guid.NewGuid(), ItemId = item.Id, Type = MediaSegmentType.Intro, StartTicks = 10_000_000, EndTicks = 90_000_000 },
            new() { Id = Guid.NewGuid(), ItemId = item.Id, Type = MediaSegmentType.Outro, StartTicks = 2_000_000_000, EndTicks = 2_100_000_000 }
        };
        var segments = CreateSegmentManager(
            isSupported: _ => true,
            getSegments: _ => Task.FromResult<IEnumerable<MediaSegmentDto>>(existing),
            runProviders: (_, _, _) =>
            {
                Interlocked.Increment(ref runCalls);
                return Task.CompletedTask;
            });

        using var service = new MediaSegmentScanService(
            library, segments, NullLogger<MediaSegmentScanService>.Instance);
        var controller = new CatalogoController(
            library,
            new CatalogoProxyClient(new HttpClient(new NoopHandler())),
            NullLogger<CatalogoController>.Instance,
            segmentScan: service);

        var result = await controller.ScanSegments(item.Id, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        var json = ToJson(ok.Value);

        Assert.Equal("ready", json.GetProperty("status").GetString());
        Assert.False(json.GetProperty("triggered").GetBoolean());
        Assert.Equal(2, json.GetProperty("count").GetInt32());
        Assert.True(json.GetProperty("has_intro").GetBoolean());
        Assert.True(json.GetProperty("has_outro").GetBoolean());
        Assert.Equal(0, runCalls);
    }

    [Fact]
    public async Task ScanSegments_WhenUnsupported_ReturnsUnsupportedWithoutScanning()
    {
        var item = new Episode { Id = Guid.NewGuid(), Name = "Unsupported" };
        var library = CreateLibraryManager(item);
        var runCalls = 0;
        var segments = CreateSegmentManager(
            isSupported: _ => false,
            getSegments: _ => Task.FromResult<IEnumerable<MediaSegmentDto>>([]),
            runProviders: (_, _, _) =>
            {
                Interlocked.Increment(ref runCalls);
                return Task.CompletedTask;
            });

        using var service = new MediaSegmentScanService(
            library, segments, NullLogger<MediaSegmentScanService>.Instance);
        var controller = new CatalogoController(
            library,
            new CatalogoProxyClient(new HttpClient(new NoopHandler())),
            NullLogger<CatalogoController>.Instance,
            segmentScan: service);

        var result = await controller.ScanSegments(item.Id, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        var json = ToJson(ok.Value);

        Assert.Equal("unsupported", json.GetProperty("status").GetString());
        Assert.False(json.GetProperty("triggered").GetBoolean());
        Assert.Equal(0, runCalls);
    }

    [Fact]
    public async Task ScanSegments_TriggersOnceWithForceFalse_ThenRespectsCooldown()
    {
        var item = new Episode { Id = Guid.NewGuid(), Name = "Ep 1" };
        var library = CreateLibraryManager(item);
        var now = DateTimeOffset.UtcNow;
        var runCalls = 0;
        var observedForceFlags = new List<bool>();
        var firstRunDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRunDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var segments = CreateSegmentManager(
            isSupported: _ => true,
            getSegments: _ => Task.FromResult<IEnumerable<MediaSegmentDto>>([]),
            runProviders: (_, forceOverwrite, _) =>
            {
                var n = Interlocked.Increment(ref runCalls);
                lock (observedForceFlags)
                {
                    observedForceFlags.Add(forceOverwrite);
                }

                if (n == 1) firstRunDone.TrySetResult();
                if (n == 2) secondRunDone.TrySetResult();
                return Task.CompletedTask;
            });

        using var service = new MediaSegmentScanService(
            library,
            segments,
            NullLogger<MediaSegmentScanService>.Instance,
            cooldown: TimeSpan.FromMinutes(10),
            utcNow: () => now);
        var controller = new CatalogoController(
            library,
            new CatalogoProxyClient(new HttpClient(new NoopHandler())),
            NullLogger<CatalogoController>.Instance,
            segmentScan: service);

        var first = await controller.ScanSegments(item.Id, CancellationToken.None);
        var accepted = Assert.IsType<AcceptedResult>(first);
        Assert.Equal("triggered", ToJson(accepted.Value).GetProperty("status").GetString());

        await firstRunDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, runCalls);

        // Second immediate call must not re-trigger during cooldown.
        var second = await controller.ScanSegments(item.Id, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(second);
        var secondStatus = ToJson(ok.Value).GetProperty("status").GetString();
        Assert.True(secondStatus is "cooldown" or "scanning");
        Assert.False(ToJson(ok.Value).GetProperty("triggered").GetBoolean());
        Assert.Equal(1, runCalls);

        // Advance past cooldown -> triggers again with forceOverwrite=false.
        now = now.AddMinutes(11);
        var third = await controller.ScanSegments(item.Id, CancellationToken.None);
        Assert.IsType<AcceptedResult>(third);
        await secondRunDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, runCalls);
        Assert.All(observedForceFlags, flag => Assert.False(flag));
    }

    [Fact]
    public async Task ScanSegments_WhenOnlyIntroExists_TriggersNonDestructively()
    {
        var item = new Episode { Id = Guid.NewGuid(), Name = "Ep 2" };
        var library = CreateLibraryManager(item);
        bool? observedForceOverwrite = null;
        var runDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var existing = new List<MediaSegmentDto>
        {
            new() { Id = Guid.NewGuid(), ItemId = item.Id, Type = MediaSegmentType.Intro, StartTicks = 10_000_000, EndTicks = 90_000_000 }
        };

        var segments = CreateSegmentManager(
            isSupported: _ => true,
            getSegments: _ => Task.FromResult<IEnumerable<MediaSegmentDto>>(existing),
            runProviders: (_, forceOverwrite, _) =>
            {
                observedForceOverwrite = forceOverwrite;
                runDone.TrySetResult();
                return Task.CompletedTask;
            });

        using var service = new MediaSegmentScanService(
            library, segments, NullLogger<MediaSegmentScanService>.Instance);

        var result = await service.RequestScanAsync(item.Id, CancellationToken.None);
        Assert.Equal(MediaSegmentScanStatus.Triggered, result.Status);
        Assert.True(result.HasIntro);
        Assert.False(result.HasOutro);

        await runDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(observedForceOverwrite);
    }

    private static ILibraryManager CreateLibraryManager(BaseItem? item)
    {
        var library = DispatchProxy.Create<ILibraryManager, ProxyImpl>();
        ((ProxyImpl)(object)library).Handler = (method, _) => method.Name switch
        {
            nameof(ILibraryManager.GetItemById) => item,
            nameof(ILibraryManager.GetLibraryOptions) => new LibraryOptions(),
            _ => throw new NotSupportedException(method.Name)
        };
        return library;
    }

    private static IMediaSegmentManager CreateSegmentManager(
        Func<BaseItem, bool> isSupported,
        Func<BaseItem, Task<IEnumerable<MediaSegmentDto>>> getSegments,
        Func<BaseItem, bool, CancellationToken, Task> runProviders)
    {
        var manager = DispatchProxy.Create<IMediaSegmentManager, ProxyImpl>();
        ((ProxyImpl)(object)manager).Handler = (method, args) => method.Name switch
        {
            nameof(IMediaSegmentManager.IsTypeSupported) => isSupported((BaseItem)args![0]!),
            nameof(IMediaSegmentManager.GetSegmentsAsync) => getSegments((BaseItem)args![0]!),
            nameof(IMediaSegmentManager.RunSegmentPluginProviders) => runProviders(
                (BaseItem)args![0]!,
                (bool)args[2]!,
                (CancellationToken)args[3]!),
            _ => throw new NotSupportedException(method.Name)
        };
        return manager;
    }

    private static JsonElement ToJson(object? value)
        => JsonSerializer.SerializeToElement(value);

    private sealed class NoopHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private class ProxyImpl : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler!(targetMethod!, args);
    }
}
