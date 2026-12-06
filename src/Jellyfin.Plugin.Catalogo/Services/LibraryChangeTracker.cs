using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.Catalogo.Services;

/// <summary>
/// Tracks library additions, updates and removals in memory so Medusa clients
/// can detect changes with a zero-DB-cost revision check.
/// </summary>
public sealed class LibraryChangeTracker : IHostedService, IDisposable
{
    private const int MaxHistory = 1024;

    private readonly ILibraryManager _libraryManager;
    private readonly object _gate = new();
    private readonly List<ChangeEntry> _history = new();
    private long _revision;
    private long _oldestKeptRevision = 1;
    private bool _subscribed;

    public LibraryChangeTracker(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    public string InstanceId { get; } = Guid.NewGuid().ToString("N");

    public long CurrentRevision
    {
        get
        {
            lock (_gate)
            {
                return _revision;
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_subscribed)
        {
            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemUpdated += OnItemUpdated;
            _libraryManager.ItemRemoved += OnItemRemoved;
            _subscribed = true;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Unsubscribe();
        return Task.CompletedTask;
    }

    public void Dispose() => Unsubscribe();

    private void Unsubscribe()
    {
        if (!_subscribed)
        {
            return;
        }

        _libraryManager.ItemAdded -= OnItemAdded;
        _libraryManager.ItemUpdated -= OnItemUpdated;
        _libraryManager.ItemRemoved -= OnItemRemoved;
        _subscribed = false;
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs args)
        => Record(args.Item, isDelete: false);

    private void OnItemUpdated(object? sender, ItemChangeEventArgs args)
    {
        if (args.UpdateReason == ItemUpdateType.None)
        {
            return;
        }

        Record(args.Item, isDelete: false);
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs args)
        => Record(args.Item, isDelete: true);

    public void Record(BaseItem? item, bool isDelete)
    {
        if (item is null || item.Id == Guid.Empty)
        {
            return;
        }

        if (item is not (Movie or Series or Episode or BoxSet))
        {
            return;
        }

        lock (_gate)
        {
            _revision++;
            _history.Add(new ChangeEntry(_revision, item.Id, isDelete));
            if (_history.Count > MaxHistory)
            {
                var overflow = _history.Count - MaxHistory;
                _history.RemoveRange(0, overflow);
                _oldestKeptRevision = _history[0].Revision;
            }
        }
    }

    public LibraryChangesSnapshot GetChangesSince(long sinceRevision, string? clientInstanceId)
    {
        lock (_gate)
        {
            if ((!string.IsNullOrWhiteSpace(clientInstanceId)
                    && !string.Equals(clientInstanceId, InstanceId, StringComparison.Ordinal))
                || sinceRevision > _revision)
            {
                return new LibraryChangesSnapshot(
                    _revision,
                    InstanceId,
                    Reset: true,
                    Truncated: false,
                    Array.Empty<string>(),
                    Array.Empty<string>());
            }

            if (sinceRevision == _revision)
            {
                return new LibraryChangesSnapshot(
                    _revision,
                    InstanceId,
                    Reset: false,
                    Truncated: false,
                    Array.Empty<string>(),
                    Array.Empty<string>());
            }

            var truncated = _history.Count > 0 && sinceRevision < _oldestKeptRevision - 1;
            var latestActionById = new Dictionary<Guid, bool>();
            var orderedIds = new List<Guid>();
            foreach (var entry in _history)
            {
                if (entry.Revision <= sinceRevision)
                {
                    continue;
                }

                if (!latestActionById.ContainsKey(entry.ItemId))
                {
                    orderedIds.Add(entry.ItemId);
                }

                latestActionById[entry.ItemId] = entry.IsDelete;
            }

            var upserted = new List<string>();
            var removed = new List<string>();
            foreach (var id in orderedIds)
            {
                var hex = id.ToString("N");
                if (latestActionById[id])
                {
                    removed.Add(hex);
                }
                else
                {
                    upserted.Add(hex);
                }
            }

            return new LibraryChangesSnapshot(
                _revision,
                InstanceId,
                Reset: false,
                Truncated: truncated,
                upserted,
                removed);
        }
    }

    private readonly record struct ChangeEntry(long Revision, Guid ItemId, bool IsDelete);
}

public sealed record LibraryChangesSnapshot(
    long Revision,
    string InstanceId,
    bool Reset,
    bool Truncated,
    IReadOnlyList<string> UpsertedIds,
    IReadOnlyList<string> RemovedIds);
