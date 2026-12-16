using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Catalogo.Services;

/// <summary>
/// Estados posibles de una recomendación directa entre usuarios.
/// </summary>
public static class RecommendationStatus
{
    public const string Unread = "unread";
    public const string Seen = "seen";
}

/// <summary>
/// Registro persistido de una recomendación directa de un usuario a otro sobre
/// un ítem existente de Jellyfin.
/// </summary>
public sealed class RecommendationRecord
{
    public Guid Id { get; set; }

    public Guid FromUserId { get; set; }

    public Guid ToUserId { get; set; }

    public Guid ItemId { get; set; }

    public string Note { get; set; } = string.Empty;

    public string Status { get; set; } = RecommendationStatus.Unread;

    public string CreatedAtUtc { get; set; } = string.Empty;

    public string UpdatedAtUtc { get; set; } = string.Empty;

    public string? ReadAtUtc { get; set; }

    public string? NotifiedAtUtc { get; set; }

    /// <summary>
    /// Crea una copia independiente para no exponer referencias mutables.
    /// </summary>
    public RecommendationRecord Clone() => new()
    {
        Id = Id,
        FromUserId = FromUserId,
        ToUserId = ToUserId,
        ItemId = ItemId,
        Note = Note,
        Status = Status,
        CreatedAtUtc = CreatedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc,
        ReadAtUtc = ReadAtUtc,
        NotifiedAtUtc = NotifiedAtUtc
    };
}

/// <summary>
/// Almacén JSON de recomendaciones directas entre usuarios. Acceso serializado
/// mediante semáforo y escritura atómica, siguiendo el mismo patrón que
/// <see cref="MedusaDataStore"/>.
/// </summary>
public sealed class RecommendationStore
{
    public const int MaxNoteLength = 280;
    public const int MaxInboxItemsPerUser = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _dataFilePath;
    private readonly ILogger<RecommendationStore>? _logger;
    private List<RecommendationRecord>? _records;

    /// <summary>
    /// Initializes a new instance of the <see cref="RecommendationStore"/> class.
    /// </summary>
    /// <param name="dataFilePath">Ruta opcional para pruebas.</param>
    /// <param name="logger">Logger opcional.</param>
    public RecommendationStore(
        string? dataFilePath = null,
        ILogger<RecommendationStore>? logger = null)
    {
        _dataFilePath = !string.IsNullOrWhiteSpace(dataFilePath)
            ? dataFilePath
            : Path.Combine(
                Plugin.Instance!.PluginConfigurationsDirectory,
                "medusa-recommendations.json");
        _logger = logger;
    }

    /// <summary>
    /// Crea o actualiza recomendaciones de un remitente hacia uno o varios
    /// destinatarios para el mismo ítem. Si ya existe una recomendación del
    /// mismo remitente al mismo destinatario para ese ítem, actualiza la nota,
    /// refresca la fecha y la vuelve a marcar como no leída.
    /// </summary>
    public async Task<IReadOnlyList<RecommendationRecord>> UpsertBatchAsync(
        Guid fromUserId,
        IEnumerable<Guid> toUserIds,
        Guid itemId,
        string? note)
    {
        var normalizedNote = NormalizeNote(note);
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var distinctRecipients = toUserIds
            .Where(id => id != Guid.Empty && id != fromUserId)
            .Distinct()
            .ToList();

        if (distinctRecipients.Count == 0)
        {
            return Array.Empty<RecommendationRecord>();
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var records = await LoadAsync().ConfigureAwait(false);
            var results = new List<RecommendationRecord>(distinctRecipients.Count);

            foreach (var toUserId in distinctRecipients)
            {
                var existing = records.FirstOrDefault(r =>
                    r.FromUserId == fromUserId
                    && r.ToUserId == toUserId
                    && r.ItemId == itemId);

                if (existing is not null)
                {
                    existing.Note = normalizedNote;
                    existing.Status = RecommendationStatus.Unread;
                    existing.CreatedAtUtc = now;
                    existing.UpdatedAtUtc = now;
                    existing.ReadAtUtc = null;
                    existing.NotifiedAtUtc = null;
                    results.Add(existing.Clone());
                }
                else
                {
                    var created = new RecommendationRecord
                    {
                        Id = Guid.NewGuid(),
                        FromUserId = fromUserId,
                        ToUserId = toUserId,
                        ItemId = itemId,
                        Note = normalizedNote,
                        Status = RecommendationStatus.Unread,
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now,
                        ReadAtUtc = null
                    };
                    records.Add(created);
                    TrimRecipientInbox(records, toUserId);
                    results.Add(created.Clone());
                }
            }

            await SaveAsync(records).ConfigureAwait(false);
            return results;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Devuelve la bandeja de entrada de un usuario ordenada de más reciente a
    /// más antigua.
    /// </summary>
    public async Task<IReadOnlyList<RecommendationRecord>> GetInboxAsync(Guid toUserId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var records = await LoadAsync().ConfigureAwait(false);
            return records
                .Where(r => r.ToUserId == toUserId)
                .OrderByDescending(r => r.CreatedAtUtc, StringComparer.Ordinal)
                .Select(r => r.Clone())
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Marca una recomendación como leída si pertenece al usuario indicado.
    /// </summary>
    public async Task<(bool Found, bool Forbidden, RecommendationRecord? Record)> MarkReadAsync(
        Guid id,
        Guid userId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var records = await LoadAsync().ConfigureAwait(false);
            var record = records.FirstOrDefault(r => r.Id == id);
            if (record is null)
            {
                return (false, false, null);
            }

            if (record.ToUserId != userId)
            {
                return (true, true, null);
            }

            if (!string.Equals(record.Status, RecommendationStatus.Seen, StringComparison.Ordinal))
            {
                var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                record.Status = RecommendationStatus.Seen;
                record.ReadAtUtc = now;
                record.UpdatedAtUtc = now;
                await SaveAsync(records).ConfigureAwait(false);
            }

            return (true, false, record.Clone());
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Marca como notificadas las recomendaciones indicadas que pertenezcan al
    /// destinatario. Si alguna ya estaba notificada, mantiene su marca original.
    /// </summary>
    public async Task<int> MarkNotifiedAsync(IEnumerable<Guid> ids, Guid userId)
    {
        var targetIds = ids.Where(id => id != Guid.Empty).ToHashSet();
        if (targetIds.Count == 0)
        {
            return 0;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var records = await LoadAsync().ConfigureAwait(false);
            var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            var updated = 0;

            foreach (var record in records)
            {
                if (record.ToUserId == userId
                    && targetIds.Contains(record.Id)
                    && string.IsNullOrWhiteSpace(record.NotifiedAtUtc))
                {
                    record.NotifiedAtUtc = now;
                    record.UpdatedAtUtc = now;
                    updated++;
                }
            }

            if (updated > 0)
            {
                await SaveAsync(records).ConfigureAwait(false);
            }

            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Elimina una recomendación si el usuario es su destinatario o su remitente.
    /// </summary>
    public async Task<(bool Found, bool Forbidden)> DeleteAsync(Guid id, Guid userId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var records = await LoadAsync().ConfigureAwait(false);
            var index = records.FindIndex(r => r.Id == id);
            if (index < 0)
            {
                return (false, false);
            }

            var record = records[index];
            if (record.ToUserId != userId && record.FromUserId != userId)
            {
                return (true, true);
            }

            records.RemoveAt(index);
            await SaveAsync(records).ConfigureAwait(false);
            return (true, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static string NormalizeNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            return string.Empty;
        }

        var trimmed = note.Trim();
        return trimmed.Length <= MaxNoteLength
            ? trimmed
            : trimmed[..MaxNoteLength];
    }

    private static void TrimRecipientInbox(List<RecommendationRecord> records, Guid toUserId)
    {
        var inbox = records
            .Where(r => r.ToUserId == toUserId)
            .OrderByDescending(r => r.CreatedAtUtc, StringComparer.Ordinal)
            .ToList();

        if (inbox.Count <= MaxInboxItemsPerUser)
        {
            return;
        }

        var toRemove = inbox.Skip(MaxInboxItemsPerUser).Select(r => r.Id).ToHashSet();
        records.RemoveAll(r => toRemove.Contains(r.Id));
    }

    private async Task<List<RecommendationRecord>> LoadAsync()
    {
        if (_records is not null)
        {
            return _records;
        }

        var empty = new List<RecommendationRecord>();
        try
        {
            if (File.Exists(_dataFilePath))
            {
                var json = await File.ReadAllTextAsync(_dataFilePath).ConfigureAwait(false);
                var document = JsonSerializer.Deserialize<StoreDocument>(json, JsonOptions);
                if (document?.Recommendations is not null)
                {
                    foreach (var record in document.Recommendations)
                    {
                        if (record is not null && record.Id != Guid.Empty && record.ItemId != Guid.Empty)
                        {
                            empty.Add(record);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger?.LogWarning(ex, "Medusa recommendations file could not be read; starting empty: {Path}", _dataFilePath);
        }

        _records = empty;
        return empty;
    }

    private async Task SaveAsync(List<RecommendationRecord> records)
    {
        var directory = Path.GetDirectoryName(_dataFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = _dataFilePath + ".tmp";
        var json = JsonSerializer.Serialize(
            new StoreDocument { Recommendations = records }, JsonOptions);
        await File.WriteAllTextAsync(temporary, json).ConfigureAwait(false);
        File.Move(temporary, _dataFilePath, overwrite: true);
    }

    private sealed class StoreDocument
    {
        public List<RecommendationRecord>? Recommendations { get; set; }
    }
}
