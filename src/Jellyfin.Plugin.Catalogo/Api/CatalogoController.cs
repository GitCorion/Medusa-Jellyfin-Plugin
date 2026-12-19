using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Catalogo.Playback;
using Jellyfin.Plugin.Catalogo.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Dto;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Catalogo.Api;

/// <summary>
/// Companion API for Medusa-aware Jellyfin clients.
/// </summary>
[ApiController]
[Authorize]
// Alias legacy para la app estable 2.4.1; se puede retirar cuando la
// estable use /Medusa. La beta 2.4.2-beta.3+ ya usa /Medusa.
[Route("Catalogo")]
[Route("Medusa")]
[Produces("application/json")]
public class CatalogoController : ControllerBase
{
    private static readonly ConcurrentDictionary<Guid, int> _seasonMergeVersions = new();

    private readonly ILibraryManager _libraryManager;
    private readonly CatalogoProxyClient _proxy;
    private readonly ILogger<CatalogoController> _logger;
    private readonly MedusaDataStore? _store;
    private readonly TmdbProxyClient? _tmdb;
    private readonly TraktTokenService? _trakt;
    private readonly LibraryChangeTracker? _changeTracker;
    private readonly ILibraryMonitor? _libraryMonitor;
    private readonly IDirectoryService? _directoryService;
    private readonly IFileSystem? _fileSystem;
    private readonly RecommendationStore? _recommendations;
    private readonly IUserManager? _userManager;
    private readonly IUserDataManager? _userDataManager;
    private readonly MediaSegmentScanService? _segmentScan;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatalogoController"/> class.
    /// Los servicios nuevos son opcionales para conservar el constructor que
    /// usan los tests de contrato; DI los inyecta cuando están registrados.
    /// </summary>
    public CatalogoController(
        ILibraryManager libraryManager,
        CatalogoProxyClient proxy,
        ILogger<CatalogoController> logger,
        MedusaDataStore? store = null,
        TmdbProxyClient? tmdb = null,
        TraktTokenService? trakt = null,
        LibraryChangeTracker? changeTracker = null,
        ILibraryMonitor? libraryMonitor = null,
        IDirectoryService? directoryService = null,
        IFileSystem? fileSystem = null,
        RecommendationStore? recommendations = null,
        IUserManager? userManager = null,
        IUserDataManager? userDataManager = null,
        MediaSegmentScanService? segmentScan = null)
    {
        _libraryManager = libraryManager;
        _proxy = proxy;
        _logger = logger;
        _store = store;
        _tmdb = tmdb;
        _trakt = trakt;
        _changeTracker = changeTracker;
        _libraryMonitor = libraryMonitor;
        _directoryService = directoryService;
        _fileSystem = fileSystem;
        _recommendations = recommendations;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _segmentScan = segmentScan;
    }

    private MedusaDataStore Store => _store
        ?? throw new InvalidOperationException("MedusaDataStore is not registered.");

    private TmdbProxyClient TmdbClient => _tmdb
        ?? throw new InvalidOperationException("TmdbProxyClient is not registered.");

    private TraktTokenService Trakt => _trakt
        ?? throw new InvalidOperationException("TraktTokenService is not registered.");

    private RecommendationStore Recommendations => _recommendations
        ?? throw new InvalidOperationException("RecommendationStore is not registered.");

    private IUserManager UserManager => _userManager
        ?? throw new InvalidOperationException("IUserManager is not registered.");

    /// <summary>
    /// Returns plugin capabilities.
    /// </summary>
    [HttpGet("Capabilities")]
    [AllowAnonymous]
    public ActionResult Capabilities()
    {
        var version = typeof(Plugin).Assembly.GetName().Version?.ToString()
            ?? "1.0.0.0";
        return Ok(new
        {
            api_version = 1,
            plugin_version = version,
            name = "Medusa",
            features = new[]
            {
                "status",
                "prepare",
                "lease",
                "media-info",
                "fast-start",
                "versions",
                "version-negotiation",
                "tmdb-proxy",
                "trakt-sync",
                "library-refresh",
                "library-changes",
                "recommendations",
                "segment-scan"
            },
            native_mode = Plugin.Instance?.Configuration.NativeMode ?? false,
            proxy_configured = !string.IsNullOrWhiteSpace(
                Plugin.Instance?.Configuration.ProxyUrl),
            tmdb_configured = !string.IsNullOrWhiteSpace(
                Plugin.Instance?.Configuration.TmdbApiKey)
        });
    }

    /// <summary>
    /// Gets the additive Medusa sync configuration for the authenticated user.
    /// Nunca devuelve secretos ni la clave TMDB.
    /// </summary>
    [HttpGet("Config")]
    public async Task<ActionResult> GetConfig()
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized(new { error = "unauthorized", message = "Se requiere un usuario de Jellyfin." });
        }

        var credentials = await Store.GetAsync(userId.Value.ToString());
        return Ok(new
        {
            tmdb_configured = !string.IsNullOrWhiteSpace(
                Plugin.Instance?.Configuration.TmdbApiKey),
            trakt_synced = credentials is not null,
            trakt_username = string.IsNullOrWhiteSpace(credentials?.Username)
                ? null
                : credentials.Username,
            trakt_revision = credentials?.Revision ?? 0
        });
    }

    /// <summary>
    /// Gets the Trakt credentials of the authenticated user, refreshing the
    /// access token on a best-effort basis.
    /// </summary>
    [HttpGet("Trakt/Credentials")]
    public async Task<ActionResult> GetTraktCredentials(CancellationToken cancellationToken)
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized(new { error = "unauthorized", message = "Se requiere un usuario de Jellyfin." });
        }

        var key = userId.Value.ToString();
        var credentials = await Store.GetAsync(key);
        if (credentials is null)
        {
            return Ok(new { configured = false });
        }

        var fresh = await Trakt.EnsureFreshAsync(key, credentials, cancellationToken);
        return Ok(TraktDto(fresh));
    }

    /// <summary>
    /// Stores the Trakt credentials of the authenticated user.
    /// </summary>
    [HttpPut("Trakt/Credentials")]
    public async Task<ActionResult> PutTraktCredentials([FromBody] TraktCredentialsInput? body)
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized(new { error = "unauthorized", message = "Se requiere un usuario de Jellyfin." });
        }

        if (body is null
            || string.IsNullOrWhiteSpace(body.AccessToken)
            || string.IsNullOrWhiteSpace(body.ClientId))
        {
            return BadRequest(new
            {
                error = "invalid_credentials",
                message = "access_token y client_id son obligatorios."
            });
        }

        var input = new TraktCredentials
        {
            AccessToken = body.AccessToken,
            RefreshToken = body.RefreshToken ?? string.Empty,
            ExpiresIn = body.ExpiresIn,
            CreatedAt = body.CreatedAt,
            ClientId = body.ClientId,
            ClientSecret = body.ClientSecret ?? string.Empty,
            Username = body.Username ?? string.Empty
        };
        var (stored, conflict) = await Store.UpsertAsync(
            userId.Value.ToString(), input, body.BaseRevision);
        if (conflict)
        {
            return StatusCode(409, TraktDto(stored));
        }

        return Ok(TraktDto(stored));
    }

    /// <summary>
    /// Deletes the Trakt credentials of the authenticated user.
    /// </summary>
    [HttpDelete("Trakt/Credentials")]
    public async Task<ActionResult> DeleteTraktCredentials([FromQuery] int? baseRevision = null)
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized(new { error = "unauthorized", message = "Se requiere un usuario de Jellyfin." });
        }

        var key = userId.Value.ToString();
        var deleted = await Store.DeleteAsync(key, baseRevision);
        if (!deleted && baseRevision.HasValue)
        {
            var current = await Store.GetAsync(key);
            return StatusCode(409, TraktDto(current ?? new TraktCredentials()));
        }

        return Ok(new { deleted = true });
    }

    /// <summary>
    /// Lists enabled Jellyfin users that can receive recommendations from the
    /// authenticated user.
    /// </summary>
    [HttpGet("Recommendations/Targets")]
    public ActionResult GetRecommendationTargets()
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized(new { error = "unauthorized", message = "Se requiere un usuario de Jellyfin." });
        }

        var users = UserManager.GetUsers()
            .Where(u => u.Id != userId.Value && !u.HasPermission(PermissionKind.IsDisabled))
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .Select(u => new
            {
                id = u.Id,
                name = u.Username
            })
            .ToList();

        return Ok(new { users });
    }

    /// <summary>
    /// Sends a direct recommendation of an existing Jellyfin item to one or
    /// more users.
    /// </summary>
    [HttpPost("Recommendations")]
    public async Task<ActionResult> CreateRecommendation([FromBody] RecommendationCreateInput? body)
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized(new { error = "unauthorized", message = "Se requiere un usuario de Jellyfin." });
        }

        if (body?.ItemId is null || body.ItemId.Value == Guid.Empty)
        {
            return BadRequest(new
            {
                error = "invalid_item",
                message = "item_id es obligatorio."
            });
        }

        var recipientIds = CollectRecipientIds(body);
        if (recipientIds.Count == 0)
        {
            return BadRequest(new
            {
                error = "invalid_recipients",
                message = "Debes indicar al menos un usuario destino en to_user_id o to_user_ids."
            });
        }

        var item = _libraryManager.GetItemById(body.ItemId.Value);
        if (item is null)
        {
            return NotFound(new
            {
                error = "item_not_found",
                message = "El ítem no existe en Jellyfin."
            });
        }

        var sender = UserManager.GetUserById(userId.Value);
        if (sender is not null && !CanUserAccessItem(sender, item))
        {
            return StatusCode(403, new
            {
                error = "forbidden",
                message = "No tienes permiso para acceder a este ítem."
            });
        }

        var validTargets = new List<Guid>();
        var skipped = new List<object>();

        foreach (var targetId in recipientIds)
        {
            if (targetId == Guid.Empty || targetId == userId.Value)
            {
                skipped.Add(new { user_id = targetId, reason = "self_or_invalid" });
                continue;
            }

            var targetUser = UserManager.GetUserById(targetId);
            if (targetUser is null)
            {
                skipped.Add(new { user_id = targetId, reason = "user_not_found" });
                continue;
            }

            if (targetUser.HasPermission(PermissionKind.IsDisabled))
            {
                skipped.Add(new { user_id = targetId, reason = "user_disabled" });
                continue;
            }

            if (!CanUserAccessItem(targetUser, item))
            {
                skipped.Add(new { user_id = targetId, reason = "item_not_accessible" });
                continue;
            }

            validTargets.Add(targetId);
        }

        if (validTargets.Count == 0)
        {
            var firstReason = skipped.Count > 0
                ? skipped[0].GetType().GetProperty("reason")?.GetValue(skipped[0]) as string
                : null;
            if (string.Equals(firstReason, "item_not_accessible", StringComparison.Ordinal))
            {
                return StatusCode(403, new
                {
                    error = "item_not_accessible",
                    message = "Ninguno de los destinatarios tiene acceso a este ítem.",
                    skipped
                });
            }

            if (string.Equals(firstReason, "user_not_found", StringComparison.Ordinal))
            {
                return NotFound(new
                {
                    error = "user_not_found",
                    message = "Ninguno de los destinatarios existe.",
                    skipped
                });
            }

            return BadRequest(new
            {
                error = "invalid_recipients",
                message = "No hay destinatarios válidos para recomendar.",
                skipped
            });
        }

        var created = await Recommendations.UpsertBatchAsync(
            userId.Value,
            validTargets,
            item.Id,
            body.Note);
        var senderName = sender?.Username ?? string.Empty;

        return Ok(new
        {
            recommendations = created.Select(r => RecommendationDto(r, senderName, item)).ToList(),
            skipped
        });
    }

    /// <summary>
    /// Lists recommendations received by the authenticated user.
    /// </summary>
    [HttpGet("Recommendations/Inbox")]
    public async Task<ActionResult> GetRecommendationsInbox()
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized(new { error = "unauthorized", message = "Se requiere un usuario de Jellyfin." });
        }

        var currentUser = _userManager?.GetUserById(userId.Value);
        var records = await Recommendations.GetInboxAsync(userId.Value);
        var items = new List<object>();
        var unreadCount = 0;
        var unnotifiedCount = 0;

        foreach (var record in records)
        {
            var item = _libraryManager.GetItemById(record.ItemId);
            if (item is null)
            {
                continue;
            }

            if (currentUser is not null && !CanUserAccessItem(currentUser, item))
            {
                continue;
            }

            if (currentUser is not null && IsItemWatchedOrStarted(currentUser, item))
            {
                continue;
            }

            if (string.Equals(record.Status, RecommendationStatus.Unread, StringComparison.Ordinal))
            {
                unreadCount++;
            }

            if (string.IsNullOrWhiteSpace(record.NotifiedAtUtc))
            {
                unnotifiedCount++;
            }

            var senderName = _userManager?.GetUserById(record.FromUserId)?.Username ?? string.Empty;
            items.Add(RecommendationDto(record, senderName, item));
        }

        return Ok(new
        {
            unread_count = unreadCount,
            unnotified_count = unnotifiedCount,
            items
        });
    }

    /// <summary>
    /// Marks one or more received recommendations as notified so the initial
    /// alert is not shown again on other devices.
    /// </summary>
    [HttpPost("Recommendations/Notified")]
    public async Task<ActionResult> MarkRecommendationsNotified([FromBody] RecommendationIdsInput? body)
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized(new { error = "unauthorized", message = "Se requiere un usuario de Jellyfin." });
        }

        var ids = body?.Ids ?? Array.Empty<Guid>();
        var updated = await Recommendations.MarkNotifiedAsync(ids, userId.Value);
        return Ok(new { updated });
    }

    /// <summary>
    /// Marks a received recommendation as seen.
    /// </summary>
    [HttpPost("Recommendations/{id:guid}/Read")]
    public async Task<ActionResult> MarkRecommendationRead(Guid id)
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized(new { error = "unauthorized", message = "Se requiere un usuario de Jellyfin." });
        }

        var (found, forbidden, record) = await Recommendations.MarkReadAsync(id, userId.Value);
        if (!found)
        {
            return NotFound(new { error = "recommendation_not_found", message = "La recomendación no existe." });
        }

        if (forbidden || record is null)
        {
            return StatusCode(403, new { error = "forbidden", message = "No puedes modificar esta recomendación." });
        }

        var senderName = _userManager?.GetUserById(record.FromUserId)?.Username ?? string.Empty;
        var item = _libraryManager.GetItemById(record.ItemId);
        return Ok(RecommendationDto(record, senderName, item));
    }

    /// <summary>
    /// Dismisses or deletes a recommendation owned by the recipient or sender.
    /// </summary>
    [HttpDelete("Recommendations/{id:guid}")]
    public async Task<ActionResult> DeleteRecommendation(Guid id)
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized(new { error = "unauthorized", message = "Se requiere un usuario de Jellyfin." });
        }

        var (found, forbidden) = await Recommendations.DeleteAsync(id, userId.Value);
        if (!found)
        {
            return NotFound(new { error = "recommendation_not_found", message = "La recomendación no existe." });
        }

        if (forbidden)
        {
            return StatusCode(403, new { error = "forbidden", message = "No puedes eliminar esta recomendación." });
        }

        return Ok(new { deleted = true });
    }

    /// <summary>
    /// Read-only proxy to the TMDB API v3 for Medusa clients.
    /// </summary>
    [HttpGet("Tmdb/{**path}")]
    public async Task<ActionResult> Tmdb(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(Plugin.Instance?.Configuration.TmdbApiKey))
        {
            return StatusCode(503, new
            {
                error = "tmdb_not_configured",
                message = "Configura la clave API de TMDB (v3) en el plugin."
            });
        }

        var query = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Request.Query)
        {
            query[pair.Key] = pair.Value.Count > 0
                ? pair.Value[pair.Value.Count - 1]
                : null;
        }

        var (status, body) = await TmdbClient.GetAsync(path, query, cancellationToken);
        return new ContentResult
        {
            StatusCode = status,
            Content = body,
            ContentType = "application/json"
        };
    }

    /// <summary>
    /// Gets the Catalogo status for a Jellyfin item.
    /// </summary>
    [HttpGet("Status/{itemId:guid}")]
    public async Task<ActionResult> Status(
        Guid itemId,
        [FromQuery] int? release,
        CancellationToken cancellationToken = default,
        [FromQuery] int? maxWidth = null,
        [FromQuery] bool? supports4k = null,
        [FromQuery] bool? supportsDv = null,
        [FromQuery] string? device = null)
    {
        var capabilities = DeviceCapabilities.Parse(device);
        // Los parámetros legacy siguen mandando: un cliente antiguo no envía
        // device y un cliente nuevo no necesita repetir los campos compartidos.
        var effectiveMaxWidth = maxWidth ?? capabilities?.MaxWidth;
        var effectiveSupports4k = supports4k ?? capabilities?.Supports4k;
        var effectiveSupportsDv = supportsDv ?? capabilities?.SupportsDv;

        var mapped = Map(itemId, release);
        if (mapped is null)
        {
            return Ok(new { is_catalog = false, item_id = itemId });
        }

        try
        {
            var (status, effectiveReleaseId, _) =
                await _proxy.GetEffectiveStatusAsync(
                    mapped.Value.Key,
                    mapped.Value.ReleaseId,
                    effectiveMaxWidth,
                    effectiveSupports4k,
                    effectiveSupportsDv,
                    cancellationToken,
                    respectPinned: mapped.Value.PinnedExplicitly,
                    device: capabilities);
            var responseReleaseId = effectiveReleaseId ?? mapped.Value.ReleaseId;
            var (recommendedMediaSourceId, recommendedReleaseId, versions, mediaSourceVersions) =
                NegotiateVersions(
                    itemId,
                    // TOD puede redirigir un release fijado sin marcarlo como
                    // "unavailable" (p. ej. rescate local). Negociar siempre
                    // con el release activo evita recomendar el viejo.
                    responseReleaseId,
                    status,
                    effectiveMaxWidth,
                    effectiveSupports4k,
                    effectiveSupportsDv);
            return Ok(new
            {
                is_catalog = true,
                item_id = itemId,
                key = mapped.Value.Key,
                release_id = responseReleaseId,
                status,
                recommended_media_source_id = recommendedMediaSourceId,
                recommended_release_id = recommendedReleaseId,
                // TOD ha elegido una versión pero Jellyfin aún no expone su
                // MediaSource (refresco en curso): Medusa debe esperar, no
                // reproducir la primera fuente compatible que encuentre.
                recommendation_pending = recommendedReleaseId is not null
                    && recommendedMediaSourceId is null,
                versions,
                media_source_versions = mediaSourceVersions
            });
        }
        catch (CatalogoProxyException ex)
        {
            _logger.LogWarning(ex, "Medusa proxy status failed");
            return StatusCode(
                503,
                new
                {
                    is_catalog = true,
                    item_id = itemId,
                    error = ProxyField(ex.Body, "error") ?? "proxy_unavailable",
                    message = ProxyField(ex.Body, "message")
                        ?? "No se pudo consultar el estado de la descarga.",
                    detail = ex.Message
                });
        }
    }

    /// <summary>
    /// Starts the on-demand download without streaming video.
    /// </summary>
    [HttpPost("Prepare/{itemId:guid}")]
    public async Task<ActionResult> Prepare(
        Guid itemId,
        [FromQuery] int? release,
        CancellationToken cancellationToken = default,
        [FromQuery] int? maxWidth = null,
        [FromQuery] bool? supports4k = null,
        [FromQuery] bool? supportsDv = null,
        [FromQuery] string? device = null)
    {
        var capabilities = DeviceCapabilities.Parse(device);
        var effectiveMaxWidth = maxWidth ?? capabilities?.MaxWidth;
        var effectiveSupports4k = supports4k ?? capabilities?.Supports4k;
        var effectiveSupportsDv = supportsDv ?? capabilities?.SupportsDv;

        var mapped = Map(itemId, release);
        if (mapped is null)
        {
            return Ok(new { is_catalog = false, item_id = itemId });
        }

        try
        {
            var item = _libraryManager.GetItemById(itemId);
            var runtime = item?.RunTimeTicks is long ticks && ticks > 0
                ? (int?)(ticks / TimeSpan.TicksPerSecond)
                : null;
            var prepared = await _proxy.PrepareAsync(
                mapped.Value.Key,
                mapped.Value.ReleaseId,
                runtime,
                effectiveMaxWidth,
                effectiveSupports4k,
                effectiveSupportsDv,
                cancellationToken,
                capabilities);
            var responseReleaseId = CatalogoProxyClient.ReadInt32(prepared, "release_id")
                ?? mapped.Value.ReleaseId;
            return StatusCode(
                202,
                new
                {
                    is_catalog = true,
                    item_id = itemId,
                    key = mapped.Value.Key,
                    release_id = responseReleaseId,
                    prepared
                });
        }
        catch (CatalogoProxyException ex)
        {
            _logger.LogWarning(ex, "Medusa proxy prepare failed");
            return StatusCode(
                503,
                new
                {
                    is_catalog = true,
                    item_id = itemId,
                    error = ProxyField(ex.Body, "error") ?? "proxy_unavailable",
                    message = ProxyField(ex.Body, "message")
                        ?? "No se pudo preparar la descarga.",
                    detail = ex.Message
                });
        }
    }

    /// <summary>
    /// Renews the playback lease for a catalog item.
    /// </summary>
    [HttpPost("Lease/{itemId:guid}")]
    public async Task<ActionResult> Lease(
        Guid itemId,
        CancellationToken cancellationToken)
    {
        var mapped = Map(itemId, null);
        if (mapped is null)
        {
            return Ok(new { is_catalog = false, item_id = itemId });
        }

        try
        {
            var session = Request.Headers["X-Emby-Device-Id"].FirstOrDefault()
                ?? HttpContext.TraceIdentifier;
            var leased = await _proxy.LeaseAsync(
                mapped.Value.Key, $"medusa:{session}", cancellationToken);
            return Ok(new
            {
                is_catalog = true,
                item_id = itemId,
                key = mapped.Value.Key,
                leased
            });
        }
        catch (CatalogoProxyException ex)
        {
            _logger.LogWarning(ex, "Medusa lease failed");
            return StatusCode(
                503,
                new
                {
                    is_catalog = true,
                    item_id = itemId,
                    error = ProxyField(ex.Body, "error") ?? "proxy_unavailable",
                    message = ProxyField(ex.Body, "message")
                        ?? "No se pudo preparar la descarga.",
                    detail = ex.Message
                });
        }
    }

    /// <summary>
    /// Releases the playback lease for a catalog item.
    /// </summary>
    [HttpDelete("Lease/{itemId:guid}")]
    public async Task<ActionResult> ReleaseLease(
        Guid itemId,
        CancellationToken cancellationToken)
    {
        var mapped = Map(itemId, null);
        if (mapped is null)
        {
            return Ok(new { is_catalog = false, item_id = itemId });
        }

        var session = Request.Headers["X-Emby-Device-Id"].FirstOrDefault()
            ?? HttpContext.TraceIdentifier;
        await _proxy.ReleaseLeaseAsync(
            mapped.Value.Key, $"medusa:{session}", cancellationToken);
        return Ok(new
        {
            is_catalog = true,
            item_id = itemId,
            key = mapped.Value.Key,
            released = true
        });
    }

    private static bool ReleaseIsAvailable(JsonElement status, int releaseId)
    {
        if (status.ValueKind != JsonValueKind.Object
            || !status.TryGetProperty("versions", out var versions)
            || versions.ValueKind != JsonValueKind.Array)
        {
            // Sin información de versiones se respeta el release solicitado.
            return true;
        }

        foreach (var version in versions.EnumerateArray())
        {
            if (version.ValueKind != JsonValueKind.Object
                || CatalogoProxyClient.ReadInt32(version, "release_id") != releaseId)
            {
                continue;
            }

            if (version.TryGetProperty("available", out var available)
                && available.ValueKind == JsonValueKind.True)
            {
                return true;
            }
        }

        return false;
    }

    private (string? RecommendedMediaSourceId, int? RecommendedReleaseId, List<object> Versions, List<object> MediaSourceVersions) NegotiateVersions(
        Guid itemId,
        int? requestedReleaseId,
        JsonElement status,
        int? maxWidth,
        bool? supports4k,
        bool? supportsDv)
    {
        var item = _libraryManager.GetItemById(itemId);
        IReadOnlyList<MediaSourceInfo> jellyfinSources;
        try
        {
            jellyfinSources = item?.GetMediaSources(false) ?? Array.Empty<MediaSourceInfo>();
        }
        catch
        {
            jellyfinSources = Array.Empty<MediaSourceInfo>();
        }

        var sourceByReleaseId = new Dictionary<int, MediaSourceInfo>();
        var mediaSourceVersions = new List<object>();
        var candidateSources = new List<(MediaSourceInfo Source, int? ReleaseId, bool Compatible, bool Is4k, bool IsDv)>();
        foreach (var ms in jellyfinSources)
        {
            var msRelId = ResolveSourceReleaseId(ms);
            if (msRelId is not null)
            {
                if (!sourceByReleaseId.ContainsKey(msRelId.Value))
                {
                    sourceByReleaseId[msRelId.Value] = ms;
                }
                // Medusa identifica la versión por MediaSource.Id, aunque
                // ApplyLocalPath ya haya reescrito Path a un fichero local.
                mediaSourceVersions.Add(new
                {
                    media_source_id = ms.Id,
                    release_id = msRelId.Value
                });
            }

            var nameLower = (ms.Name ?? string.Empty).ToLowerInvariant();
            var videoStream = ms.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            var is4k = nameLower.Contains("4k", StringComparison.Ordinal)
                || nameLower.Contains("uhd", StringComparison.Ordinal)
                || nameLower.Contains("2160", StringComparison.Ordinal)
                || (videoStream?.Width ?? 0) >= 3840;
            var isDv = nameLower.Contains("dolby", StringComparison.Ordinal)
                || nameLower.Contains("dovi", StringComparison.Ordinal)
                || videoStream?.VideoRangeType == VideoRangeType.DOVI;
            var compatible = !((supports4k == false || (maxWidth is > 0 and < 3840)) && is4k)
                && !(supportsDv == false && isDv);
            candidateSources.Add((ms, msRelId, compatible, is4k, isDv));
        }

        // selection.matched_release_id es la fuente principal cuando TOD ya
        // ha resuelto la negociación con las capacidades del dispositivo. El
        // status se reenvía sin tocar; aquí sólo se lee para recomendar.
        int? selectedReleaseId = null;
        string? selectionReason = null;
        if (status.ValueKind == JsonValueKind.Object
            && status.TryGetProperty("selection", out var selection)
            && selection.ValueKind == JsonValueKind.Object)
        {
            selectedReleaseId = CatalogoProxyClient.ReadInt32(selection, "matched_release_id");
            if (selection.TryGetProperty("reason", out var selReasonProp)
                && selReasonProp.ValueKind == JsonValueKind.String)
            {
                selectionReason = selReasonProp.GetString();
            }
        }
        var statusSource = status.ValueKind == JsonValueKind.Object
            && status.TryGetProperty("source", out var statusSourceProp)
            && statusSourceProp.ValueKind == JsonValueKind.String
                ? statusSourceProp.GetString()
                : null;
        var isReadyLibrarySource = requestedReleaseId is null
            && (string.Equals(statusSource, "library", StringComparison.OrdinalIgnoreCase)
                || string.Equals(statusSource, "local_seed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(selectionReason, "library", StringComparison.OrdinalIgnoreCase));
        var hasSelectedRelease = selectedReleaseId is not null;

        // Si el release pedido no está disponible (por ejemplo en cooldown),
        // no se ofrece como recomendado: se muestra el que TOD marca como
        // mejor alternativa para que Medusa lo ofrezca en la interfaz.
        int? todRecommendedRelease = selectedReleaseId;
        if (todRecommendedRelease is null)
        {
            todRecommendedRelease = requestedReleaseId is int requested
                && ReleaseIsAvailable(status, requested)
                    ? requestedReleaseId
                    : null;
            if (todRecommendedRelease is null
                && status.ValueKind == JsonValueKind.Object
                && status.TryGetProperty("recommended_release_id", out var recProp)
                && recProp.ValueKind == JsonValueKind.Number
                && recProp.TryGetInt32(out var recVal))
            {
                todRecommendedRelease = recVal;
            }
            todRecommendedRelease ??= requestedReleaseId;
        }

        string? recommendedMediaSourceId = null;
        if (todRecommendedRelease is not null && sourceByReleaseId.TryGetValue(todRecommendedRelease.Value, out var matchedMs))
        {
            recommendedMediaSourceId = matchedMs.Id;
        }

        var todVersions = new List<JsonElement>();
        if (status.ValueKind == JsonValueKind.Object
            && status.TryGetProperty("versions", out var verProp)
            && verProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in verProp.EnumerateArray())
            {
                if (v.ValueKind == JsonValueKind.Object)
                {
                    todVersions.Add(v);
                }
            }
        }

        // If TOD recommended a pack sibling release_id (e.g. 62523) while Jellyfin's merged .strm
        // carries the parent pack release_id (e.g. 62517), match by compatibility/label!
        if (recommendedMediaSourceId is null && candidateSources.Count > 0)
        {
            var recVersion = todRecommendedRelease is not null
                ? todVersions.FirstOrDefault(v =>
                    v.TryGetProperty("release_id", out var rProp)
                    && rProp.ValueKind == JsonValueKind.Number
                    && rProp.GetInt32() == todRecommendedRelease.Value)
                : default;
            var recLabel = recVersion.ValueKind == JsonValueKind.Object && recVersion.TryGetProperty("label", out var lblProp)
                ? lblProp.GetString()
                : null;

            var byLabel = !string.IsNullOrWhiteSpace(recLabel)
                ? candidateSources.FirstOrDefault(c =>
                    c.Compatible
                    && !string.IsNullOrWhiteSpace(c.Source.Name)
                    && c.Source.Name.Contains(recLabel, StringComparison.OrdinalIgnoreCase))
                : default;
            if (byLabel.Source is not null)
            {
                recommendedMediaSourceId = byLabel.Source.Id;
                todRecommendedRelease ??= byLabel.ReleaseId;
            }
            else if (isReadyLibrarySource)
            {
                // TOD ya resolvió a biblioteca/semilla local sin fijar release:
                // recomendar el .strm principal (sin ReleaseId) o ninguno, nunca
                // una variante de torrent frío.
                var mainSource = candidateSources.FirstOrDefault(c =>
                        c.ReleaseId is null
                        && !(c.Source.Path ?? string.Empty).Contains("prefer=local", StringComparison.OrdinalIgnoreCase)).Source
                    ?? candidateSources.FirstOrDefault(c => c.ReleaseId is null).Source;
                if (mainSource is not null)
                {
                    recommendedMediaSourceId = mainSource.Id;
                }
            }
            else if (!hasSelectedRelease)
            {
                // Sin selección de TOD se mantiene la heurística histórica,
                // priorizando fuentes ya disponibles antes de torrents fríos.
                var availableReleaseIds = new HashSet<int>();
                foreach (var v in todVersions)
                {
                    if (v.TryGetProperty("release_id", out var rProp)
                        && rProp.ValueKind == JsonValueKind.Number
                        && rProp.TryGetInt32(out var rVal)
                        && v.TryGetProperty("available", out var aProp)
                        && aProp.ValueKind == JsonValueKind.True)
                    {
                        availableReleaseIds.Add(rVal);
                    }
                }

                var compatibleCandidates = candidateSources.Where(c => c.Compatible).ToList();
                var preferredPool = availableReleaseIds.Count > 0
                    ? compatibleCandidates.Where(c => c.ReleaseId is int rId && availableReleaseIds.Contains(rId)).ToList()
                    : new List<(MediaSourceInfo Source, int? ReleaseId, bool Compatible, bool Is4k, bool IsDv)>();
                var pool = preferredPool.Count > 0 ? preferredPool : compatibleCandidates;
                var chosen = supports4k == true
                    ? (pool.FirstOrDefault(c => c.Is4k).Source
                        ?? pool.FirstOrDefault(c => c.ReleaseId is not null).Source
                        ?? pool.FirstOrDefault().Source
                        ?? compatibleCandidates.FirstOrDefault().Source)
                    : (pool.FirstOrDefault(c =>
                            c.ReleaseId is not null
                            && ((c.Source.Name ?? string.Empty).Contains("1080", StringComparison.OrdinalIgnoreCase)
                                || (c.Source.Name ?? string.Empty).Contains("fhd", StringComparison.OrdinalIgnoreCase))).Source
                        ?? pool.FirstOrDefault(c => c.ReleaseId is not null).Source
                        ?? pool.FirstOrDefault().Source
                        ?? compatibleCandidates.FirstOrDefault().Source);
                if (chosen is not null)
                {
                    recommendedMediaSourceId = chosen.Id;
                    if (todRecommendedRelease is null)
                    {
                        todRecommendedRelease = candidateSources.FirstOrDefault(c => c.Source.Id == chosen.Id).ReleaseId;
                    }
                }
            }
        }

        var merged = new List<object>();
        if (todVersions.Count > 0)
        {
            foreach (var v in todVersions)
            {
                var relId = v.TryGetProperty("release_id", out var rProp) && rProp.ValueKind == JsonValueKind.Number
                    ? rProp.GetInt32()
                    : (int?)null;
                var label = v.TryGetProperty("label", out var lProp) ? lProp.GetString() : null;
                var compatible = v.TryGetProperty("compatible", out var cProp) && cProp.ValueKind != JsonValueKind.False;
                var available = v.TryGetProperty("available", out var aProp) && aProp.ValueKind == JsonValueKind.True;
                var isDv = v.TryGetProperty("dolby_vision", out var dProp) && dProp.ValueKind == JsonValueKind.True;
                // Campo aditivo de TOD: ausente en respuestas antiguas.
                double? matchScore = v.TryGetProperty("match_score", out var scoreProp)
                    && scoreProp.ValueKind == JsonValueKind.Number
                    && scoreProp.TryGetDouble(out var score)
                        ? score
                        : null;
                MediaSourceInfo? msMatch = null;
                if (relId is not null && sourceByReleaseId.TryGetValue(relId.Value, out var exact))
                {
                    msMatch = exact;
                }
                else if (!string.IsNullOrWhiteSpace(label))
                {
                    msMatch = candidateSources
                        .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Source.Name)
                            && c.Source.Name.Contains(label, StringComparison.OrdinalIgnoreCase))
                        .Source;
                }

                var isRec = (recommendedMediaSourceId is not null && msMatch?.Id == recommendedMediaSourceId)
                    || (recommendedMediaSourceId is null && todRecommendedRelease is not null && relId == todRecommendedRelease);
                merged.Add(new
                {
                    media_source_id = msMatch?.Id,
                    release_id = relId,
                    label,
                    title = v.TryGetProperty("title", out var tProp) ? tProp.GetString() : null,
                    quality = v.TryGetProperty("quality", out var qProp) ? qProp.GetString() : null,
                    codec = v.TryGetProperty("codec", out var cdProp) ? cdProp.GetString() : null,
                    audio = v.TryGetProperty("audio", out var auProp) ? auProp.GetString() : null,
                    width = v.TryGetProperty("width", out var wProp) && wProp.ValueKind == JsonValueKind.Number ? wProp.GetInt32() : (int?)null,
                    height = v.TryGetProperty("height", out var hProp) && hProp.ValueKind == JsonValueKind.Number ? hProp.GetInt32() : (int?)null,
                    size_bytes = v.TryGetProperty("size_bytes", out var sProp) && sProp.ValueKind == JsonValueKind.Number ? sProp.GetInt64() : (long?)null,
                    dolby_vision = isDv,
                    available,
                    compatible,
                    match_score = matchScore,
                    recommended = isRec
                });
            }
        }
        else
        {
            foreach (var c in candidateSources)
            {
                merged.Add(new
                {
                    media_source_id = c.Source.Id,
                    release_id = c.ReleaseId,
                    label = c.Source.Name,
                    title = c.Source.Name,
                    quality = c.Is4k ? "4K" : "1080p",
                    codec = c.Source.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video)?.Codec,
                    audio = (string?)null,
                    width = c.Source.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video)?.Width,
                    height = c.Source.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video)?.Height,
                    size_bytes = c.Source.Size,
                    dolby_vision = c.IsDv,
                    available = true,
                    compatible = c.Compatible,
                    match_score = (double?)null,
                    recommended = recommendedMediaSourceId == c.Source.Id
                });
            }
        }

        return (recommendedMediaSourceId, todRecommendedRelease, merged, mediaSourceVersions);
    }

    /// <summary>
    /// Resolves the release of a Jellyfin media source. The cache populated by
    /// <see cref="CatalogoMediaSourceManager.ApplyLocalPath"/> wins because
    /// that rewrite removes <c>?release=</c> from <see cref="MediaSourceInfo.Path"/>.
    /// </summary>
    private int? ResolveSourceReleaseId(MediaSourceInfo source)
    {
        var remembered = CatalogoMediaSourceManager.ReleaseOf(source);
        if (remembered is not null)
        {
            return remembered;
        }

        var candidatePath = source.Path;
        if ((string.IsNullOrWhiteSpace(candidatePath)
                || (!candidatePath.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
                    && !candidatePath.Contains("?", StringComparison.Ordinal)))
            && Guid.TryParse(source.Id, out var sourceGuid))
        {
            candidatePath = _libraryManager.GetItemById(sourceGuid)?.Path ?? candidatePath;
        }

        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return null;
        }

        var (_, releaseId) = candidatePath.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
            ? StrmResolver.Parse(candidatePath)
            : StrmResolver.ParseUrl(candidatePath);
        if (releaseId is not null)
        {
            CatalogoMediaSourceManager.RememberRelease(source, releaseId);
        }
        return releaseId;
    }

    private Guid? CurrentUserId()
    {
        if (HttpContext is null)
        {
            return null;
        }

        var raw = User.FindFirst("Jellyfin-UserId")?.Value;
        return Guid.TryParse(raw, out var userId) ? userId : null;
    }

    private static List<Guid> CollectRecipientIds(RecommendationCreateInput body)
    {
        var recipients = new List<Guid>();
        if (body.ToUserId.HasValue)
        {
            recipients.Add(body.ToUserId.Value);
        }

        if (body.ToUserIds is not null)
        {
            recipients.AddRange(body.ToUserIds);
        }

        return recipients.Distinct().ToList();
    }

    private bool CanUserAccessItem(User user, BaseItem item)
    {
        if (!item.IsVisible(user))
        {
            return false;
        }

        if (user.HasPermission(PermissionKind.EnableAllFolders))
        {
            return true;
        }

        var collectionFolders = _libraryManager.GetCollectionFolders(item)?.ToList() ?? [];
        if (collectionFolders.Count == 0)
        {
            return true;
        }

        var enabledFolders = user.GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders);
        return collectionFolders.Any(folder => enabledFolders.Contains(folder.Id));
    }

    private bool IsItemWatchedOrStarted(User user, BaseItem item)
    {
        if (_userDataManager is null)
        {
            return false;
        }

        var userData = _userDataManager.GetUserDataDto(item, user);
        if (userData is null)
        {
            return false;
        }

        return userData.Played
            || userData.PlaybackPositionTicks > 0
            || userData.PlayCount > 0
            || (userData.PlayedPercentage ?? 0) > 0;
    }

    private static object RecommendationDto(
        RecommendationRecord record,
        string senderName,
        BaseItem? item) => new
    {
        id = record.Id,
        from_user_id = record.FromUserId,
        from_user_name = senderName,
        to_user_id = record.ToUserId,
        item_id = record.ItemId,
        item_name = item?.Name ?? string.Empty,
        item_type = item?.GetType().Name ?? string.Empty,
        production_year = item?.ProductionYear,
        note = string.IsNullOrWhiteSpace(record.Note) ? null : record.Note,
        status = record.Status,
        is_notified = !string.IsNullOrWhiteSpace(record.NotifiedAtUtc),
        notified_at_utc = record.NotifiedAtUtc,
        created_at_utc = record.CreatedAtUtc,
        updated_at_utc = record.UpdatedAtUtc,
        read_at_utc = record.ReadAtUtc
    };

    private static object TraktDto(TraktCredentials credentials) => new
    {
        configured = !string.IsNullOrWhiteSpace(credentials.AccessToken),
        access_token = credentials.AccessToken,
        refresh_token = credentials.RefreshToken,
        expires_in = credentials.ExpiresIn,
        created_at = credentials.CreatedAt,
        client_id = credentials.ClientId,
        client_secret = credentials.ClientSecret,
        username = string.IsNullOrWhiteSpace(credentials.Username)
            ? null
            : credentials.Username,
        revision = credentials.Revision,
        updated_at_utc = credentials.UpdatedAtUtc
    };

    private static string? ProxyField(string? body, string name)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(name, out var value))
            {
                return value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : value.ToString();
            }
        }
        catch (JsonException)
        {
            return null;
        }
        return null;
    }

    private (string Key, int? ReleaseId, bool PinnedExplicitly)? Map(Guid itemId, int? release)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item?.Path is null)
        {
            return null;
        }

        var (key, releaseId) = StrmResolver.Parse(item.Path);
        if (key is null)
        {
            return null;
        }

        // Un release viene de una selección manual: parámetro explícito del
        // cliente o un .strm de versión concreta. En ese caso no debe ser
        // sustituido por la recomendación automática de TOD mientras siga
        // siendo reproducible.
        return (key, release ?? releaseId, release.HasValue || releaseId is not null);
    }
    /// <summary>
    /// Returns incremental library changes tracked in memory since <paramref name="since"/>.
    /// </summary>
    [HttpGet("Library/Changes")]
    public ActionResult GetLibraryChanges(
        [FromQuery] long since = 0,
        [FromQuery(Name = "instance_id")] string? instanceId = null)
    {
        var snapshot = _changeTracker?.GetChangesSince(since, instanceId)
            ?? new LibraryChangesSnapshot(
                0,
                string.Empty,
                Reset: false,
                Truncated: false,
                Array.Empty<string>(),
                Array.Empty<string>());
        return Ok(new
        {
            revision = snapshot.Revision,
            instance_id = snapshot.InstanceId,
            reset = snapshot.Reset,
            truncated = snapshot.Truncated,
            upserted_ids = snapshot.UpsertedIds,
            removed_ids = snapshot.RemovedIds
        });
    }

    /// <summary>
    /// Resolves and refreshes newly written or removed .strm paths directly in
    /// <see cref="ILibraryManager"/> without triggering a full parent folder scan.
    /// </summary>
    [HttpPost("Library/Refresh")]
    public async Task<ActionResult> RefreshLibraryPaths([FromBody] LibraryRefreshInput? input)
    {
        var paths = (input?.Paths ?? Array.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(500)
            .ToList();
        if (paths.Count == 0)
        {
            return Ok(new
            {
                ok = true,
                refreshed = 0,
                created = 0,
                targeted = 0,
                deleted = 0,
                revision = _changeTracker?.CurrentRevision ?? 0
            });
        }

        var created = 0;
        var deleted = 0;
        var bumped = 0;
        var targetedItems = new List<BaseItem>();
        var seasonFileTargets = new List<(string FilePath, MediaBrowser.Controller.Entities.TV.Season Season)>();
        var seenIds = new HashSet<Guid>();
        var seenEpisodeFiles = new HashSet<string>(StringComparer.Ordinal);
        var seenDeletedIds = new HashSet<Guid>();
        var fallbackMonitorPaths = new List<string>();

        var targetDirs = new List<string>();
        var seenDirs = new HashSet<string>(StringComparer.Ordinal);
        var pathsByDir = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            _directoryService?.Invalidate(path);
            if (!System.IO.File.Exists(path) && !Directory.Exists(path))
            {
                var existingPathItem = _libraryManager.FindByPath(path, null);
                if (existingPathItem is not null
                    && existingPathItem is not CollectionFolder
                    && existingPathItem is not UserRootFolder
                    && seenDeletedIds.Add(existingPathItem.Id))
                {
                    try
                    {
                        _libraryManager.DeleteItem(
                            existingPathItem,
                            new DeleteOptions { DeleteFileLocation = false });
                        _changeTracker?.Record(existingPathItem, isDelete: true);
                        deleted++;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Direct file delete failed for {Path}", path);
                        fallbackMonitorPaths.Add(path);
                    }
                }
            }

            var parentDir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                _directoryService?.Invalidate(parentDir);
                if (seenDirs.Add(parentDir))
                {
                    targetDirs.Add(parentDir);
                }

                if (System.IO.File.Exists(path))
                {
                    if (!pathsByDir.TryGetValue(parentDir, out var dirFiles))
                    {
                        dirFiles = new List<string>();
                        pathsByDir[parentDir] = dirFiles;
                    }
                    dirFiles.Add(path);
                }
            }
        }

        foreach (var dir in targetDirs)
        {
            var existing = _libraryManager.FindByPath(dir, null);
            if (existing is not null
                && existing is not CollectionFolder
                && existing is not UserRootFolder)
            {
                if (!Directory.Exists(dir) && !System.IO.File.Exists(dir))
                {
                    if (seenDeletedIds.Add(existing.Id))
                    {
                        try
                        {
                            _libraryManager.DeleteItem(
                                existing,
                                new DeleteOptions { DeleteFileLocation = false });
                            _changeTracker?.Record(existing, isDelete: true);
                            deleted++;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Direct delete failed for {Path}", dir);
                            fallbackMonitorPaths.Add(dir);
                        }
                    }
                    continue;
                }

                // Cuando la carpeta Season ya existe, evitar ValidateChildren sobre los 20-30 archivos
                // hermanos (tardaba >45s y provocaba fallback/episodios huérfanos): refrescar solo los .strm recibidos.
                if (existing is MediaBrowser.Controller.Entities.TV.Season existingSeason
                    && _fileSystem is not null
                    && _directoryService is not null
                    && pathsByDir.TryGetValue(dir, out var episodeFiles)
                    && episodeFiles.Count > 0)
                {
                    foreach (var epFile in episodeFiles)
                    {
                        if (seenEpisodeFiles.Add(epFile))
                        {
                            seasonFileTargets.Add((epFile, existingSeason));
                        }
                    }
                    continue;
                }

                if (seenIds.Add(existing.Id))
                {
                    targetedItems.Add(existing);
                }
                continue;
            }

            if (!Directory.Exists(dir))
            {
                continue;
            }

            var (inserted, wasCreated) = TryResolveAndCreateDirectory(dir);
            if (inserted is not null)
            {
                if (wasCreated)
                {
                    created++;
                }
                if (seenIds.Add(inserted.Id))
                {
                    targetedItems.Add(inserted);
                }
            }
            else
            {
                fallbackMonitorPaths.Add(dir);
            }
        }

        foreach (var path in fallbackMonitorPaths)
        {
            _libraryMonitor?.ReportFileSystemChanged(path);
        }

        var targetedCount = targetedItems.Count;
        if (seasonFileTargets.Count > 0 && _fileSystem is not null && _directoryService is not null)
        {
            var epOptions = new MetadataRefreshOptions(_directoryService);
            var seasonsToMerge = new HashSet<MediaBrowser.Controller.Entities.TV.Season>();
            foreach (var (filePath, season) in seasonFileTargets)
            {
                var epItem = ResolveOrCreateEpisodeFile(filePath, season, out var epCreated);
                if (epItem is null)
                {
                    if (seenIds.Add(season.Id))
                    {
                        targetedItems.Add(season);
                        targetedCount++;
                    }
                    continue;
                }

                if (epCreated)
                {
                    created++;
                }

                if (seenIds.Add(epItem.Id))
                {
                    targetedItems.Add(epItem);
                    targetedCount++;
                }
                else
                {
                    targetedCount++;
                }

                try
                {
                    await epItem.RefreshMetadata(epOptions, CancellationToken.None)
                        .ConfigureAwait(false);
                    _changeTracker?.Record(epItem, isDelete: false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Targeted episode refresh failed for {Path}", filePath);
                }

                if (HasEpisodeSiblingFiles(filePath))
                {
                    seasonsToMerge.Add(season);
                }
            }

            foreach (var season in seasonsToMerge)
            {
                ScheduleBackgroundSeasonMerge(season);
            }
        }

        if (targetedItems.Count > 0 && _directoryService is not null)
        {
            var options = new MetadataRefreshOptions(_directoryService);
            foreach (var item in targetedItems)
            {
                if (item is MediaBrowser.Controller.Entities.TV.Episode)
                {
                    // Ya se refrescó arriba de forma puntual sin pasar por ValidateChildren.
                    continue;
                }

                try
                {
                    if (item is Folder folder)
                    {
                        await folder.ValidateChildren(
                            new Progress<double>(),
                            options,
                            recursive: false,
                            allowRemoveRoot: false,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        await item.RefreshMetadata(options, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    _changeTracker?.Record(item, isDelete: false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Targeted refresh failed for {Path}", item.Path);
                }
            }
        }

        if (input?.AddedAt is { } addedAt)
        {
            bumped = await BumpAddedDateCreatedIfNeededAsync(
                paths,
                targetedItems,
                _libraryManager,
                _changeTracker,
                addedAt,
                static (target, updateType, ct) => target.UpdateToRepositoryAsync(updateType, ct),
                _logger).ConfigureAwait(false);
        }

        return Ok(new
        {
            ok = true,
            refreshed = paths.Count,
            created,
            targeted = targetedCount,
            deleted,
            bumped,
            revision = _changeTracker?.CurrentRevision ?? 0
        });
    }

    /// <summary>
    /// Lanza el escaneo bajo demanda de segmentos multimedia (Intro/Outro/Recap/Preview)
    /// para un único ítem en el servidor, sin requerir permisos de administrador.
    /// Los marcadores extraídos se guardan en Jellyfin para todos los usuarios.
    /// </summary>
    [HttpPost("Segments/{itemId}/Scan")]
    public async Task<ActionResult> ScanSegments(
        Guid itemId,
        CancellationToken cancellationToken)
    {
        if (itemId == Guid.Empty)
        {
            return BadRequest(new { error = "invalid_item_id", message = "El itemId no es válido." });
        }

        if (_segmentScan is null)
        {
            return StatusCode(503, new { error = "unavailable", message = "El servicio de escaneo de segmentos no está registrado." });
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return NotFound(new { error = "not_found", message = "Ítem no encontrado." });
        }

        if (_userManager is not null && CurrentUserId() is { } userId)
        {
            var user = _userManager.GetUserById(userId);
            if (user is not null && !CanUserAccessItem(user, item))
            {
                return NotFound(new { error = "not_found", message = "Ítem no encontrado." });
            }
        }

        var result = await _segmentScan.RequestScanForItemAsync(item, cancellationToken).ConfigureAwait(false);
        var payload = new
        {
            item_id = itemId,
            status = result.StatusKey,
            triggered = result.Triggered,
            count = result.Count,
            has_intro = result.HasIntro,
            has_outro = result.HasOutro
        };

        return result.Triggered ? Accepted(payload) : Ok(payload);
    }

    private BaseItem? ResolveOrCreateEpisodeFile(
        string filePath,
        MediaBrowser.Controller.Entities.TV.Season season,
        out bool created)
    {
        created = false;
        var existing = _libraryManager.FindByPath(filePath, null);
        if (existing is not null)
        {
            return existing;
        }

        if (_fileSystem is null || _directoryService is null)
        {
            return null;
        }

        var fsEntry = _fileSystem.GetFileInfo(filePath);
        if (!fsEntry.Exists)
        {
            return null;
        }

        var collectionType = _libraryManager.GetContentType(season);
        var resolved = _libraryManager.ResolvePath(
            fsEntry,
            season,
            _directoryService,
            collectionType);
        if (resolved is null)
        {
            return null;
        }

        if (resolved is MediaBrowser.Controller.Entities.TV.Episode ep)
        {
            if (ep.SeasonId == Guid.Empty)
            {
                ep.SeasonId = season.Id;
            }
            if (ep.SeriesId == Guid.Empty && season.SeriesId != Guid.Empty)
            {
                ep.SeriesId = season.SeriesId;
            }
        }

        if (_libraryManager.GetItemById(resolved.Id) is null)
        {
            _libraryManager.CreateItem(resolved, season);
            created = true;
        }

        return resolved;
    }

    private static bool HasEpisodeSiblingFiles(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return false;
        }

        var name = Path.GetFileNameWithoutExtension(filePath);
        var split = name.IndexOf(" - ", StringComparison.Ordinal);
        var prefix = split > 0 ? name[..split] : name;
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return false;
        }

        var count = 0;
        foreach (var candidate in Directory.EnumerateFiles(dir, "*.strm"))
        {
            var candidateName = Path.GetFileNameWithoutExtension(candidate);
            if (candidateName.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || candidateName.StartsWith(prefix + " - ", StringComparison.OrdinalIgnoreCase))
            {
                count++;
                if (count > 1)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void ScheduleBackgroundSeasonMerge(MediaBrowser.Controller.Entities.TV.Season season)
    {
        if (_directoryService is null)
        {
            return;
        }

        var version = _seasonMergeVersions.AddOrUpdate(season.Id, 1, static (_, current) => current + 1);
        var directoryService = _directoryService;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                if (!_seasonMergeVersions.TryGetValue(season.Id, out var latest) || latest != version)
                {
                    return;
                }

                var options = new MetadataRefreshOptions(directoryService);
                await season.ValidateChildren(
                    new Progress<double>(),
                    options,
                    recursive: false,
                    allowRemoveRoot: false,
                    CancellationToken.None).ConfigureAwait(false);
                _changeTracker?.Record(season, isDelete: false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Background season merge failed for {Path}", season.Path);
            }
        });
    }

    /// <summary>
    /// Eleva <see cref="BaseItem.DateCreated"/> cuando el usuario añade explícitamente un título
    /// que tenía un artefacto o carpeta previa más antigua, conservando el mismo Id.
    /// </summary>
    public static async Task<int> BumpAddedDateCreatedIfNeededAsync(
        IReadOnlyList<string> paths,
        IReadOnlyList<BaseItem> targetedItems,
        ILibraryManager libraryManager,
        LibraryChangeTracker? changeTracker,
        DateTimeOffset addedAt,
        Func<BaseItem, ItemUpdateType, CancellationToken, Task> persistItem,
        ILogger logger)
    {
        var addedUtc = addedAt.ToUniversalTime().UtcDateTime;
        var candidates = new List<BaseItem>();
        var seenIds = new HashSet<Guid>();

        void AddCandidate(BaseItem? candidate)
        {
            if (candidate is null
                || candidate is CollectionFolder
                || candidate is UserRootFolder
                || candidate.Id == Guid.Empty
                || !seenIds.Add(candidate.Id))
            {
                return;
            }
            candidates.Add(candidate);
        }

        foreach (var path in paths)
        {
            var resolved = libraryManager.FindByPath(path, null);
            AddCandidate(resolved);
            if (resolved is MediaBrowser.Controller.Entities.TV.Episode episode && episode.Series is not null)
            {
                AddCandidate(episode.Series);
            }
        }

        foreach (var item in targetedItems)
        {
            AddCandidate(item);
            if (item is Folder folder
                && item is not MediaBrowser.Controller.Entities.TV.Series
                && item is not MediaBrowser.Controller.Entities.TV.Season)
            {
                foreach (var child in folder.Children)
                {
                    AddCandidate(child);
                }
            }
            if (item is MediaBrowser.Controller.Entities.TV.Episode episode && episode.Series is not null)
            {
                AddCandidate(episode.Series);
            }
        }

        var bumped = 0;
        foreach (var target in candidates)
        {
            if (target.DateCreated >= addedUtc)
            {
                continue;
            }

            try
            {
                target.DateCreated = addedUtc;
                await persistItem(target, ItemUpdateType.MetadataEdit, CancellationToken.None)
                    .ConfigureAwait(false);
                changeTracker?.Record(target, isDelete: false);
                bumped++;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "DateCreated bump failed for {Id} ({Path})", target.Id, target.Path);
            }
        }

        return bumped;
    }

    private (BaseItem? Item, bool Created) TryResolveAndCreateDirectory(string dir)
    {
        if (_fileSystem is null || _directoryService is null)
        {
            return (null, false);
        }

        // Sube hasta encontrar el padre existente en Jellyfin (ej. /mnt/catalogo/movies
        // para películas, o /mnt/catalogo/series para una serie nueva + Season 01).
        var chain = new Stack<string>();
        var cursor = dir;
        Folder? parent = null;
        while (!string.IsNullOrWhiteSpace(cursor))
        {
            var parentPath = Path.GetDirectoryName(cursor);
            if (string.IsNullOrWhiteSpace(parentPath) || string.Equals(parentPath, cursor, StringComparison.Ordinal))
            {
                break;
            }

            chain.Push(cursor);
            var candidate = _libraryManager.FindByPath(parentPath, true) as Folder;
            if (candidate is not null)
            {
                parent = candidate;
                break;
            }

            cursor = parentPath;
        }

        if (parent is null || chain.Count == 0)
        {
            return (null, false);
        }

        BaseItem? lastResolved = null;
        var anyCreated = false;
        var currentParent = parent;
        while (chain.Count > 0)
        {
            var currentDir = chain.Pop();
            var existing = _libraryManager.FindByPath(currentDir, null);
            if (existing is not null)
            {
                lastResolved = existing;
                if (existing is Folder f)
                {
                    currentParent = f;
                }
                continue;
            }

            var fsEntry = _fileSystem.GetDirectoryInfo(currentDir);
            if (!fsEntry.Exists)
            {
                return (null, false);
            }

            var collectionType = _libraryManager.GetContentType(currentParent);
            var resolved = _libraryManager.ResolvePath(
                fsEntry,
                currentParent,
                _directoryService,
                collectionType);
            if (resolved is null)
            {
                return (null, false);
            }

            if (_libraryManager.GetItemById(resolved.Id) is null)
            {
                _libraryManager.CreateItem(resolved, currentParent);
                anyCreated = true;
            }

            lastResolved = resolved;
            if (resolved is Folder resolvedFolder)
            {
                currentParent = resolvedFolder;
            }
        }

        return (lastResolved, anyCreated);
    }
}

/// <summary>
/// Cuerpo aceptado por POST /Medusa/Library/Refresh.
/// </summary>
public sealed class LibraryRefreshInput
{
    [JsonPropertyName("paths")]
    public IReadOnlyList<string>? Paths { get; set; }

    [JsonPropertyName("added_at")]
    public DateTimeOffset? AddedAt { get; set; }
}

/// <summary>
/// Cuerpo snake_case aceptado por PUT /Medusa/Trakt/Credentials.
/// </summary>
public sealed class TraktCredentialsInput
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = string.Empty;

    [JsonPropertyName("refresh_token")]
    public string RefreshToken { get; set; } = string.Empty;

    [JsonPropertyName("expires_in")]
    public long ExpiresIn { get; set; }

    [JsonPropertyName("created_at")]
    public long CreatedAt { get; set; }

    [JsonPropertyName("client_id")]
    public string ClientId { get; set; } = string.Empty;

    [JsonPropertyName("client_secret")]
    public string ClientSecret { get; set; } = string.Empty;

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("base_revision")]
    public int? BaseRevision { get; set; }
}

/// <summary>
/// Cuerpo snake_case aceptado por POST /Medusa/Recommendations.
/// Admite destinatario único (to_user_id) o múltiple (to_user_ids).
/// </summary>
public sealed class RecommendationCreateInput
{
    [JsonPropertyName("to_user_id")]
    public Guid? ToUserId { get; set; }

    [JsonPropertyName("to_user_ids")]
    public IReadOnlyList<Guid>? ToUserIds { get; set; }

    [JsonPropertyName("item_id")]
    public Guid? ItemId { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }
}

/// <summary>
/// Cuerpo snake_case aceptado por POST /Medusa/Recommendations/Notified.
/// </summary>
public sealed class RecommendationIdsInput
{
    [JsonPropertyName("ids")]
    public IReadOnlyList<Guid>? Ids { get; set; }
}
