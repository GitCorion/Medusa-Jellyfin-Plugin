using System.Collections.Concurrent;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Catalogo.Configuration;
using Jellyfin.Plugin.Catalogo.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Catalogo.Playback;

/// <summary>
/// Wraps Jellyfin's media source manager so Catalogo .strm items skip the
/// remote ffprobe that otherwise waits for the whole torrent.
/// </summary>
public sealed class CatalogoMediaSourceManager : IMediaSourceManager, IDisposable
{
    private readonly IMediaSourceManager _inner;
    private readonly bool _ownsInner;
    private readonly IServiceProvider _services;
    private readonly ILogger<CatalogoMediaSourceManager> _logger;
    private readonly Func<PluginConfiguration?> _configuration;
    private readonly IHttpContextAccessor? _httpContext;
    private static readonly TimeSpan LocalCacheTtl = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, CachedLocalMedia> _localCache = new(StringComparer.Ordinal);
    // ApplyLocalPath sustituye Path por la ruta local y borra el ?release=.
    // Guardamos el release por MediaSource.Id antes de esa reescritura para
    // que /Medusa/Status pueda seguir identificando la versión elegida.
    private static readonly ConcurrentDictionary<string, int> ReleaseByMediaSourceId = new(StringComparer.Ordinal);
    private bool _disposed;

    private readonly record struct CachedLocalMedia(
        string? LocalPath,
        string? Container,
        DateTimeOffset ExpiresAt);

    /// <summary>
    /// Initializes a new instance of the <see cref="CatalogoMediaSourceManager"/> class.
    /// </summary>
    /// <param name="inner">Wrapped media source manager.</param>
    /// <param name="ownsInner">Whether this instance must dispose the inner manager.</param>
    /// <param name="services">Service provider.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="configuration">Returns the current plugin configuration.</param>
    /// <param name="httpContext">Current Jellyfin request, when available.</param>
    public CatalogoMediaSourceManager(
        IMediaSourceManager inner,
        bool ownsInner,
        IServiceProvider services,
        ILogger<CatalogoMediaSourceManager> logger,
        Func<PluginConfiguration?> configuration,
        IHttpContextAccessor? httpContext = null)
    {
        _inner = inner;
        _ownsInner = ownsInner;
        _services = services;
        _logger = logger;
        _configuration = configuration;
        _httpContext = httpContext;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaSourceInfo>> GetPlaybackMediaSources(
        BaseItem item,
        User user,
        bool allowMediaProbe,
        bool enablePathSubstitution,
        CancellationToken cancellationToken)
    {
        if (!IsCatalogoItem(item))
        {
            var nonCatalogo = await _inner.GetPlaybackMediaSources(
                item, user, allowMediaProbe, enablePathSubstitution, cancellationToken)
                .ConfigureAwait(false);
            return IsStrmItem(item) ? NormalizeStrmSources(nonCatalogo) : nonCatalogo;
        }

        var nativeMode = IsNativeMode();
        var compatibility = IsCompatibilityClient();
        var native = nativeMode && !compatibility;

        if (!allowMediaProbe)
        {
            var fastSources = await _inner.GetPlaybackMediaSources(
                item, user, false, enablePathSubstitution, cancellationToken)
                .ConfigureAwait(false);
            await ApplyLocalMediaSourcesAsync(
                    item, fastSources, null, null, null, native, cancellationToken)
                .ConfigureAwait(false);
            return DecorateSourcesForMedusa(fastSources);
        }

        try
        {
            var streams = item.GetMediaStreams();
            var hasVideo = HasVideo(streams);
            // Medusa ya prepara antes de pedir PlaybackInfo. Los clientes
            // nativos no, así que en modo nativo también se prepara cuando el
            // ítem ya tiene streams guardados pero el fichero sigue frío.
            var prepare = ShouldPrepare(hasVideo, nativeMode, compatibility);
            var waitSeconds = native
                ? Math.Clamp(
                    _configuration()?.NativePrebufferSeconds ?? 0, 0, 30)
                : 0;
            var (info, complete, resolvedKey, resolvedReleaseId) = await ResolveMediaInfoAsync(
                    item, prepare, waitSeconds, cancellationToken)
                .ConfigureAwait(false);
            IReadOnlyList<MediaStream>? mappedStreams = null;
            if (!hasVideo && info is not null)
            {
                var mapped = CatalogoMediaStreams.FromJson(info.Value);
                if (mapped.Any(stream => stream.Type == MediaStreamType.Video))
                {
                    await SaveStreamsAsync(item, mapped, info, cancellationToken).ConfigureAwait(false);
                    streams = mapped;
                    mappedStreams = mapped;
                    _logger.LogInformation(
                        "Medusa fast start: saved {Count} streams for {Item}",
                        mapped.Count,
                        item.Name);
                }
            }
            else if (info is not null)
            {
                await EnsureDurationPersistedAsync(item, info.Value, cancellationToken).ConfigureAwait(false);
            }

            EnsureShortcut(item);

            if (HasVideo(streams))
            {
                var sources = await _inner.GetPlaybackMediaSources(
                    item, user, false, enablePathSubstitution, cancellationToken)
                    .ConfigureAwait(false);
                Decorate(item, sources, info, mappedStreams ?? streams, native);
                await EnsureSiblingDurationsPersistedAsync(
                        item, sources, info, cancellationToken)
                    .ConfigureAwait(false);
                await ApplyLocalMediaSourcesAsync(
                        item, sources, resolvedKey, resolvedReleaseId, info, native, cancellationToken)
                    .ConfigureAwait(false);
                // Con .strm / TOD sobre HTTP, Jellyfin intenta extraer los subtítulos
                // de texto con ffmpeg leyendo el fichero entero por HTTP: satura el
                // servidor y bloquea el inicio del vídeo. Se ocultan siempre.
                return DecorateSourcesForMedusa(sources);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Medusa fast start failed for {Item}; using Jellyfin probe",
                item.Name);
        }

        var fallbackSources = await _inner.GetPlaybackMediaSources(
            item, user, allowMediaProbe, enablePathSubstitution, cancellationToken)
            .ConfigureAwait(false);
        Decorate(item, fallbackSources, null, null, native);
        await EnsureSiblingDurationsPersistedAsync(
                item, fallbackSources, null, cancellationToken)
            .ConfigureAwait(false);
        await ApplyLocalMediaSourcesAsync(
                item, fallbackSources, null, null, null, native, cancellationToken)
            .ConfigureAwait(false);
        return DecorateSourcesForMedusa(fallbackSources);
    }

    /// <inheritdoc />
    public void AddParts(IEnumerable<IMediaSourceProvider> providers)
        => _inner.AddParts(providers);

    /// <inheritdoc />
    public IReadOnlyList<MediaStream> GetMediaStreams(Guid itemId)
        => _inner.GetMediaStreams(itemId);

    /// <inheritdoc />
    public IReadOnlyList<MediaStream> GetMediaStreams(MediaStreamQuery query)
        => _inner.GetMediaStreams(query);

    /// <inheritdoc />
    public IReadOnlyList<MediaAttachment> GetMediaAttachments(Guid itemId)
        => _inner.GetMediaAttachments(itemId);

    /// <inheritdoc />
    public IReadOnlyList<MediaAttachment> GetMediaAttachments(
        MediaAttachmentQuery query)
        => _inner.GetMediaAttachments(query);

    /// <inheritdoc />
    public IReadOnlyList<MediaSourceInfo> GetStaticMediaSources(
        BaseItem item,
        bool enablePathSubstitution,
        User user)
    {
        var sources = _inner.GetStaticMediaSources(item, enablePathSubstitution, user);
        if (sources != null)
        {
            if (IsCatalogoItem(item))
            {
                var native = IsNativeMode() && !IsCompatibilityClient();
                foreach (var source in sources)
                {
                    FixSourceForCatalogo(source, item, native);
                }
                DecorateSourcesForMedusa(sources);
            }
            else if (IsStrmItem(item))
            {
                NormalizeStrmSources(sources);
            }
        }
        return sources;
    }

    /// <inheritdoc />
    public async Task<MediaSourceInfo> GetMediaSource(
        BaseItem item,
        string mediaSourceId,
        string liveStreamId,
        bool enablePathSubstitution,
        CancellationToken cancellationToken)
    {
        var source = await _inner.GetMediaSource(
            item, mediaSourceId, liveStreamId, enablePathSubstitution, cancellationToken)
            .ConfigureAwait(false);
        if (source != null)
        {
            if (IsCatalogoItem(item))
            {
                var native = IsNativeMode() && !IsCompatibilityClient();
                await ApplyLocalMediaSourcesAsync(
                        item, new[] { source }, null, null, null, native, cancellationToken)
                    .ConfigureAwait(false);
                FixSourceForCatalogo(source, item, native);
                DecorateSourcesForMedusa(new[] { source });
            }
            else if (IsStrmItem(item))
            {
                NormalizeMediaSource(source);
            }
        }
        return source;
    }

    /// <inheritdoc />
    public async Task<LiveStreamResponse> OpenLiveStream(
        LiveStreamRequest request,
        CancellationToken cancellationToken)
    {
        var response = await _inner.OpenLiveStream(request, cancellationToken).ConfigureAwait(false);
        NormalizeMediaSource(response?.MediaSource);
        return response;
    }

    /// <inheritdoc />
    public async Task<Tuple<LiveStreamResponse, IDirectStreamProvider>> OpenLiveStreamInternal(
        LiveStreamRequest request,
        CancellationToken cancellationToken)
    {
        var tuple = await _inner.OpenLiveStreamInternal(request, cancellationToken).ConfigureAwait(false);
        NormalizeMediaSource(tuple?.Item1?.MediaSource);
        return tuple;
    }

    /// <inheritdoc />
    public async Task<MediaSourceInfo> GetLiveStream(
        string id,
        CancellationToken cancellationToken)
    {
        var source = await _inner.GetLiveStream(id, cancellationToken).ConfigureAwait(false);
        NormalizeMediaSource(source);
        return source;
    }

    /// <inheritdoc />
    public async Task<Tuple<MediaSourceInfo, IDirectStreamProvider>> GetLiveStreamWithDirectStreamProvider(
        string id,
        CancellationToken cancellationToken)
    {
        var tuple = await _inner.GetLiveStreamWithDirectStreamProvider(id, cancellationToken).ConfigureAwait(false);
        NormalizeMediaSource(tuple?.Item1);
        return tuple;
    }

    /// <inheritdoc />
    public async Task<MediaSourceInfo> GetLiveStreamMediaInfo(
        string id,
        CancellationToken cancellationToken)
    {
        var source = await _inner.GetLiveStreamMediaInfo(id, cancellationToken).ConfigureAwait(false);
        NormalizeMediaSource(source);
        return source;
    }

    /// <inheritdoc />
    public ILiveStream? GetLiveStreamInfo(string id)
        => _inner.GetLiveStreamInfo(id);

    /// <inheritdoc />
    public ILiveStream? GetLiveStreamInfoByUniqueId(string uniqueId)
        => _inner.GetLiveStreamInfoByUniqueId(uniqueId);

    /// <inheritdoc />
    public Task<IReadOnlyList<MediaSourceInfo>> GetRecordingStreamMediaSources(
        ActiveRecordingInfo info,
        CancellationToken cancellationToken)
        => _inner.GetRecordingStreamMediaSources(info, cancellationToken);

    /// <inheritdoc />
    public Task CloseLiveStream(string id)
        => _inner.CloseLiveStream(id);

    /// <inheritdoc />
    public bool SupportsDirectStream(string path, MediaProtocol protocol)
        => _inner.SupportsDirectStream(path, protocol);

    /// <inheritdoc />
    public MediaProtocol GetPathProtocol(string path)
        => _inner.GetPathProtocol(path);

    /// <inheritdoc />
    public void SetDefaultAudioAndSubtitleStreamIndices(
        BaseItem item,
        MediaSourceInfo source,
        User user)
        => _inner.SetDefaultAudioAndSubtitleStreamIndices(item, source, user);

    /// <inheritdoc />
    public Task AddMediaInfoWithProbe(
        MediaSourceInfo mediaSource,
        bool isAudio,
        string cacheKey,
        bool addProbeDelay,
        bool isLiveStream,
        CancellationToken cancellationToken)
        => _inner.AddMediaInfoWithProbe(
            mediaSource,
            isAudio,
            cacheKey,
            addProbeDelay,
            isLiveStream,
            cancellationToken);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsInner && _inner is IDisposable disposable)
        {
            disposable.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    private static bool HasVideo(IReadOnlyList<MediaStream> streams)
        => streams.Any(stream => stream.Type == MediaStreamType.Video);

    private bool IsNativeMode()
        => _configuration()?.NativeMode == true;

    /// <summary>
    /// Decides whether a catalog PlaybackInfo may start a prepare.
    /// Medusa and the legacy path only prepare when the item has no video
    /// streams. Native mode also prepares when streams exist but the file is
    /// still cold.
    /// </summary>
    /// <param name="hasVideo">Whether the item already has video streams.</param>
    /// <param name="nativeMode">Whether native mode is enabled.</param>
    /// <param name="compatibilityClient">Whether the client needs the legacy path.</param>
    /// <returns><c>true</c> when prepare should be attempted.</returns>
    public static bool ShouldPrepare(
        bool hasVideo,
        bool nativeMode,
        bool compatibilityClient)
        => !hasVideo || (nativeMode && !compatibilityClient);

    private bool IsCompatibilityClient()
    {
        var context = _httpContext?.HttpContext;
        // Sin petición HTTP no hay forma de distinguir al cliente. Se aplica
        // el camino de compatibilidad para no cambiar el de Medusa.
        if (context is null)
        {
            return true;
        }

        return IsMedusaClient(context.Request.Headers);
    }

    /// <summary>
    /// Detects Medusa from the Jellyfin client headers. Medusa sends
    /// <c>Client="Medusa"</c> in Authorization and X-Emby-Authorization.
    /// </summary>
    /// <param name="headers">Current request headers.</param>
    /// <returns><c>true</c> when the request belongs to Medusa.</returns>
    public static bool IsMedusaClient(IHeaderDictionary headers)
    {
        var client = headers["X-Emby-Client"].FirstOrDefault();
        if (client?.Contains("Medusa", StringComparison.OrdinalIgnoreCase) == true)
        {
            return true;
        }

        var auth = headers["Authorization"].FirstOrDefault()
            ?? headers["X-Emby-Authorization"].FirstOrDefault();
        return auth?.Contains(
                "Client=\"Medusa\"",
                StringComparison.OrdinalIgnoreCase) == true
            || auth?.Contains(
                "Client=Medusa",
                StringComparison.OrdinalIgnoreCase) == true;
    }

    public static bool IsStrmItem(BaseItem? item)
        => item is not null && IsStrmPathOrContainer(item.Path, item.Container, item.IsShortcut);

    public static bool IsStrmPathOrContainer(string? path, string? container, bool isShortcut)
        => isShortcut
            || path?.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) == true
            || string.Equals(container, "strm", StringComparison.OrdinalIgnoreCase);

    private static bool IsCatalogoItem(BaseItem? item)
    {
        if (item is null || !item.IsShortcut)
        {
            return false;
        }

        var (key, _) = StrmResolver.Parse(item.Path);
        return !string.IsNullOrWhiteSpace(key);
    }

    private async Task<(JsonElement? Info, bool Complete, string? Key, int? ReleaseId)> ResolveMediaInfoAsync(
        BaseItem item,
        bool prepare,
        int waitSeconds,
        CancellationToken cancellationToken)
    {
        var proxy = _services.GetRequiredService<CatalogoProxyClient>();
        var (key, releaseId) = StrmResolver.Parse(item.Path);
        if (string.IsNullOrWhiteSpace(key))
        {
            return (null, true, null, null);
        }

        var complete = true;
        int? resolved = releaseId;
        try
        {
            var (status, effectiveReleaseId, _) = await proxy.GetEffectiveStatusAsync(
                    key, resolved, null, null, null, cancellationToken,
                    respectPinned: releaseId is not null)
                .ConfigureAwait(false);
            var resolvedFromStatus = effectiveReleaseId ?? ReleaseId(status) ?? resolved;
            resolved = ShouldPinReleaseForMediaInfo(releaseId, status)
                ? resolvedFromStatus
                : null;
            complete = IsComplete(status);
            if (prepare && (resolved is null || !IsReady(status)))
            {
                var runtime = item.RunTimeTicks is long ticks
                    ? (int)(ticks / TimeSpan.TicksPerSecond)
                    : (int?)null;
                try
                {
                    // El .strm principal no fija versión: se prepara sin
                    // release para que TOD elija la mejor fuente (y refresque
                    // en paralelo). Solo una variante con `release=` lo fija.
                    await proxy.PrepareAsync(
                            key, ReleaseForPrepare(releaseId), runtime,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (CatalogoProxyException)
                {
                    // La reproducción seguirá por el auto-prepare de /play.
                }

                status = await proxy.GetStatusAsync(key, releaseId, cancellationToken)
                    .ConfigureAwait(false);
                var statusRelease = ReleaseId(status) ?? releaseId;
                resolved = ShouldPinReleaseForMediaInfo(releaseId, status)
                    ? statusRelease
                    : null;
                complete = IsComplete(status);
                if (waitSeconds > 0 && !IsReady(status) && IsWaitable(status))
                {
                    status = await WaitForReadyAsync(
                            proxy, key, resolved, status, waitSeconds,
                            cancellationToken)
                        .ConfigureAwait(false);
                    var waitedRelease = ReleaseId(status) ?? resolved;
                    resolved = ShouldPinReleaseForMediaInfo(releaseId, status)
                        ? waitedRelease
                        : null;
                    complete = IsComplete(status);
                }
            }
        }
        catch (CatalogoProxyException)
        {
            return (null, true, key, resolved);
        }

        try
        {
            var info = await proxy.GetMediaInfoAsync(key, resolved, cancellationToken)
                .ConfigureAwait(false);
            return (info, complete, key, resolved);
        }
        catch (CatalogoProxyException ex)
        {
            _logger.LogDebug(
                "Medusa media-info unavailable for {Key}: {Message}",
                key,
                ex.Message);
            return (null, true, key, resolved);
        }
    }

    /// <summary>
    /// Release que se envía a TOD en <c>/prepare</c>. Un <c>.strm</c> principal
    /// (sin <c>release=</c>) no debe fijar la versión activa en caché: TOD
    /// elige y puede buscar alternativas nuevas.
    /// </summary>
    /// <param name="pinnedReleaseId">Versión fijada en la URL del .strm.</param>
    /// <returns>El release fijado o <c>null</c>.</returns>
    public static int? ReleaseForPrepare(int? pinnedReleaseId) => pinnedReleaseId;

    /// <summary>
    /// Cuando el .strm principal no fija versión y TOD resuelve el ítem desde
    /// <c>library</c>, no se debe pasar un <c>release_id</c> antiguo a
    /// <c>/media-info</c>, o TOD ocultará <c>local_path</c>.
    /// </summary>
    /// <param name="pinnedReleaseId">Versión fijada en la URL del .strm.</param>
    /// <param name="status">Respuesta de /status de TOD.</param>
    /// <returns><c>true</c> si conviene pasar release_id a /media-info.</returns>
    public static bool ShouldPinReleaseForMediaInfo(int? pinnedReleaseId, JsonElement status)
    {
        if (pinnedReleaseId is not null)
        {
            return true;
        }

        if (status.ValueKind == JsonValueKind.Object
            && status.TryGetProperty("source", out var sourceProp)
            && sourceProp.ValueKind == JsonValueKind.String
            && string.Equals(sourceProp.GetString(), "library", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static bool IsComplete(JsonElement status)
    {
        if (status.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        if (status.TryGetProperty("progress", out var progress)
            && progress.ValueKind == JsonValueKind.Number)
        {
            return progress.GetDouble() >= 0.999;
        }

        if (status.TryGetProperty("state", out var state)
            && state.ValueKind == JsonValueKind.String)
        {
            var value = state.GetString();
            return value is "SEEDING" or "AVAILABLE"
                or "SEEDING_LOCAL" or "AVAILABLE_LOCAL";
        }

        return true;
    }

    /// <summary>
    /// Quita los subtítulos embebidos de las fuentes y desactiva la extracción.
    /// Jellyfin intenta extraer subtítulos con ffmpeg leyendo el fichero entero;
    /// con un torrent a medias esa extracción se queda esperando piezas y reintenta
    /// en bucle infinito o falla al convertir PGS a SRT.
    /// </summary>
    /// <param name="sources">Fuentes de reproducción.</param>
    /// <returns>Las mismas fuentes sin subtítulos embebidos.</returns>
    public static IReadOnlyList<MediaSourceInfo> HideTextSubtitles(
        IReadOnlyList<MediaSourceInfo> sources)
    {
        foreach (var source in sources)
        {
            var streams = source.MediaStreams;
            if (streams is null || streams.Count == 0)
            {
                continue;
            }

            var kept = streams
                .Where(stream => stream.Type != MediaStreamType.Subtitle || stream.IsExternal)
                .ToList();
            if (kept.Count != streams.Count)
            {
                source.MediaStreams = kept;
            }
        }

        return sources;
    }

    /// <summary>
    /// Oculta las pistas de audio que la mayoría de TVs no pueden decodificar
    /// (TrueHD/DTS) cuando existe otra pista compatible. Jellyfin entonces
    /// elige AAC/AC3/EAC3 y puede hacer direct play sin ffmpeg. El dispositivo
    /// con passthrough real puede desactivar esto en la configuración.
    /// </summary>
    public static IReadOnlyList<MediaSourceInfo> HideUnsupportedAudio(
        IReadOnlyList<MediaSourceInfo> sources, bool preferCompatible = true)
    {
        if (!preferCompatible)
        {
            return sources;
        }

        string[] exotic = { "truehd", "dts", "dts-hd", "dts-hd ma", "dtses" };
        foreach (var source in sources)
        {
            var streams = source.MediaStreams;
            if (streams is null || streams.Count == 0)
            {
                continue;
            }

            var audio = streams
                .Where(stream => stream.Type == MediaStreamType.Audio)
                .ToList();
            if (audio.Count <= 1)
            {
                continue;
            }

            var hidden = audio
                .Where(stream => exotic.Contains((stream.Codec ?? string.Empty).Trim().ToLowerInvariant()))
                .ToList();
            var compatible = audio.Except(hidden).ToList();
            if (hidden.Count == 0 || compatible.Count == 0)
            {
                continue;
            }

            source.MediaStreams = streams.Except(hidden).ToList();
        }

        return sources;
    }

    /// <summary>
    /// Aplica el filtro común a todas las respuestas de MediaSources.
    /// </summary>
    public static IReadOnlyList<MediaSourceInfo> DecorateSourcesForMedusa(
        IReadOnlyList<MediaSourceInfo> sources)
    {
        HideTextSubtitles(sources);
        return HideUnsupportedAudio(
            sources, Plugin.Instance?.Configuration.PreferCompatibleAudio ?? true);
    }

    private async Task SaveStreamsAsync(
        BaseItem item,
        IReadOnlyList<MediaStream> streams,
        JsonElement? info,
        CancellationToken cancellationToken)
    {
        var repository = _services.GetRequiredService<IMediaStreamRepository>();
        repository.SaveMediaStreams(item.Id, streams, cancellationToken);
        if (info is not null)
        {
            await EnsureDurationPersistedAsync(item, info.Value, cancellationToken).ConfigureAwait(false);
        }

        EnsureShortcut(item);
    }

    private Task EnsureDurationPersistedAsync(
        BaseItem item,
        JsonElement info,
        CancellationToken cancellationToken)
        => EnsureSiblingDurationsPersistedAsync(
            item, Array.Empty<MediaSourceInfo>(), info, cancellationToken);

    private Task EnsureSiblingDurationsPersistedAsync(
        BaseItem primary,
        IReadOnlyList<MediaSourceInfo> sources,
        JsonElement? info,
        CancellationToken cancellationToken)
    {
        var libraryManager = _services.GetService<ILibraryManager>();
        return PersistEffectiveRunTimeTicksAsync(
            primary,
            sources,
            info,
            libraryManager,
            static (target, updateType, ct) => target.UpdateToRepositoryAsync(updateType, ct),
            _logger,
            cancellationToken);
    }

    /// <summary>
    /// Persists effective duration ticks onto the primary catalog item and any sibling alternate versions.
    /// </summary>
    public static async Task PersistEffectiveRunTimeTicksAsync(
        BaseItem primary,
        IReadOnlyList<MediaSourceInfo> sources,
        JsonElement? info,
        ILibraryManager? libraryManager,
        Func<BaseItem, ItemUpdateType, CancellationToken, Task> persistItem,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var exactTicks = info.HasValue ? CatalogoMediaStreams.DurationTicks(info.Value) : null;
        var effectiveTicks = (exactTicks is > 0 ? exactTicks.Value : (long?)null)
            ?? (primary.RunTimeTicks is > 0 ? primary.RunTimeTicks.Value : (long?)null)
            ?? DefaultFallbackTicks(primary);

        var targets = new List<BaseItem> { primary };
        var seenIds = new HashSet<Guid> { primary.Id };
        if (libraryManager is not null && sources.Count > 0)
        {
            foreach (var source in sources)
            {
                if (!Guid.TryParse(source.Id, out var siblingId)
                    || siblingId == Guid.Empty
                    || !seenIds.Add(siblingId))
                {
                    continue;
                }

                var sibling = libraryManager.GetItemById(siblingId);
                if (sibling is not null && IsStrmItem(sibling))
                {
                    targets.Add(sibling);
                }
            }
        }

        foreach (var target in targets)
        {
            var fallbackTicks = DefaultFallbackTicks(target);
            var currentTicks = target.RunTimeTicks;
            var missing = !currentTicks.HasValue || currentTicks.Value <= 0;
            var replaceFallbackWithExact = exactTicks is > 0
                && currentTicks.HasValue
                && (currentTicks.Value == fallbackTicks || currentTicks.Value < exactTicks.Value)
                && currentTicks.Value != exactTicks.Value;
            if (!missing && !replaceFallbackWithExact)
            {
                continue;
            }

            target.RunTimeTicks = effectiveTicks;
            try
            {
                await persistItem(target, ItemUpdateType.MetadataEdit, cancellationToken)
                    .ConfigureAwait(false);
                logger?.LogInformation(
                    "Medusa fast start: persisted RunTimeTicks {Ticks} for {Item} ({Id})",
                    effectiveTicks,
                    target.Name,
                    target.Id);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Failed to persist RunTimeTicks for {Item}", target.Name);
            }
        }
    }

    private static void EnsureShortcut(BaseItem item)
    {
        if (string.Equals(item.Container, "strm", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(item.Container))
        {
            item.Container = "mkv";
        }

        if (!item.IsShortcut || string.IsNullOrWhiteSpace(item.Path)
            || !string.IsNullOrWhiteSpace(item.ShortcutPath))
        {
            return;
        }

        var line = File.ReadLines(item.Path)
            .Select(value => value.Trim())
            .FirstOrDefault(value => value.Length > 0 && !value.StartsWith('#'));
        if (!string.IsNullOrWhiteSpace(line))
        {
            item.ShortcutPath = line;
        }
    }

    private static int? ReleaseId(JsonElement status)
    {
        if (!status.TryGetProperty("release_id", out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var number))
        {
            return null;
        }

        return number;
    }

    private static bool IsReady(JsonElement status)
        => status.TryGetProperty("stream_ready", out var value)
            && value.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Indica si merece la pena esperar a que TOD arranque el stream. Los
    /// estados terminales no deben bloquear el PlaybackInfo nativo.
    /// </summary>
    /// <param name="status">Respuesta de /status de TOD.</param>
    /// <returns><c>true</c> si el estado todavía puede avanzar.</returns>
    public static bool IsWaitable(JsonElement status)
    {
        if (status.ValueKind != JsonValueKind.Object
            || !status.TryGetProperty("state", out var state)
            || state.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        return state.GetString() is
            "COLD" or "DOWNLOADING" or "PAUSED" or "SEEDING"
            or "AVAILABLE" or "SEEDING_LOCAL" or "AVAILABLE_LOCAL";
    }

    private static async Task<JsonElement> WaitForReadyAsync(
        CatalogoProxyClient proxy,
        string key,
        int? releaseId,
        JsonElement status,
        int waitSeconds,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
        while (DateTime.UtcNow < deadline
            && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                status = await proxy.GetStatusAsync(
                        key, releaseId, cancellationToken)
                    .ConfigureAwait(false);
                releaseId = ReleaseId(status) ?? releaseId;
                if (IsReady(status) || !IsWaitable(status))
                {
                    return status;
                }
            }
            catch (OperationCanceledException)
            {
                return status;
            }
            catch (CatalogoProxyException)
            {
                return status;
            }
        }

        return status;
    }

    private static IReadOnlyList<MediaSourceInfo> Decorate(
        BaseItem item,
        IReadOnlyList<MediaSourceInfo> sources,
        JsonElement? info,
        IReadOnlyList<MediaStream>? streams,
        bool native)
    {
        if (sources.Count == 0)
        {
            return sources;
        }

        var container = info.HasValue ? CatalogoMediaStreams.Container(info.Value) : null;
        var ticks = info.HasValue ? CatalogoMediaStreams.DurationTicks(info.Value) : null;
        var size = info.HasValue ? CatalogoMediaStreams.MediaSize(info.Value) : null;
        var effectiveTicks = ticks ?? item.RunTimeTicks ?? DefaultFallbackTicks(item);
        foreach (var source in sources)
        {
            FixSourceForCatalogo(source, item, native, container);

            source.RunTimeTicks ??= effectiveTicks;

            if (size.HasValue)
            {
                // El tamaño del .strm no es el del vídeo; el cliente lo usa
                // para la barra de progreso y para calcular seeks.
                source.Size = size;
            }

            if (streams is not null
                && (source.MediaStreams is null || source.MediaStreams.Count == 0))
            {
                source.MediaStreams = streams.ToList();
            }
        }

        return sources;
    }

    public static IReadOnlyList<MediaSourceInfo> NormalizeStrmSources(
        IReadOnlyList<MediaSourceInfo> sources)
    {
        foreach (var source in sources)
        {
            NormalizeMediaSource(source);
        }
        return sources;
    }

    private static void NormalizeMediaSource(MediaSourceInfo? source)
    {
        if (source == null)
        {
            return;
        }

        if (string.Equals(source.Container, "strm", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(source.Container))
        {
            source.Container = "mkv";
        }

        DecorateSourcesForMedusa(new[] { source });
    }

    private async Task ApplyLocalMediaSourcesAsync(
        BaseItem item,
        IReadOnlyList<MediaSourceInfo>? sources,
        string? prefetchedKey,
        int? prefetchedReleaseId,
        JsonElement? prefetchedInfo,
        bool native,
        CancellationToken cancellationToken)
    {
        if (sources is null || sources.Count == 0)
        {
            return;
        }

        var (itemKey, itemReleaseId) = StrmResolver.Parse(item.Path);
        CatalogoProxyClient? proxy = null;

        foreach (var source in sources)
        {
            var (srcKey, srcReleaseId) = StrmResolver.ParseUrl(source.Path);
            if (string.IsNullOrWhiteSpace(srcKey))
            {
                srcKey = itemKey;
                srcReleaseId ??= itemReleaseId;
            }
            if (string.IsNullOrWhiteSpace(srcKey))
            {
                continue;
            }

            string? localPath = null;
            string? container = null;
            var cacheKey = $"{srcKey}|{srcReleaseId?.ToString() ?? string.Empty}";
            var now = DateTimeOffset.UtcNow;

            if (prefetchedInfo is not null
                && string.Equals(srcKey, prefetchedKey, StringComparison.Ordinal)
                && (srcReleaseId == prefetchedReleaseId
                    || (srcReleaseId is null && itemReleaseId is null)))
            {
                (localPath, container) = ExtractLocalFromMediaInfo(prefetchedInfo.Value);
                _localCache[cacheKey] = new CachedLocalMedia(localPath, container, now.Add(LocalCacheTtl));
            }
            else if (_localCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now)
            {
                localPath = cached.LocalPath;
                container = cached.Container;
            }
            else
            {
                try
                {
                    proxy ??= _services.GetRequiredService<CatalogoProxyClient>();
                    var info = await proxy.GetMediaInfoAsync(srcKey, srcReleaseId, cancellationToken)
                        .ConfigureAwait(false);
                    (localPath, container) = ExtractLocalFromMediaInfo(info);
                    _localCache[cacheKey] = new CachedLocalMedia(localPath, container, now.Add(LocalCacheTtl));
                }
                catch (Exception ex) when (ex is CatalogoProxyException or HttpRequestException or OperationCanceledException)
                {
                    _logger.LogDebug("Medusa local lookup skipped for {Key}: {Message}", srcKey, ex.Message);
                }
            }

            RememberRelease(source, srcReleaseId);
            if (ApplyLocalPath(source, localPath, container))
            {
                FixSourceForCatalogo(source, item, native, container);
            }
        }
    }

    public static (string? LocalPath, string? Container) ExtractLocalFromMediaInfo(JsonElement info)
    {
        if (info.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        string? localPath = null;
        if (info.TryGetProperty("local_path", out var pathProp)
            && pathProp.ValueKind == JsonValueKind.String)
        {
            localPath = pathProp.GetString();
        }

        return (string.IsNullOrWhiteSpace(localPath) ? null : localPath, CatalogoMediaStreams.Container(info));
    }

    private static int? ReadRelease(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var (_, releaseId) = path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
            ? StrmResolver.Parse(path)
            : StrmResolver.ParseUrl(path);
        return releaseId;
    }

    /// <summary>
    /// Associates a release id with a media source before its path is
    /// replaced by a local path. Safe to call repeatedly.
    /// </summary>
    /// <param name="source">Jellyfin media source.</param>
    /// <param name="releaseId">Release parsed from the .strm / play URL.</param>
    public static void RememberRelease(MediaSourceInfo? source, int? releaseId)
    {
        if (source is null || string.IsNullOrWhiteSpace(source.Id) || releaseId is null)
        {
            return;
        }

        ReleaseByMediaSourceId[source.Id] = releaseId.Value;
    }

    /// <summary>
    /// Gets the release remembered for a media source whose path may already
    /// have been rewritten to a local file.
    /// </summary>
    /// <param name="source">Jellyfin media source.</param>
    /// <returns>The release id, when known.</returns>
    public static int? ReleaseOf(MediaSourceInfo? source)
        => source is not null
            && !string.IsNullOrWhiteSpace(source.Id)
            && ReleaseByMediaSourceId.TryGetValue(source.Id, out var releaseId)
                ? releaseId
                : null;

    /// <summary>
    /// Switches a MediaSourceInfo from the TOD HTTP proxy URL to the complete
    /// local file on disk so Jellyfin streams directly without proxying bytes.
    /// </summary>
    public static bool ApplyLocalPath(
        MediaSourceInfo source,
        string? localPath,
        string? container = null,
        Func<string, bool>? fileExists = null)
    {
        if (source is null)
        {
            return false;
        }

        RememberRelease(source, ReadRelease(source.Path));
        if (string.IsNullOrWhiteSpace(localPath)
            || !Path.IsPathRooted(localPath))
        {
            return false;
        }

        var exists = fileExists ?? File.Exists;
        if (!exists(localPath))
        {
            return false;
        }

        source.Path = localPath;
        source.Protocol = MediaProtocol.File;
        source.IsRemote = false;
        source.SupportsDirectPlay = true;
        source.SupportsDirectStream = true;

        if (!string.IsNullOrWhiteSpace(container))
        {
            source.Container = container;
        }
        else if (string.Equals(source.Container, "strm", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(source.Container))
        {
            var ext = Path.GetExtension(localPath).TrimStart(Convert.ToChar(46)).ToLowerInvariant();
            source.Container = string.IsNullOrWhiteSpace(ext) ? "mkv" : ext;
        }

        return true;
    }

    private static void FixSourceForCatalogo(
        MediaSourceInfo source,
        BaseItem item,
        bool native,
        string? container = null)
    {
        if (native && source.Protocol != MediaProtocol.File)
        {
            // El Path del .strm apunta a TOD en loopback (o a un host de
            // Docker). Un cliente nativo no puede abrirlo; forzamos el
            // proxy de Jellyfin. Medusa y los ficheros locales no entran aquí.
            source.SupportsDirectPlay = false;
            source.SupportsDirectStream = true;
        }

        // ffmpeg falla si el contenedor es "strm" durante transcodificación
        // o direct stream remuxing ("Unable to choose an output format for ...strm").
        if (!string.IsNullOrWhiteSpace(container))
        {
            source.Container = container;
        }
        else if (string.Equals(source.Container, "strm", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(source.Container))
        {
            source.Container = "mkv";
        }

        if (!source.RunTimeTicks.HasValue)
        {
            source.RunTimeTicks = item.RunTimeTicks ?? DefaultFallbackTicks(item);
        }
    }

    private static long DefaultFallbackTicks(BaseItem item)
    {
        var typeName = item?.GetType().Name;
        return typeName != null && typeName.Contains("Episode", StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromMinutes(45).Ticks
            : TimeSpan.FromMinutes(90).Ticks;
    }
}
