using System.Collections.Concurrent;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Catalogo.Services;

/// <summary>
/// Estado de una solicitud de escaneo bajo demanda de segmentos multimedia.
/// </summary>
public enum MediaSegmentScanStatus
{
    NotFound,
    Unsupported,
    Ready,
    Scanning,
    Cooldown,
    Triggered
}

/// <summary>
/// Resultado de <see cref="MediaSegmentScanService.RequestScanAsync"/>.
/// </summary>
public sealed record MediaSegmentScanResult(
    MediaSegmentScanStatus Status,
    bool Triggered,
    int Count,
    bool HasIntro,
    bool HasOutro)
{
    public string StatusKey => Status switch
    {
        MediaSegmentScanStatus.NotFound => "not_found",
        MediaSegmentScanStatus.Unsupported => "unsupported",
        MediaSegmentScanStatus.Ready => "ready",
        MediaSegmentScanStatus.Scanning => "scanning",
        MediaSegmentScanStatus.Cooldown => "cooldown",
        MediaSegmentScanStatus.Triggered => "triggered",
        _ => "unknown"
    };

    public static MediaSegmentScanResult NotFound()
        => new(MediaSegmentScanStatus.NotFound, false, 0, false, false);
}

/// <summary>
/// Lanza escaneos puntuales de <see cref="IMediaSegmentManager"/> para un único
/// ítem (por ejemplo, al empezar la reproducción cuando aún faltan marcas de
/// Intro/Outro) sin depender de la cola global de Jellyfin. Los segmentos
/// obtenidos se guardan en la base de datos nativa de Jellyfin y quedan
/// disponibles para todos los usuarios del servidor.
/// </summary>
public sealed class MediaSegmentScanService : IDisposable
{
    private const int MaxCooldownEntries = 2048;

    private static readonly TimeSpan DefaultCooldown = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DefaultScanTimeout = TimeSpan.FromSeconds(45);

    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSegmentManager _mediaSegmentManager;
    private readonly ILogger<MediaSegmentScanService> _logger;
    private readonly TimeSpan _cooldown;
    private readonly TimeSpan _scanTimeout;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ConcurrentDictionary<Guid, byte> _inFlight = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastScanAttemptUtc = new();
    private readonly SemaphoreSlim _scanGate;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediaSegmentScanService"/> class.
    /// </summary>
    public MediaSegmentScanService(
        ILibraryManager libraryManager,
        IMediaSegmentManager mediaSegmentManager,
        ILogger<MediaSegmentScanService> logger,
        TimeSpan? cooldown = null,
        TimeSpan? scanTimeout = null,
        int maxConcurrentScans = 2,
        Func<DateTimeOffset>? utcNow = null)
    {
        _libraryManager = libraryManager;
        _mediaSegmentManager = mediaSegmentManager;
        _logger = logger;
        _cooldown = cooldown ?? DefaultCooldown;
        _scanTimeout = scanTimeout ?? DefaultScanTimeout;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _scanGate = new SemaphoreSlim(Math.Max(1, maxConcurrentScans));
    }

    /// <summary>
    /// Solicita el escaneo bajo demanda de los segmentos de <paramref name="itemId"/>.
    /// Nunca bloquea esperando a proveedores externos: el escaneo se ejecuta en segundo plano
    /// con concurrencia acotada, deduplicación por ítem y cooldown tras cada intento.
    /// </summary>
    public Task<MediaSegmentScanResult> RequestScanAsync(
        Guid itemId,
        CancellationToken cancellationToken = default)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return Task.FromResult(MediaSegmentScanResult.NotFound());
        }

        return RequestScanForItemAsync(item, cancellationToken);
    }

    /// <summary>
    /// Solicita el escaneo bajo demanda para una entidad ya resuelta.
    /// </summary>
    public async Task<MediaSegmentScanResult> RequestScanForItemAsync(
        BaseItem item,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_mediaSegmentManager.IsTypeSupported(item))
        {
            return new MediaSegmentScanResult(
                MediaSegmentScanStatus.Unsupported,
                Triggered: false,
                Count: 0,
                HasIntro: false,
                HasOutro: false);
        }

        var libraryOptions = _libraryManager.GetLibraryOptions(item) ?? new LibraryOptions();
        var existingSegments = await GetExistingSegmentsAsync(item, libraryOptions)
            .ConfigureAwait(false);
        var hasIntro = existingSegments.Any(s => s.Type == MediaSegmentType.Intro);
        var hasOutro = existingSegments.Any(s => s.Type == MediaSegmentType.Outro);

        if (hasIntro && hasOutro)
        {
            return new MediaSegmentScanResult(
                MediaSegmentScanStatus.Ready,
                Triggered: false,
                Count: existingSegments.Count,
                HasIntro: true,
                HasOutro: true);
        }

        var now = _utcNow();
        if (_lastScanAttemptUtc.TryGetValue(item.Id, out var lastAttempt) && (now - lastAttempt) < _cooldown)
        {
            return new MediaSegmentScanResult(
                _inFlight.ContainsKey(item.Id) ? MediaSegmentScanStatus.Scanning : MediaSegmentScanStatus.Cooldown,
                Triggered: false,
                Count: existingSegments.Count,
                HasIntro: hasIntro,
                HasOutro: hasOutro);
        }

        if (!_inFlight.TryAdd(item.Id, 0))
        {
            return new MediaSegmentScanResult(
                MediaSegmentScanStatus.Scanning,
                Triggered: false,
                Count: existingSegments.Count,
                HasIntro: hasIntro,
                HasOutro: hasOutro);
        }

        RecordScanAttempt(item.Id, now);

        _ = Task.Run(() => RunScanInBackgroundAsync(item, libraryOptions));

        return new MediaSegmentScanResult(
            MediaSegmentScanStatus.Triggered,
            Triggered: true,
            Count: existingSegments.Count,
            HasIntro: hasIntro,
            HasOutro: hasOutro);
    }

    /// <summary>
    /// Indica si hay un escaneo en curso para <paramref name="itemId"/>.
    /// </summary>
    public bool IsScanning(Guid itemId) => _inFlight.ContainsKey(itemId);

    /// <inheritdoc />
    public void Dispose()
    {
        _scanGate.Dispose();
    }

    private async Task<List<MediaSegmentDto>> GetExistingSegmentsAsync(
        BaseItem item,
        LibraryOptions libraryOptions)
    {
        try
        {
            var segments = await _mediaSegmentManager
                .GetSegmentsAsync(item, typeFilter: null, libraryOptions, filterByProvider: true)
                .ConfigureAwait(false);
            return segments?.ToList() ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "No se pudieron consultar los segmentos actuales de {ItemId}", item.Id);
            return [];
        }
    }

    private async Task RunScanInBackgroundAsync(BaseItem item, LibraryOptions libraryOptions)
    {
        var acquired = false;
        try
        {
            using var timeoutCts = new CancellationTokenSource(_scanTimeout);
            await _scanGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            acquired = true;

            _logger.LogInformation(
                "Escaneo bajo demanda de MediaSegments iniciado para {ItemId} ({Name})",
                item.Id,
                item.Name);

            // forceOverwrite=false protege las marcas ya existentes si falta solo una de ellas
            // o si un proveedor externo falla temporalmente.
            await _mediaSegmentManager
                .RunSegmentPluginProviders(item, libraryOptions, forceOverwrite: false, timeoutCts.Token)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "Escaneo bajo demanda de MediaSegments completado para {ItemId}",
                item.Id);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug(
                "Escaneo bajo demanda de MediaSegments cancelado por timeout ({Timeout}s) para {ItemId}",
                _scanTimeout.TotalSeconds,
                item.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Fallo en el escaneo bajo demanda de MediaSegments para {ItemId}",
                item.Id);
        }
        finally
        {
            if (acquired)
            {
                _scanGate.Release();
            }

            _inFlight.TryRemove(item.Id, out _);
        }
    }

    private void RecordScanAttempt(Guid itemId, DateTimeOffset now)
    {
        _lastScanAttemptUtc[itemId] = now;
        if (_lastScanAttemptUtc.Count <= MaxCooldownEntries)
        {
            return;
        }

        foreach (var entry in _lastScanAttemptUtc)
        {
            if ((now - entry.Value) >= _cooldown)
            {
                _lastScanAttemptUtc.TryRemove(entry.Key, out _);
            }
        }
    }
}
