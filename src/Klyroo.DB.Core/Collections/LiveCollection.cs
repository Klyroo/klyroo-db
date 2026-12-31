using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

namespace Klyroo.DB;

/// <summary>
/// A typed set of rows with a key, kept in sync with a server or local to the app. It is also a query: use it in a <c>from</c> clause, or call
/// <see cref="LiveQuery{T}.Observe"/>. Writes show at once and are rolled back if the server refuses them. Every member can be called from any thread.
/// </summary>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public sealed class LiveCollection<T, TKey> : LiveQuery<T>, IEngineCollection<T> where TKey : notnull
{
    /// <summary>A row as the server last gave it.</summary>
    private sealed class Entry(T value, Position position)
    {
        public T Value { get; set; } = value;

        public Position Position { get; } = position;

        /// <summary>The clock of the last write that did not come from a snapshot: a snapshot requested earlier does not know it.</summary>
        public long WrittenAt { get; set; }

        /// <summary>The clock of the last change pushed by the source.</summary>
        public long PushedAt { get; set; }
    }

    private readonly CollectionOptions<T, TKey> _options;
    private readonly CollectionSource<T, TKey>? _source;
    private readonly IEqualityComparer<T> _comparer;
    private readonly StoredCursor? _storedCursor;

    // What the server has, what the app has written since, and what the two give.
    private readonly Dictionary<TKey, Entry> _synced = [];
    private readonly Dictionary<TKey, long> _deleted = [];
    private readonly Dictionary<TKey, List<LiveMutation<T, TKey>>> _pending = [];
    private readonly Dictionary<TKey, Row<T>> _visible = [];

    private readonly HashSet<TKey> _dirty = [];
    private readonly HashSet<TKey> _unsaved = [];

    // How far the server rows go, for a source that asks for changes. It moves in the same step as the rows.
    private CursorPoint _cursor;
    private string? _firstCursor;
    private bool _cursorIsUnsaved;

    /// <summary>Ends with the first load. After a failure it keeps the error, for who asks later, until another load starts or succeeds.</summary>
    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _run;
    private CollectionSync<T, TKey>? _sync;
    private ITimer? _idle;
    private int _observers;
    private bool _hydrated;

    internal LiveCollection(LiveDb db, CollectionOptions<T, TKey> options) : base(db)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(options.SchemaVersion);
        _options = options;
        _comparer = options.Comparer ?? EqualityComparer<T>.Default;
        _source = options.CreateSource();
        _storedCursor = IsDurable ? new(options is DeltaCollectionOptions<T, TKey>, options.SchemaVersion) : null;
        Sources = [this];
        if (_source is null && !IsDurable)
        {
            Status = LiveStatus.Ready;
            _ready.SetResult();
        }
    }

    /// <inheritdoc/>
    public string Name => _options.Name;

    /// <inheritdoc/>
    public LiveStatus Status { get; private set; }

    /// <inheritdoc/>
    public Exception? Error { get; private set; }

    /// <inheritdoc/>
    public DateTimeOffset? LastSyncedAt { get; private set; }

    /// <inheritdoc/>
    public int Count => Db.Locked(() => _visible.Count);

    /// <summary>The row with a key, optimistic changes included.</summary>
    /// <param name="key">The key.</param>
    /// <exception cref="KeyNotFoundException">There is no such row.</exception>
    public T this[TKey key] => TryGet(key, out var row) ? row : throw NotFound(key);

    internal override IReadOnlyList<IEngineInput> Sources { get; }

    internal CursorPoint Cursor => Db.Locked(() => _cursor);

    private bool IsDurable => _options.PersistWith is not null && Db.Options.Storage is not null;

    bool IEngineCollection.IsDurable => IsDurable;

    bool IEngineCollection.ResolvesConflicts => _options.OnConflict is not null;

    bool IEngineCollection.HasVersionTags => _options.VersionTag is not null;

    bool IEngineCollection.DiscardsUnreadableWrites => _options.SchemaMismatchPolicy == StoredSchemaMismatchPolicy.DiscardRowsAndWrites;

    Task IEngineInput.Ready => Db.Locked(() => _ready.Task);

    /// <summary>Finds a row by its key, optimistic changes included.</summary>
    /// <param name="key">The key.</param>
    /// <param name="row">The row.</param>
    /// <returns>Whether the row exists.</returns>
    public bool TryGet(TKey key, [MaybeNullWhen(false)] out T row)
    {
        var found = Db.Locked(() => _visible.GetValueOrDefault(key));
        row = found is null ? default : found.Value;
        return found is not null;
    }

    /// <summary>Whether a row exists, optimistic changes included.</summary>
    /// <param name="key">The key.</param>
    /// <returns>Whether the row exists.</returns>
    public bool Contains(TKey key) => Db.Locked(() => _visible.ContainsKey(key));

    /// <summary>Whether the row has a change that the server has not accepted yet.</summary>
    /// <param name="key">The key.</param>
    /// <returns>Whether a write of the row is waiting.</returns>
    public bool IsPending(TKey key) => Db.Locked(() => _pending.ContainsKey(key));

    /// <summary>
    /// The writes that the server refused because somebody else changed the row, and that wait for the user, oldest first.
    /// <see cref="LiveDb.PendingTransactionsChanged"/> is raised when the list changes.
    /// </summary>
    public IReadOnlyList<LiveConflict<T, TKey>> Conflicts => Db.Locked(() => (IReadOnlyList<LiveConflict<T, TKey>>)
        [.. _pending.Values.SelectMany(m => m).Where(m => m.IsConflicted).OrderBy(m => m.WrittenAt).Select(m => m.Conflict!)]);

    /// <summary>Adds a row. It is visible at once.</summary>
    /// <param name="row">The row.</param>
    /// <param name="transaction">An open transaction to add the write to. Without one, the write is sent on its own.</param>
    /// <returns>The transaction of the write.</returns>
    /// <exception cref="InvalidOperationException">A row has the same key, or the collection has no <c>OnInsert</c>.</exception>
    public LiveTransaction Insert(T row, LiveTransaction? transaction = null) => InsertRange([row], transaction);

    /// <summary>Adds rows, in one transaction.</summary>
    /// <param name="rows">The rows.</param>
    /// <param name="transaction">An open transaction to add the writes to.</param>
    /// <returns>The transaction of the writes.</returns>
    /// <exception cref="InvalidOperationException">Two rows have the same key, or the collection has no <c>OnInsert</c>. Nothing is added.</exception>
    public LiveTransaction InsertRange(IEnumerable<T> rows, LiveTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var added = new Dictionary<TKey, T>();
        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row, nameof(rows));
            if (!added.TryAdd(_options.Key(row), row))
                throw Duplicate(_options.Key(row));
        }
        return Write(transaction, MutationKind.Insert, tx =>
        {
            foreach (var key in added.Keys)
            {
                if (_visible.ContainsKey(key))
                    throw Duplicate(key);
            }
            foreach (var (key, row) in added)
            {
                // Deleted then inserted again in the same transaction: the server sees an update.
                if (Take(tx, key) is { } deleted)
                    Add(new(this, tx, MutationKind.Update, key, deleted.Original, row));
                else
                    Add(new(this, tx, MutationKind.Insert, key, default, row));
            }
        });

        InvalidOperationException Duplicate(TKey key) => new($"The collection \"{Name}\" already has a row with the key {key}.");
    }

    /// <summary>
    /// Changes a row: <c>todos.Update(id, t =&gt; t with { Done = true })</c>. The change is visible at once. The lambda returns a new row and leaves the one it
    /// receives alone, because views share it.
    /// </summary>
    /// <param name="key">The key of the row.</param>
    /// <param name="change">
    /// Returns the changed row. It can run again on another version of the row, when an earlier write that is still waiting is refused.
    /// </param>
    /// <param name="transaction">An open transaction to add the write to. Without one, the write is sent on its own.</param>
    /// <returns>The transaction of the write. It is already completed when the row did not change.</returns>
    /// <exception cref="KeyNotFoundException">There is no such row.</exception>
    /// <exception cref="InvalidOperationException">The lambda returned the row it received or changed its key, or the collection has no <c>OnUpdate</c>.</exception>
    public LiveTransaction Update(TKey key, Func<T, T> change, LiveTransaction? transaction = null) => UpdateRange([key], change, transaction);

    /// <summary>Changes rows, in one transaction.</summary>
    /// <param name="keys">The keys of the rows.</param>
    /// <param name="change">Returns the changed row. See <see cref="Update"/>.</param>
    /// <param name="transaction">An open transaction to add the writes to.</param>
    /// <returns>The transaction of the writes.</returns>
    /// <exception cref="KeyNotFoundException">One of the rows does not exist. Nothing is changed.</exception>
    /// <exception cref="InvalidOperationException">The lambda returned the row it received or changed its key, or the collection has no <c>OnUpdate</c>.</exception>
    public LiveTransaction UpdateRange(IEnumerable<TKey> keys, Func<T, T> change, LiveTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(change);
        var all = keys.Distinct().ToArray();
        return Write(transaction, MutationKind.Update, tx =>
        {
            var changed = new List<(TKey Key, T Before, T After)>(all.Length);
            foreach (var key in all)
            {
                var before = _visible.TryGetValue(key, out var row) ? row.Value : throw NotFound(key);
                var after = Db.RunLambda(change, before);
                if (!typeof(T).IsValueType && ReferenceEquals(before, after))
                {
                    throw new InvalidOperationException(
                        $"The update of the collection \"{Name}\" returned the row it received. Rows are shared by every view, so return a changed copy: row => row with {{ ... }}.");
                }
                if (after is null || !EqualityComparer<TKey>.Default.Equals(_options.Key(after), key))
                    throw new InvalidOperationException($"The update of the collection \"{Name}\" changed the key {key}. Delete the row and insert another one.");
                if (!_comparer.Equals(before, after))
                    changed.Add((key, before, after));
            }
            foreach (var (key, before, after) in changed)
            {
                var earlier = Take(tx, key);
                var first = earlier?.Change;
                Add(earlier is { Kind: MutationKind.Insert }
                    ? new(this, tx, MutationKind.Insert, key, default, after)
                    : new(this, tx, MutationKind.Update, key, earlier is null ? before : earlier.Original, after)
                    {
                        Change = earlier is null ? change : first is null ? null : row => change(first(row)),
                    });
            }
        });
    }

    /// <summary>Removes a row. It disappears at once.</summary>
    /// <param name="key">The key of the row.</param>
    /// <param name="transaction">An open transaction to add the write to. Without one, the write is sent on its own.</param>
    /// <returns>The transaction of the write.</returns>
    /// <exception cref="KeyNotFoundException">There is no such row.</exception>
    /// <exception cref="InvalidOperationException">The collection has no <c>OnDelete</c>.</exception>
    public LiveTransaction Delete(TKey key, LiveTransaction? transaction = null) => DeleteRange([key], transaction);

    /// <summary>Removes rows, in one transaction.</summary>
    /// <param name="keys">The keys of the rows.</param>
    /// <param name="transaction">An open transaction to add the writes to.</param>
    /// <returns>The transaction of the writes.</returns>
    /// <exception cref="KeyNotFoundException">One of the rows does not exist. Nothing is removed.</exception>
    /// <exception cref="InvalidOperationException">The collection has no <c>OnDelete</c>.</exception>
    public LiveTransaction DeleteRange(IEnumerable<TKey> keys, LiveTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var all = keys.Distinct().ToArray();
        return Write(transaction, MutationKind.Delete, tx =>
        {
            var rows = Array.ConvertAll(all, key => _visible.TryGetValue(key, out var row) ? row.Value : throw NotFound(key));
            for (var i = 0; i < all.Length; i++)
            {
                var earlier = Take(tx, all[i]);
                // Inserted then deleted in the same transaction: the server has nothing to know.
                if (earlier is not { Kind: MutationKind.Insert })
                    Add(new(this, tx, MutationKind.Delete, all[i], earlier is null ? rows[i] : earlier.Original, default));
            }
        });
    }

    /// <summary>
    /// Writes rows that come from the server by another way than the source of the collection: the answer of a request, a push notification. No handler is
    /// called and nothing is sent.
    /// </summary>
    /// <param name="batch">The changes.</param>
    public void ApplyFromServer(SyncBatch<T, TKey> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        Db.Commit(() =>
        {
            if (batch.IsSnapshot)
                ReplaceSynced(batch.Upserts, Db.NextClock());
            else
                ApplySynced(batch);
        });
    }

    /// <inheritdoc/>
    public async Task PreloadAsync(CancellationToken cancellationToken = default)
    {
        Acquire();
        try
        {
            await Db.Locked(() => _ready.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    /// <inheritdoc/>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_source is null)
        {
            await PreloadAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        // Registered before the start, so that a stopped collection makes one request and not two.
        var refresh = _source.RefreshAsync(cancellationToken);
        Acquire();
        try
        {
            await refresh.ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    internal override Node<T> CreateNode() => new SourceNode<T>(this);

    IReadOnlyList<Delta<T>> IEngineCollection<T>.AllRows() => [.. _visible.Values.Select(row => new Delta<T>(null, row))];

    // ---- Life of the source ----

    void IEngineInput.Acquire() => Acquire();

    void IEngineInput.Release() => Release();

    void IEngineCollection.Resume() => _source?.Resume();

    private void Acquire()
    {
        Db.Commit(() =>
        {
            _observers++;
            _idle?.Dispose();
            _idle = null;
            if (_run is not null)
                return;
            var run = _run = new();
            var sync = _sync = new(this);
            ForgetFailure();
            if (Status is LiveStatus.Idle or LiveStatus.Error)
                SetStatus(LiveStatus.Loading, null);
            Db.Post(() => _ = RunAsync(sync, run.Token));
        });
    }

    private void Release() => Db.TryCommit(() =>
    {
        if (--_observers > 0 || _run is null)
            return;
        _idle = Db.Options.TimeProvider.CreateTimer(_ => StopIfIdle(), null, _options.IdleTimeout, Timeout.InfiniteTimeSpan);
    });

    private void StopIfIdle() => Db.TryCommit(() =>
    {
        if (_observers == 0)
            Stop();
    });

    void IEngineCollection.Stop() => Stop();

    private void Stop()
    {
        _idle?.Dispose();
        _idle = null;
        if (_run is not { } run)
            return;
        _sync!.IsActive = false;
        (_run, _sync) = (null, null);
        // Outside the lock: a cancellation runs the code of the app.
        Db.Post(run.Cancel);
    }

    private async Task RunAsync(CollectionSync<T, TKey> sync, CancellationToken cancellationToken)
    {
        try
        {
            await Db.RestoreAsync().ConfigureAwait(false);
            if (IsDurable && !_hydrated)
                await HydrateAsync().ConfigureAwait(false);
            if (_source is null)
                MarkReady(sync);
            else
                await _source.RunAsync(sync, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Nobody observes the collection any more.
        }
        catch (Exception error)
        {
            Fail(sync, error);
        }
    }

    /// <summary>Shows the rows of the last run of the app while the source loads the current ones.</summary>
    private async Task HydrateAsync()
    {
        var rows = new List<T>();
        var errors = new List<Exception>();
        string? cursor = null;
        try
        {
            // One operation: a row saved meanwhile must not be replaced by the migration of the one before it.
            await Db.UseStorageAsync(async storage =>
            {
                var isComplete = false;
                try
                {
                    await ReadRowsAsync(storage, rows, errors).ConfigureAwait(false);
                    // A row that could not be read would never come again: the server has to send them all.
                    isComplete = errors.Count == 0;
                }
                finally
                {
                    cursor = _storedCursor!.Open(isComplete);
                }
                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (_source is not null)
        {
            // The rows come from the server anyway.
            errors.Add(error);
        }
        foreach (var error in errors)
            Db.ReportError(error);
        Db.TryCommit(() =>
        {
            _hydrated = true;
            _cursor = new(_firstCursor = cursor, 0);
            foreach (var row in rows)
            {
                var key = _options.Key(row);
                if (_synced.ContainsKey(key) || _deleted.ContainsKey(key))
                    continue;
                _synced[key] = new(row, PositionOf(key));
                MarkDirty(key);
                UpdateConflict(key);
            }
            if (rows.Count > 0)
                SetReady();
        });
    }

    /// <summary>Reads the stored rows, and writes back at once those that an earlier version of the app stored, or that were stored without the codec.</summary>
    private async ValueTask ReadRowsAsync(ILiveStorage storage, List<T> rows, List<Exception> errors)
    {
        var migrated = new List<StoredRow>();
        var deletes = new HashSet<string>();
        var unreadable = new List<(string Key, Exception Error)>();
        foreach (var stored in await storage.LoadRowsAsync(Name, CancellationToken.None).ConfigureAwait(false))
        {
            if (_storedCursor!.Read(stored))
                continue;
            try
            {
                var row = stored.Unreadable is null ? ReadStored(stored.Json, stored.Version) : throw stored.Unreadable;
                if (stored.IsOutdated || stored.Version != _options.SchemaVersion)
                {
                    var written = ToStored(row);
                    migrated.Add(written);
                    // The migration can change the key, or its text.
                    if (written.Key != stored.Key)
                        deletes.Add(stored.Key);
                }
                rows.Add(row);
            }
            catch (Exception error)
            {
                unreadable.Add((stored.Key, error));
                if (_options.SchemaMismatchPolicy != StoredSchemaMismatchPolicy.Keep)
                    deletes.Add(stored.Key);
            }
        }
        if (unreadable is [var first, ..])
        {
            errors.Add(new InvalidDataException(
                $"{unreadable.Count} stored rows of the collection \"{Name}\" cannot be read. The first one is {first.Key}: {first.Error.Message}", first.Error));
        }
        deletes.ExceptWith(migrated.Select(row => row.Key));
        if (migrated.Count == 0 && deletes.Count == 0)
            return;
        try
        {
            await storage.SaveRowsAsync(Name, migrated, [.. deletes], CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // The rows are read all the same, and migrated again at the next start.
            errors.Add(error);
        }
    }

    /// <summary>A stored row as the app knows it today. Throws when it cannot be read.</summary>
    private T ReadStored(string json, int version)
    {
        if (version == _options.SchemaVersion)
            return JsonSerializer.Deserialize(json, _options.PersistWith!) ?? throw new JsonException("The row is null.");
        if (version > _options.SchemaVersion)
            throw new InvalidDataException($"It was stored by a more recent version of the app: its version is {version}, and the collection is at {_options.SchemaVersion}.");
        if (_options.MigrateRow is not { } migrate)
            throw new InvalidDataException($"Its version is {version}, the collection is at {_options.SchemaVersion}, and has no MigrateRow.");
        return migrate(version, JsonElement.Parse(json)) ?? throw new InvalidDataException($"MigrateRow returned null for a row of the version {version}.");
    }

    private StoredRow ToStored(T row) => new(KeyText(_options.Key(row)), Json(row)!) { Version = _options.SchemaVersion };

    // ---- What the source writes ----

    internal void Replace(CollectionSync<T, TKey> sync, IEnumerable<T> rows, SyncPoint point)
    {
        ArgumentNullException.ThrowIfNull(rows);
        // Enumerated before the lock: it may be a query of the app.
        var all = rows as IReadOnlyCollection<T> ?? [.. rows];
        FromSource(sync, () => ReplaceSynced(all, point.Clock));
    }

    internal void Apply(CollectionSync<T, TKey> sync, SyncBatch<T, TKey> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        FromSource(sync, () =>
        {
            if (batch.IsSnapshot)
                ReplaceSynced(batch.Upserts, Db.NextClock());
            else
                ApplySynced(batch);
        });
    }

    internal bool ApplySince(CollectionSync<T, TKey> sync, CursorPoint from, SyncBatch<T, TKey> batch, SyncPoint point)
    {
        var isWhole = true;
        FromSource(sync, () =>
        {
            isWhole = batch.IsSnapshot ? ReplaceSynced(batch.Upserts, point.Clock) : ApplySynced(batch, point.Clock);
            // It went back during the request.
            isWhole &= _cursor == from;
            if (isWhole && _cursor.Value != batch.Cursor)
                MoveCursor(new(batch.Cursor, Db.NextClock()));
        });
        return isWhole;
    }

    private void MoveCursor(CursorPoint cursor)
    {
        _cursor = cursor;
        _cursorIsUnsaved = true;
        Db.MarkDirty(this);
    }

    /// <summary>
    /// The answer to a write gives a row, and the source answered a request while the write was on its way: nobody knows which of the two is the last one. The
    /// cursor goes back to where it was, so that the server says it again.
    /// </summary>
    private void Rewind(LiveMutation<T, TKey> mutation)
    {
        if (mutation.SentFrom is not { } from || from.At >= _cursor.At)
            return;
        MoveCursor(from.At == 0 ? new(_firstCursor, 0) : from);
        Db.Post(_source!.Resume);
    }

    internal void MarkReady(CollectionSync<T, TKey> sync) => FromSource(sync, () => { });

    internal void Fail(CollectionSync<T, TKey> sync, Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        Db.TryCommit(() =>
        {
            if (!sync.IsActive)
                return;
            ForgetFailure();
            SetStatus(Status == LiveStatus.Ready ? LiveStatus.Ready : LiveStatus.Error, error);
            if (Status == LiveStatus.Ready)
                return;
            var failed = _ready;
            Db.PostLast(() =>
            {
                failed.TrySetException(error);
                // Observed: the status carries the error to whoever does not await the load.
                _ = failed.Task.Exception;
            });
        });
    }

    private void FromSource(CollectionSync<T, TKey> sync, Action write) => Db.TryCommit(() =>
    {
        if (!sync.IsActive)
            return;
        write();
        if (_source is not null)
            LastSyncedAt = Db.Options.TimeProvider.GetUtcNow();
        SetReady();
    });

    private void ForgetFailure()
    {
        if (Status == LiveStatus.Error)
            _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void SetReady()
    {
        ForgetFailure();
        SetStatus(LiveStatus.Ready, null);
        var ready = _ready;
        if (!ready.Task.IsCompleted)
            Db.PostLast(() => ready.TrySetResult());
    }

    private void SetStatus(LiveStatus status, Exception? error)
    {
        if (Status == status && ReferenceEquals(Error, error))
            return;
        (Status, Error) = (status, error);
        Db.NotifyStatus(this);
    }

    /// <summary>Makes the server rows equal to a snapshot requested when the clock was <paramref name="asOf"/>.</summary>
    /// <returns>Whether nothing was written since: otherwise the snapshot is not known to be the last state of every row.</returns>
    private bool ReplaceSynced(IReadOnlyCollection<T> rows, long asOf)
    {
        var isWhole = !_synced.Values.Any(e => e.WrittenAt > asOf) && !_deleted.Values.Any(at => at > asOf);
        var incoming = new Dictionary<TKey, T>(rows.Count);
        foreach (var row in rows)
            incoming[_options.Key(row)] = row;

        foreach (var key in _deleted.Where(d => d.Value < asOf).Select(d => d.Key).ToList())
            _deleted.Remove(key);
        foreach (var key in _synced.Where(e => e.Value.WrittenAt < asOf && !incoming.ContainsKey(e.Key)).Select(e => e.Key).ToList())
        {
            _synced.Remove(key);
            MarkDirty(key);
            _unsaved.Add(key);
        }
        foreach (var (key, row) in incoming)
        {
            if (_deleted.ContainsKey(key))
                continue;
            if (!_synced.TryGetValue(key, out var entry))
                _synced[key] = new(row, PositionOf(key));
            else if (entry.WrittenAt > asOf || _comparer.Equals(entry.Value, row))
                continue;
            else
                entry.Value = row;
            MarkDirty(key);
            _unsaved.Add(key);
        }

        DropAccepted(asOf);
        foreach (var key in _pending.Keys)
            UpdateConflict(key);
        return isWhole;
    }

    /// <summary>
    /// The writes the server had accepted when its rows were requested are in them. Dropping them in the same step is what avoids a flicker.
    /// </summary>
    private void DropAccepted(long asOf)
    {
        foreach (var mutation in _pending.Values.SelectMany(m => m).Where(m => m.Transaction.SentAt is > 0 and var sentAt && sentAt < asOf).ToList())
            Remove(mutation);
    }

    /// <summary>Applies the changes that the server made until a request sent when the clock was <paramref name="asOf"/>.</summary>
    /// <returns>Whether every change was applied. A row that was written here since may be more recent, and is left alone.</returns>
    private bool ApplySynced(SyncBatch<T, TKey> batch, long asOf)
    {
        var isWhole = true;
        foreach (var key in _deleted.Where(d => d.Value < asOf).Select(d => d.Key).ToList())
            _deleted.Remove(key);
        foreach (var key in batch.Deletes)
        {
            if (!_synced.TryGetValue(key, out var entry))
                continue;
            if (entry.WrittenAt > asOf)
            {
                isWhole = false;
                continue;
            }
            _synced.Remove(key);
            Written(key);
        }
        foreach (var row in batch.Upserts)
        {
            var key = _options.Key(row);
            if (_deleted.ContainsKey(key))
                isWhole = false;
            else if (!_synced.TryGetValue(key, out var entry))
                _synced[key] = new(row, PositionOf(key));
            else if (entry.WrittenAt > asOf)
                isWhole = false;
            else if (_comparer.Equals(entry.Value, row))
                continue;
            else
                entry.Value = row;
            Written(key);
        }
        DropAccepted(asOf);
        return isWhole;

        void Written(TKey key)
        {
            MarkDirty(key);
            _unsaved.Add(key);
            UpdateConflict(key);
        }
    }

    private void ApplySynced(SyncBatch<T, TKey> batch)
    {
        foreach (var key in batch.Deletes)
        {
            DeleteSynced(key);
            UpdateConflict(key);
        }
        foreach (var row in batch.Upserts)
        {
            WriteSynced(_options.Key(row), row).PushedAt = Db.NextClock();
            UpdateConflict(_options.Key(row));
        }
    }

    private Entry WriteSynced(TKey key, T row)
    {
        _deleted.Remove(key);
        if (_synced.TryGetValue(key, out var entry))
            entry.Value = row;
        else
            _synced[key] = entry = new(row, PositionOf(key));
        entry.WrittenAt = Db.NextClock();
        MarkDirty(key);
        _unsaved.Add(key);
        return entry;
    }

    private void DeleteSynced(TKey key)
    {
        // Only a source with snapshots can bring a deleted row back, and its next snapshot clears the mark.
        if (_source is not null)
            _deleted[key] = Db.NextClock();
        if (_synced.Remove(key))
        {
            MarkDirty(key);
            _unsaved.Add(key);
        }
    }

    // ---- What the app writes ----

    private LiveTransaction Write(LiveTransaction? transaction, MutationKind kind, Action<LiveTransaction> write)
    {
        var target = transaction ?? Db.CreateTransaction(null);
        Db.Commit(() =>
        {
            if (transaction is not null)
                Db.EnsureOpen(transaction);
            if (_source is not null && target.Persist is null && Handler(kind) is null)
            {
                throw new InvalidOperationException(
                    $"The collection \"{Name}\" is read-only for this write: set On{kind} in its options, or write in a transaction that has its own persist function.");
            }
            write(target);
            if (transaction is null)
                Db.Submit(target);
        });
        return target;
    }

    private Func<MutationContext<T, TKey>, CancellationToken, Task>? Handler(MutationKind kind) => kind switch
    {
        MutationKind.Insert => _options.OnInsert,
        MutationKind.Update => _options.OnUpdate,
        _ => _options.OnDelete,
    };

    bool IEngineCollection.HasHandler(MutationKind kind) => Handler(kind) is not null;

    private void Add(LiveMutation<T, TKey> mutation)
    {
        mutation.WrittenAt = Db.NextClock();
        mutation.Transaction.Items.Add(mutation);
        if (!_pending.TryGetValue(mutation.Key, out var mutations))
            _pending[mutation.Key] = mutations = [];
        mutations.Insert(mutation.Transaction.IsRestored ? mutations.FindLastIndex(m => m.Transaction.IsRestored) + 1 : mutations.Count, mutation);
        MarkDirty(mutation.Key);
    }

    /// <summary>Removes the mutation that a transaction already has for a row, to merge it with the next one.</summary>
    private LiveMutation<T, TKey>? Take(LiveTransaction transaction, TKey key)
    {
        var mutation = _pending.GetValueOrDefault(key)?.Find(m => ReferenceEquals(m.Transaction, transaction));
        if (mutation is not null)
        {
            Remove(mutation);
            transaction.Items.Remove(mutation);
        }
        return mutation;
    }

    private bool Remove(LiveMutation<T, TKey> mutation)
    {
        if (!_pending.TryGetValue(mutation.Key, out var mutations) || !mutations.Remove(mutation))
            return false;
        if (mutations.Count == 0)
            _pending.Remove(mutation.Key);
        MarkDirty(mutation.Key);
        return true;
    }

    private List<LiveMutation<T, TKey>> MutationsOf(LiveTransaction transaction) =>
        [.. transaction.Items.OfType<LiveMutation<T, TKey>>().Where(m => ReferenceEquals(m.Owner, this))];

    IEnumerable<LiveTransaction> IEngineCollection.Predecessors(LiveTransaction transaction) =>
        MutationsOf(transaction).SelectMany(m => _pending[m.Key]).Select(m => m.Transaction).Where(t => !ReferenceEquals(t, transaction));

    void IEngineCollection.MarkSending(LiveTransaction transaction)
    {
        // Of the first attempt: the server can have taken it, and the answer was lost.
        foreach (var mutation in MutationsOf(transaction))
            mutation.SentFrom ??= _cursor;
    }

    async Task IEngineCollection.SendAsync(LiveTransaction transaction, CancellationToken cancellationToken)
    {
        MutationKind[] kinds = [MutationKind.Insert, MutationKind.Update, MutationKind.Delete];
        foreach (var kind in kinds)
        {
            if (Handler(kind) is not { } handler)
                continue;
            var mutations = Db.Locked(() => MutationsOf(transaction).FindAll(m => m.Kind == kind && m.Answer is null));
            if (mutations.Count == 0)
                continue;
            transaction.Sending = (this, kind);
            var context = new MutationContext<T, TKey>(transaction, mutations);
            try
            {
                await handler(context, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (context.Confirmed.Count > 0)
            {
                // One request per row, and one of them failed: those the server has taken are not sent again.
                var taken = context.Confirmed.Select(_options.Key).ToHashSet();
                foreach (var mutation in mutations.Where(m => taken.Contains(m.Key)))
                    mutation.Answer = context;
                throw;
            }
            foreach (var mutation in mutations)
                mutation.Answer = context;
        }
    }

    async Task IEngineCollection.RefreshAfterWriteAsync(LiveTransaction transaction, CancellationToken cancellationToken)
    {
        var needed = Db.Locked(() => _source is not null && _run is not null
            && MutationsOf(transaction).Exists(m => m.Answer is not { IsConfirmed: true }));
        if (!needed)
            return;
        try
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Not an error of the write: Settle keeps what was sent, and the status of the collection says that it could not be loaded.
        }
    }

    void IEngineCollection.Settle(LiveTransaction transaction, ICollection<LiveTransaction> rebased)
    {
        var settled = MutationsOf(transaction);
        foreach (var answered in settled.GroupBy(m => m.Answer).ToList())
        {
            var confirmed = answered.Key?.Confirmed ?? [];
            var keys = confirmed.Select(_options.Key).ToHashSet();
            var stillPending = false;
            foreach (var mutation in answered)
            {
                // Otherwise a snapshot more recent than the write has settled it.
                if (!Remove(mutation))
                    continue;
                stillPending = true;
                Rewind(mutation);
                // The server can give another key to an inserted row: the confirmed rows then stand for all of them.
                if (!(mutation.Kind == MutationKind.Insert ? confirmed.Count > 0 : keys.Contains(mutation.Key)))
                    Accept(mutation);
            }
            if (!stillPending)
                continue;
            foreach (var row in confirmed)
                WriteSynced(_options.Key(row), row);
        }
        if (_options.VersionTag is null)
            return;
        // The next write of each row was made on the version before this one: the server would refuse it for our own change.
        foreach (var mutation in settled)
        {
            if (!_synced.TryGetValue(mutation.Key, out var entry))
                continue;
            var isAnswer = mutation.Answer?.Confirmed.Exists(row => _comparer.Equals(row, entry.Value)) == true;
            Follow(mutation, entry.Value, isAnswer, rebased);
            Rebase(mutation.Key, 0, true, entry.Value, [], rebased);
        }
    }

    /// <summary>Takes an optimistic change for the state of the server, for lack of a better source.</summary>
    private void Accept(LiveMutation<T, TKey> mutation)
    {
        var entry = _synced.GetValueOrDefault(mutation.Key);
        // The source pushed the row since: this is the echo of the write, or a later one is on its way.
        if (entry is not null && entry.PushedAt > mutation.WrittenAt)
            return;
        if (_deleted.TryGetValue(mutation.Key, out var deletedAt) && deletedAt > mutation.WrittenAt)
            return;
        if (mutation.Kind == MutationKind.Delete)
            DeleteSynced(mutation.Key);
        else
            WriteSynced(mutation.Key, mutation.Modified!);
    }

    void IEngineCollection.Discard(LiveTransaction transaction, ICollection<LiveTransaction> dependents, ICollection<LiveTransaction> rebased)
    {
        foreach (var mutation in MutationsOf(transaction))
            Discard(mutation, dependents, rebased);
    }

    private void Discard(LiveMutation<T, TKey> mutation, ICollection<LiveTransaction> dependents, ICollection<LiveTransaction> rebased)
    {
        var index = _pending.GetValueOrDefault(mutation.Key)?.IndexOf(mutation) ?? -1;
        if (index < 0)
            return;
        var exists = TryResolve(mutation.Key, index, out var row);
        // The rows of the last run are not loaded yet: the row is there, as this write found it.
        if (!exists && mutation.Kind != MutationKind.Insert && Status != LiveStatus.Ready)
            (exists, row) = (true, mutation.Original);
        Remove(mutation);
        Rebase(mutation.Key, index, exists, row, dependents, rebased);
    }

    /// <summary>
    /// Gives the version that the server made of a write to the next update of the row, when that one has no lambda to compute it again: it was read from the storage.
    /// </summary>
    /// <param name="accepted">The write.</param>
    /// <param name="row">The row of the server.</param>
    /// <param name="isAnswer">Whether the row is the answer to the write. A row that was loaded later can hold the change of somebody else.</param>
    /// <param name="rebased">Receives the transaction of the next write.</param>
    private void Follow(LiveMutation<T, TKey> accepted, T row, bool isAnswer, ICollection<LiveTransaction> rebased)
    {
        if (_pending.GetValueOrDefault(accepted.Key)?[0] is not { Change: null, Kind: MutationKind.Update } next
            || next.Transaction is { IsSending: true } or { SentAt: > 0 } or { State: TransactionState.Conflicted })
            return;
        // It sends the whole row. If it was made on another content than the one accepted, a merge for example, or if the row can have changed since, it
        // would erase that without a word: it keeps its old version, and the server refuses it.
        if (!isAnswer || !_comparer.Equals(next.Original!, accepted.Modified!))
            return;
        next.Original = row;
        rebased.Add(next.Transaction);
    }

    /// <summary>Computes again the writes of a row, from the one at <paramref name="index"/>, after what is under them changed.</summary>
    /// <param name="key">The row.</param>
    /// <param name="index">The first write.</param>
    /// <param name="exists">Whether there is a row under the first write.</param>
    /// <param name="row">The row.</param>
    /// <param name="dependents">Receives the transactions that change a row that no longer exists.</param>
    /// <param name="rebased">Receives the transactions that changed.</param>
    private void Rebase(TKey key, int index, bool exists, T? row, ICollection<LiveTransaction> dependents, ICollection<LiveTransaction> rebased)
    {
        if (!_pending.TryGetValue(key, out var mutations))
            return;
        foreach (var next in mutations.GetRange(index, mutations.Count - index))
        {
            var sent = next.Transaction is { IsSending: true } or { SentAt: > 0 } or { State: TransactionState.Conflicted };
            if (!exists && next.Kind != MutationKind.Insert && !sent)
            {
                dependents.Add(next.Transaction);
                continue;
            }
            if (!sent && next.Kind == MutationKind.Update && next.Change is { } change)
            {
                try
                {
                    (next.Modified, next.Original) = (Db.RunLambda(change, row!), row);
                    rebased.Add(next.Transaction);
                    MarkDirty(key);
                }
                catch (Exception error)
                {
                    // The write stays as it was made: the server decides.
                    Db.ReportError(error);
                }
            }
            // It deletes whatever the writes before it made of the row.
            if (!sent && next.Kind == MutationKind.Delete && !_comparer.Equals(next.Original!, row!))
            {
                next.Original = row;
                rebased.Add(next.Transaction);
            }
            exists = next.Kind != MutationKind.Delete;
            row = next.Modified;
        }
    }

    // ---- Conflicts ----

    internal TKey KeyOf(T row) => _options.Key(row);

    internal string? TagOf(T row) => _options.VersionTag?.Invoke(row);

    async Task<ApplyResolution> IEngineCollection.AskAsync(LiveTransaction transaction, MutationKind? kind, Exception error, CancellationToken cancellationToken)
    {
        var given = (error as LiveConflictException)?.Rows as T[] ?? [];
        if (given.Length > 0)
        {
            Db.TryCommit(() =>
            {
                ApplySynced(new() { Upserts = given });
                MutationsOf(transaction).ForEach(Rewind);
            });
        }
        else
        {
            try
            {
                await RefreshAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception failure) when (!cancellationToken.IsCancellationRequested
                && !(transaction.IsDurable && Db.Options.ShouldRetry(failure, transaction.Attempts)))
            {
                // It will not go better later: the app decides with the last row known, rather than lose the write.
            }
        }

        var answers = new List<(LiveConflict<T, TKey> Conflict, ConflictResolution<T> Resolution)>();
        foreach (var conflict in Db.Locked(() => FindConflicts(transaction, kind, given)))
        {
            // Both deleted it: there is nothing to decide.
            var resolution = conflict is { Kind: MutationKind.Delete, IsDeletedOnServer: true } ? conflict.ForceLocal() : null;
            try
            {
                resolution ??= await _options.OnConflict!(conflict, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"The OnConflict of the collection \"{Name}\" returned null. Return a decision: conflict.AcceptServer(), for example.");
            }
            catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
            {
                Db.ReportError(failure);
                resolution = conflict.DeferToUser();
            }
            answers.Add((conflict, resolution));
        }
        return (dependents, rebased) =>
        {
            var gaveUp = false;
            foreach (var (conflict, resolution) in answers)
                gaveUp |= Apply(conflict, resolution, dependents, rebased);
            return gaveUp;
        };
    }

    /// <summary>The rows that the handler gave, or those that are not on the server as the write found them, or else all: the server does not say which.</summary>
    private List<LiveConflict<T, TKey>> FindConflicts(LiveTransaction transaction, MutationKind? kind, T[] given)
    {
        var refused = MutationsOf(transaction).FindAll(m => m.Answer is null && (kind is null || m.Kind == kind));
        var keys = given.Select(_options.Key).ToHashSet();
        var found = refused.FindAll(m => keys.Count > 0 ? keys.Contains(m.Key) : IsChanged(m));
        return (found.Count > 0 ? found : refused).ConvertAll(ConflictOf);

        bool IsChanged(LiveMutation<T, TKey> mutation)
        {
            var exists = _synced.TryGetValue(mutation.Key, out var entry);
            if (mutation.Kind == MutationKind.Insert)
                return exists;
            return !exists || (_options.VersionTag is { } tag ? tag(entry!.Value) != tag(mutation.Original!) : !_comparer.Equals(entry!.Value, mutation.Original!));
        }
    }

    private LiveConflict<T, TKey> ConflictOf(LiveMutation<T, TKey> mutation)
    {
        var exists = _synced.TryGetValue(mutation.Key, out var entry);
        return new(this, mutation, exists, exists ? entry!.Value : default);
    }

    /// <summary>Locked. A conflict that waits shows the last row of the server.</summary>
    private void UpdateConflict(TKey key)
    {
        if (!_pending.TryGetValue(key, out var mutations))
            return;
        foreach (var mutation in mutations)
        {
            if (mutation.Conflict is not { } old)
                continue;
            var current = ConflictOf(mutation);
            if (current.IsDeletedOnServer == old.IsDeletedOnServer && (current.IsDeletedOnServer || _comparer.Equals(current.Server!, old.Server!)))
                continue;
            mutation.Conflict = current;
            Db.StoreAgain([mutation.Transaction]);
            Db.NotifyPending();
        }
    }

    internal void Resolve(LiveConflict<T, TKey> conflict, ConflictResolution<T> resolution) => Db.Commit(() =>
    {
        if (conflict.Transaction.State != TransactionState.Conflicted || !conflict.Mutation.IsConflicted)
            throw new InvalidOperationException($"The conflict of the row {conflict.Key} no longer waits. Read Conflicts again.");
        if (resolution.Kind != ConflictResolutionKind.DeferToUser)
            Db.ApplyResolutions(conflict.Transaction, [(dependents, rebased) => Apply(conflict, resolution, dependents, rebased)], conflict.Transaction.Error);
    });

    /// <summary>Locked. Changes, drops or parks a write that was refused. Returns whether it was given up.</summary>
    private bool Apply(LiveConflict<T, TKey> conflict, ConflictResolution<T> resolution, ICollection<LiveTransaction> dependents, ICollection<LiveTransaction> rebased)
    {
        var mutation = conflict.Mutation;
        if (resolution.Kind == ConflictResolutionKind.DeferToUser)
        {
            mutation.Conflict = conflict;
            return false;
        }
        mutation.Conflict = null;
        var exists = !conflict.IsDeletedOnServer;
        var deletes = resolution.Kind == ConflictResolutionKind.ForceLocal && mutation.Kind == MutationKind.Delete;
        var row = resolution.Kind == ConflictResolutionKind.Merge ? resolution.Row : mutation.Modified;
        // Given up, or already so on the server.
        if (resolution.Kind == ConflictResolutionKind.AcceptServer || (deletes ? !exists : exists && _comparer.Equals(row!, conflict.Server!)))
        {
            var index = _pending[mutation.Key].IndexOf(mutation);
            Remove(mutation);
            Rebase(mutation.Key, index, exists, conflict.Server, dependents, rebased);
            mutation.Transaction.Items.Remove(mutation);
            return resolution.Kind == ConflictResolutionKind.AcceptServer;
        }
        if (!deletes)
        {
            var kind = exists ? MutationKind.Update : MutationKind.Insert;
            if (mutation.Transaction.Persist is not null || Handler(kind) is not null)
                mutation.Kind = kind;
            mutation.Modified = row;
        }
        if (exists || mutation.Kind == MutationKind.Insert)
            mutation.Original = conflict.Server;
        // The lambda of the user is no longer what gives the row.
        mutation.Change = null;
        // It is made on the row of the server, so it is more recent.
        mutation.WrittenAt = Db.NextClock();
        MarkDirty(mutation.Key);
        Rebase(mutation.Key, _pending[mutation.Key].IndexOf(mutation) + 1, !deletes, mutation.Modified, dependents, rebased);
        return false;
    }

    // ---- Storage of the writes ----

    internal StoredMutation Store(LiveMutation<T, TKey> mutation) =>
        new(Name, mutation.Kind, Json(mutation.Original), Json(mutation.Modified))
        {
            Version = _options.SchemaVersion,
            IsConflicted = mutation.IsConflicted,
            Server = mutation.Conflict is { IsDeletedOnServer: false } conflict ? Json(conflict.Server) : null,
        };

    private string? Json(T? row) => row is null ? null : JsonSerializer.Serialize(row, _options.PersistWith!);

    void IEngineCollection.Restore(LiveTransaction transaction, StoredMutation stored)
    {
        if (stored.Unreadable is not null)
            throw stored.Unreadable;
        var original = Read(stored.Original);
        var modified = Read(stored.Modified);
        var row = stored.Kind == MutationKind.Delete ? original : modified;
        var mutation = new LiveMutation<T, TKey>(
            this, transaction, stored.Kind, _options.Key(row ?? throw new JsonException("The row is missing.")), original, modified);
        if (stored.IsConflicted)
            mutation.Conflict = new(this, mutation, stored.Server is not null, Read(stored.Server));
        Add(mutation);

        // MigrateRow is a lambda of the app, and this is the lock.
        T? Read(string? json) => json is null ? default : Db.RunLambda(text => ReadStored(text, stored.Version), json);
    }

    // ---- What the views see ----

    /// <summary>The row the server has, with the first <paramref name="count"/> writes that wait applied to it.</summary>
    private bool TryResolve(TKey key, int count, out T? row)
    {
        var exists = _synced.TryGetValue(key, out var entry);
        row = exists ? entry!.Value : default;
        if (!_pending.TryGetValue(key, out var mutations))
            return exists;
        for (var i = 0; i < Math.Min(count, mutations.Count); i++)
        {
            switch (mutations[i].Kind)
            {
                case MutationKind.Delete:
                    exists = false;
                    break;
                // An inserted row that the server already sends is the one of the server; a row it has deleted is not brought back by an update.
                case MutationKind.Insert when !exists:
                case MutationKind.Update when exists:
                    (exists, row) = (true, mutations[i].Modified);
                    break;
            }
        }
        return exists;
    }

    /// <summary>Locked. Computes the visible rows again where something changed.</summary>
    void IEngineInput.Flush(Tick tick)
    {
        var changes = new List<Delta<T>>(_dirty.Count);
        foreach (var key in _dirty)
        {
            _visible.TryGetValue(key, out var old);
            if (!TryResolve(key, int.MaxValue, out var value))
            {
                if (_visible.Remove(key))
                    changes.Add(new(old, null));
            }
            else if (old is null || !_comparer.Equals(old.Value, value!))
            {
                // The boxed key is created once per row: every operator of every view uses it.
                var row = new Row<T>(old?.Key ?? key, value!, null, old?.Position ?? PositionOf(key));
                _visible[key] = row;
                changes.Add(new(old, row));
            }
        }
        _dirty.Clear();
        if (changes.Count > 0)
            tick.Set(this, changes);

        if (!IsDurable)
            _unsaved.Clear();
        if (_unsaved.Count > 0 || (IsDurable && _cursorIsUnsaved))
            Save();
        _cursorIsUnsaved = false;
    }

    private void Save()
    {
        var upserts = new List<T>(_unsaved.Count);
        var deletes = new List<string>();
        foreach (var key in _unsaved)
        {
            if (_synced.TryGetValue(key, out var entry))
                upserts.Add(entry.Value);
            else
                deletes.Add(KeyText(key));
        }
        _unsaved.Clear();
        var cursor = _cursor.Value;
        Db.Post(() => Db.Observe(Db.UseStorageAsync(async storage =>
        {
            await _storedCursor!.SaveAsync(storage, Name, upserts.ConvertAll(ToStored), deletes, cursor).ConfigureAwait(false);
            return true;
        })));
    }

    private string KeyText(TKey key) =>
        _options.KeyText is { } text ? text(key) : key is IFormattable formattable ? formattable.ToString(null, CultureInfo.InvariantCulture) : key.ToString()!;

    private void MarkDirty(TKey key)
    {
        _dirty.Add(key);
        Db.MarkDirty(this);
    }

    /// <summary>A row keeps its place when the server confirms it, and finds it again when a delete is rolled back.</summary>
    private Position PositionOf(TKey key) =>
        _visible.TryGetValue(key, out var row) ? row.Position : _synced.TryGetValue(key, out var entry) ? entry.Position : new(Db.NextClock());

    private KeyNotFoundException NotFound(TKey key) => new($"The collection \"{Name}\" has no row with the key {key}.");
}
