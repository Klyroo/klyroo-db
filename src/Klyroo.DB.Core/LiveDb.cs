namespace Klyroo.DB;

/// <summary>
/// The client database of an app: a set of collections that live queries can join and transactions can span. Derive from it to declare the collections, as
/// with a <c>DbContext</c>. Create one per user: in Blazor Server, one per circuit, never a singleton.
/// </summary>
/// <remarks>
/// Every member can be called from any thread. Events and <see cref="LiveView{T}.Changed"/> are raised one at a time, in order, outside the lock, on the thread
/// that made the change: a component passes to its own thread with <c>InvokeAsync</c>.
/// </remarks>
public class LiveDb : IAsyncDisposable, IDisposable
{
    // One lock for the collections, the transactions and the views: a change that spans several of them is one step for every reader.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, IEngineCollection> _collections = [];
    private readonly HashSet<IEngineInput> _dirty = [];
    private readonly List<IEngineView> _views = [];
    private readonly List<LiveTransaction> _transactions = [];
    private readonly Queue<Action> _posted = [];
    private readonly Queue<Action> _postedLast = [];
    private readonly CancellationTokenSource _stopping = new();

    private readonly Lock _storageGate = new();
    private Task _storageTail = Task.CompletedTask;
    private bool _storageCleared;

    private Task? _restored;
    private readonly List<StoredTransaction> _unclaimed = [];

    /// <summary>The durable transactions this run made or read. One that was sent can still be in the storage for a moment: it must not be taken again.</summary>
    private readonly HashSet<Guid> _known = [];
    private LiveTransaction? _lastDurable;
    private Signal _resume = new();

    private long _clock;
    private bool _running;
    private bool _draining;
    private bool _disposed;

    /// <summary>Creates a database.</summary>
    /// <param name="options">The settings, or <see langword="null"/> for a database in memory.</param>
    public LiveDb(LiveDbOptions? options = null) => Options = options ?? new();

    /// <summary>Raised when a transaction fails, after its changes were rolled back. Show it to the user: the change they made has just disappeared.</summary>
    public event EventHandler<LiveTransaction>? TransactionFailed;

    /// <summary>
    /// Raised when <see cref="PendingTransactions"/> changes, when one of them will be sent again, and when a conflict starts to wait for the user or ends.
    /// </summary>
    public event EventHandler? PendingTransactionsChanged;

    /// <summary>Raised for an error that no caller can receive: the storage, the lambda of a query, an event handler. Log it.</summary>
    public event EventHandler<Exception>? BackgroundError;

    /// <summary>The transactions the server has not accepted yet, in the order they were committed. Use it to show "3 changes waiting".</summary>
    public IReadOnlyList<LiveTransaction> PendingTransactions => Locked(() => (IReadOnlyList<LiveTransaction>)[.. _transactions]);

    /// <summary>The collections, by name.</summary>
    public IReadOnlyDictionary<string, ILiveCollection> Collections =>
        Locked(() => (IReadOnlyDictionary<string, ILiveCollection>)_collections.ToDictionary(c => c.Key, c => (ILiveCollection)c.Value));

    internal LiveDbOptions Options { get; }

    /// <summary>Adds a collection. It loads nothing until a view observes it.</summary>
    /// <typeparam name="T">The type of the rows.</typeparam>
    /// <typeparam name="TKey">The type of the key.</typeparam>
    /// <param name="options">What the collection is.</param>
    /// <returns>The collection.</returns>
    /// <exception cref="InvalidOperationException">The name is already used.</exception>
    public LiveCollection<T, TKey> AddCollection<T, TKey>(CollectionOptions<T, TKey> options) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Name);
        ArgumentNullException.ThrowIfNull(options.Key);
        var collection = new LiveCollection<T, TKey>(this, options);
        Commit(() =>
        {
            if (!_collections.TryAdd(options.Name, collection))
                throw new InvalidOperationException($"The database already has a collection named \"{options.Name}\".");
            ClaimTransactions();
        });
        return collection;
    }

    /// <summary>
    /// Gives the collection of a name, and creates it the first time. Use it for data that is loaded by part, with the part in the name: the messages of one
    /// conversation, the tasks of one project.
    /// </summary>
    /// <typeparam name="T">The type of the rows.</typeparam>
    /// <typeparam name="TKey">The type of the key.</typeparam>
    /// <param name="name">The name.</param>
    /// <param name="create">Gives the options, with the same name.</param>
    /// <returns>The collection.</returns>
    /// <exception cref="InvalidOperationException">The collection of this name has other types, or the options have another name.</exception>
    public LiveCollection<T, TKey> GetOrAddCollection<T, TKey>(string name, Func<string, CollectionOptions<T, TKey>> create) where TKey : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(create);
        if (Locked(() => _collections.GetValueOrDefault(name)) is { } existing)
            return Typed(existing);
        var options = create(name);
        if (options.Name != name)
            throw new InvalidOperationException($"The options of the collection \"{name}\" have the name \"{options.Name}\".");
        var added = new LiveCollection<T, TKey>(this, options);
        IEngineCollection result = added;
        Commit(() =>
        {
            // Another thread may have been faster.
            if (_collections.TryAdd(name, added))
                ClaimTransactions();
            else
                result = _collections[name];
        });
        return Typed(result);

        LiveCollection<T, TKey> Typed(IEngineCollection collection) => collection as LiveCollection<T, TKey>
            ?? throw new InvalidOperationException($"The collection \"{name}\" does not hold {typeof(T).Name} rows with a {typeof(TKey).Name} key.");
    }

    /// <summary>Creates a value that queries follow: a search, a page. See <see cref="LiveParameter{T}"/>.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="value">The first value.</param>
    /// <returns>The parameter. It holds no resource, so there is nothing to dispose.</returns>
    public LiveParameter<T> CreateParameter<T>(T value) => new(this, value);

    /// <summary>
    /// Starts a transaction. Pass it to <c>Insert</c>, <c>Update</c> and <c>Delete</c>: the changes are visible at once, and nothing is sent before
    /// <see cref="LiveTransaction.CommitAsync"/>. Dispose it, so that a transaction left without a commit is rolled back.
    /// </summary>
    /// <param name="persist">
    /// Sends the whole transaction, in one request for example. Without it, each collection sends its part with its own handlers. A transaction with its own
    /// function is not durable, because a lambda cannot be stored.
    /// </param>
    /// <returns>The transaction.</returns>
    public LiveTransaction BeginTransaction(Func<LiveTransaction, CancellationToken, Task>? persist = null) => CreateTransaction(persist);

    /// <summary>
    /// Creates a debouncer: writes that follow each other closely, as the user types or drags, are visible at once and sent as one transaction.
    /// </summary>
    /// <param name="quietPeriod">How long without a write before the transaction is sent.</param>
    /// <param name="persist">Sends the transaction. See <see cref="BeginTransaction"/>.</param>
    /// <returns>The debouncer. Dispose it with the page: it then sends what it holds.</returns>
    public LiveDebouncer Debounce(TimeSpan quietPeriod, Func<LiveTransaction, CancellationToken, Task>? persist = null) => new(this, quietPeriod, persist);

    /// <summary>
    /// Says that the connection may be back: waiting transactions are sent now, and the observed collections are loaded again. In a browser, it also takes the
    /// writes that a closed tab left. Call it when the network returns and when the app comes back to the foreground.
    /// </summary>
    public void Resume()
    {
        var collections = Locked(() => _collections.Values.ToArray());
        Observe(RestoreAsync(again: true));
        Interlocked.Exchange(ref _resume, new()).Set();
        foreach (var collection in collections)
            collection.Resume();
    }

    /// <summary>
    /// Rolls back the waiting transactions, empties the storage and stops using it. Call it when the user signs out, then dispose the database: the rows still in
    /// memory belong to that user.
    /// </summary>
    /// <returns>A task that completes when the storage is empty.</returns>
    public async Task ClearStorageAsync()
    {
        if (Options.Storage is null)
            return;
        await RestoreAsync().ConfigureAwait(false);
        foreach (var transaction in PendingTransactions)
            RollbackTransaction(transaction);
        await UseStorageAsync(async storage =>
        {
            await storage.ClearAsync(CancellationToken.None).ConfigureAwait(false);
            _storageCleared = true;
            return true;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the collections and the views. The writes already sent are awaited, so that closing a page or a circuit does not lose them; the durable ones that
    /// wait stay in the storage. A handler of an event must not block on it, because it waits for the events to end.
    /// </summary>
    /// <returns>A task that completes when everything is stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        LiveTransaction[] transactions;
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var collection in _collections.Values)
                collection.Stop();
            _views.Clear();
            transactions = [.. _transactions];
            Post(drained.SetResult);
        }
        Drain();
        // Another thread may be raising the events: what is posted includes rows to store and writes to send.
        await drained.Task.ConfigureAwait(false);
        await _stopping.CancelAsync().ConfigureAwait(false);
        foreach (var transaction in transactions.Where(t => t.State == TransactionState.Conflicted))
            transaction.Block();
        await Task.WhenAll(transactions.Select(t => t.Processing)).ConfigureAwait(false);
        if (Options.Storage is not { } storage)
            return;
        await UseStorageAsync(_ => ValueTask.FromResult(true)).ConfigureAwait(false);
        await storage.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Like <see cref="DisposeAsync"/>, without waiting for the end.</summary>
    public void Dispose()
    {
        GC.SuppressFinalize(this);
        Observe(DisposeAsync().AsTask());
    }

    // ---- Lock, changes and notifications ----

    internal T Locked<T>(Func<T> read)
    {
        lock (_gate)
            return read();
    }

    /// <summary>A number that grows with every use. Call it in the lock, or through this method.</summary>
    internal long NextClock() => Interlocked.Increment(ref _clock);

    /// <summary>Makes a change in one step: the views are up to date when the lock is released, then the events are raised.</summary>
    internal void Commit(Action change)
    {
        if (!TryCommit(change))
            throw new ObjectDisposedException(GetType().Name);
    }

    /// <summary>Like <see cref="Commit"/>, for work that can end after the database was disposed.</summary>
    internal bool TryCommit(Action change)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            if (_running)
                throw new InvalidOperationException("The lambda of a query or of an update cannot write to the database. Keep it pure.");
            try
            {
                change();
            }
            finally
            {
                Propagate();
                while (_postedLast.TryDequeue(out var action))
                    _posted.Enqueue(action);
            }
        }
        Drain();
        return true;
    }

    internal void MarkDirty(IEngineInput input) => _dirty.Add(input);

    /// <summary>Locked. Runs a lambda of the app, which must not write.</summary>
    internal TResult RunLambda<TArg, TResult>(Func<TArg, TResult> lambda, TArg argument)
    {
        _running = true;
        try
        {
            return lambda(argument);
        }
        finally
        {
            _running = false;
        }
    }

    /// <summary>Locked. Runs something once the lock is released, after what was posted before.</summary>
    internal void Post(Action action) => _posted.Enqueue(action);

    /// <summary>In a commit. Like <see cref="Post"/>, after the events of the views: who learns that a write ended finds the screens up to date.</summary>
    internal void PostLast(Action action) => _postedLast.Enqueue(action);

    internal void NotifyStatus(IEngineCollection collection)
    {
        foreach (var view in _views)
        {
            if (view.Sources.Contains(collection))
                Post(view.RaiseStatusChanged);
        }
    }

    internal void ReportError(Exception error)
    {
        try
        {
            BackgroundError?.Invoke(this, error);
        }
        catch (Exception)
        {
            // The handler of errors is the last resort: there is nobody left to tell.
        }
    }

    /// <summary>Reports the error of a task that nobody awaits.</summary>
    internal async void Observe(Task task)
    {
        await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (task.Exception is { } error)
            ReportError(error.InnerException!);
    }

    private void Propagate()
    {
        if (_dirty.Count == 0)
            return;
        var tick = new Tick();
        foreach (var input in _dirty)
            input.Flush(tick);
        _dirty.Clear();
        foreach (var view in _views)
        {
            if (tick.Touches(view.Sources))
                RunLambda(v => { v.Apply(tick); return true; }, view);
        }
    }

    /// <summary>Runs what was posted, on one thread at a time so that events keep their order.</summary>
    private void Drain()
    {
        var mine = false;
        while (true)
        {
            Action action;
            lock (_gate)
            {
                if (_draining && !mine)
                    return;
                if (!_posted.TryDequeue(out action!))
                {
                    _draining = false;
                    return;
                }
                _draining = mine = true;
            }
            try
            {
                action();
            }
            catch (Exception error)
            {
                ReportError(error);
            }
        }
    }

    // ---- Views ----

    internal LiveView<T> CreateView<T>(LiveQuery<T> query)
    {
        var acquired = new List<IEngineInput>();
        try
        {
            foreach (var source in query.Sources)
            {
                source.Acquire();
                acquired.Add(source);
            }
            LiveView<T>? view = null;
            Commit(() =>
            {
                view = RunLambda(q => new LiveView<T>(this, q), query);
                _views.Add(view);
            });
            return view!;
        }
        catch
        {
            foreach (var source in acquired)
                source.Release();
            throw;
        }
    }

    internal void RemoveView(IEngineView view)
    {
        lock (_gate)
        {
            if (!_views.Remove(view))
                return;
        }
        foreach (var source in view.Sources)
            source.Release();
    }

    internal IReadOnlyList<T> RunOnce<T>(LiveQuery<T> query)
    {
        lock (_gate)
        {
            var rows = new SortedRows<T>();
            rows.Apply(RunLambda(q => q.CreateNode().Evaluate(Tick.Initial), query));
            return Array.AsReadOnly(Array.ConvertAll(rows.ToArray(), row => row.Value));
        }
    }

    // ---- Transactions ----

    internal LiveTransaction CreateTransaction(Func<LiveTransaction, CancellationToken, Task>? persist)
    {
        var now = Options.TimeProvider.GetUtcNow();
        return new(this, Guid.CreateVersion7(now), now, persist);
    }

    internal void EnsureOpen(LiveTransaction transaction)
    {
        if (!transaction.BelongsTo(this))
            throw new InvalidOperationException("The transaction belongs to another database.");
        if (transaction.State != TransactionState.Open)
            throw new InvalidOperationException($"The transaction no longer accepts writes: its state is {transaction.State}.", transaction.Error);
    }

    internal void CommitTransaction(LiveTransaction transaction) => Commit(() =>
    {
        EnsureOpen(transaction);
        Submit(transaction);
    });

    /// <summary>Locked. Completes a transaction that concerns nobody else, or starts to send it.</summary>
    internal void Submit(LiveTransaction transaction)
    {
        if (transaction.Items.Count == 0 || (transaction.Persist is null && !transaction.Items.Exists(m => m.Owner.HasHandler(m.Kind))))
        {
            Complete(transaction);
            return;
        }
        transaction.State = TransactionState.Pending;
        transaction.IsDurable = Options.Storage is not null && !_storageCleared && transaction.Persist is null
            && transaction.Items.TrueForAll(m => m.Owner.IsDurable);

        // Two writes of the same row reach the server in order. Durable ones all do, because one can need the row that another inserted.
        FollowRows(transaction, t => t.State is TransactionState.Pending or TransactionState.Conflicted);
        if (transaction.IsDurable)
        {
            if (_lastDurable is not null)
                transaction.Predecessors.Add(_lastDurable);
            _lastDurable = transaction;
            _known.Add(transaction.Id);
        }
        Enlist(transaction);
    }

    /// <summary>Locked. Makes a transaction wait for those that wrote its rows before it.</summary>
    private static void FollowRows(LiveTransaction transaction, Func<LiveTransaction, bool> isBefore) =>
        transaction.RowPredecessors.AddRange(transaction.Collections.SelectMany(c => c.Predecessors(transaction)).Where(isBefore).Distinct());

    private void Enlist(LiveTransaction transaction)
    {
        _transactions.Add(transaction);
        if (transaction.State == TransactionState.Pending)
            Post(() => transaction.Processing = ProcessAsync(transaction));
        NotifyPending();
    }

    /// <summary>Locked.</summary>
    private void Complete(LiveTransaction transaction)
    {
        var rebased = new HashSet<LiveTransaction>();
        foreach (var collection in transaction.Collections)
            collection.Settle(transaction, rebased);
        StoreAgain(rebased);
        transaction.State = TransactionState.Completed;
        Forget(transaction);
        PostLast(transaction.Finish);
    }

    private void Forget(LiveTransaction transaction)
    {
        if (_transactions.Remove(transaction))
            NotifyPending();
    }

    private async Task ProcessAsync(LiveTransaction transaction)
    {
        try
        {
            if (transaction.IsDurable)
            {
                if (!transaction.IsRestored)
                    await StoreAsync(transaction).ConfigureAwait(false);
                await RestoreAsync().ConfigureAwait(false);
            }
            else
            {
                transaction.MarkStored();
            }
            if (!await WaitForPredecessorsAsync(transaction).ConfigureAwait(false))
            {
                transaction.Block();
                return;
            }
            if (!await SendAsync(transaction).ConfigureAwait(false))
                return;
        }
        catch (Exception error)
        {
            End(transaction, TransactionState.Failed, error);
            RefreshInBackground(transaction);
            return;
        }

        var accepted = Locked(() =>
        {
            transaction.IsSending = false;
            if (transaction.State != TransactionState.Pending)
                return false;
            transaction.SentAt = NextClock();
            return true;
        });
        if (!accepted)
        {
            // Rolled back while the request was on its way, and the server took it all the same.
            RefreshInBackground(transaction);
            return;
        }
        transaction.MarkSent();
        if (transaction.IsDurable)
            Observe(ForgetStoredAsync(transaction.Id));

        await Task.WhenAll(Locked(() => transaction.Collections.ToArray()).Select(c => c.RefreshAfterWriteAsync(transaction, _stopping.Token))).ConfigureAwait(false);
        if (!TryCommit(() => Complete(transaction)))
        {
            transaction.State = TransactionState.Completed;
            transaction.Finish();
        }
    }

    /// <summary>Returns false when the database went away while a transaction that wrote the same row was in conflict.</summary>
    private async Task<bool> WaitForPredecessorsAsync(LiveTransaction transaction)
    {
        var (before, sameRows) = Locked(() => (transaction.Predecessors.ToArray(), transaction.RowPredecessors.ToArray()));
        foreach (var predecessor in before)
            await predecessor.Passed.ConfigureAwait(false);
        var needsVersion = Locked(() => transaction.Collections.Any(c => c.HasVersionTags));
        foreach (var predecessor in sameRows)
        {
            await predecessor.Passed.ConfigureAwait(false);
            // It waits for the user, and this one with it. The others need not.
            if (!predecessor.Sent.IsCompleted)
                transaction.MarkPassed();
            await predecessor.Sent.ConfigureAwait(false);
            if (needsVersion)
                await predecessor.Persisted.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (predecessor.IsBlocked)
                return false;
        }
        return true;
    }

    /// <summary>Calls the handlers until they succeed. Returns false when the transaction was given up meanwhile, or waits for the user.</summary>
    private async Task<bool> SendAsync(LiveTransaction transaction)
    {
        var conflicts = 0;
        while (true)
        {
            var resume = Volatile.Read(ref _resume);
            IEngineCollection[] asked = [];
            var go = Locked(() =>
            {
                if (transaction.State != TransactionState.Pending || (_disposed && transaction.IsDurable))
                    return false;
                transaction.Attempts++;
                foreach (var collection in transaction.Collections)
                    collection.MarkSending(transaction);
                return transaction.IsSending = true;
            });
            if (!go)
            {
                // Given up meanwhile: End completes its tasks, with the reason. Only the end of the database leaves it pending.
                if (Locked(() => transaction.State == TransactionState.Pending))
                    transaction.Abandon();
                return false;
            }
            try
            {
                if (transaction.Persist is { } persist)
                {
                    await persist(transaction, transaction.Token).ConfigureAwait(false);
                }
                else
                {
                    foreach (var collection in Locked(() => transaction.Collections.ToArray()))
                        await collection.SendAsync(transaction, transaction.Token).ConfigureAwait(false);
                }
                return true;
            }
            catch (Exception error) when (!transaction.Token.IsCancellationRequested && LiveConflictException.Matches(error)
                && (asked = Locked(() => CollectionsToAsk(transaction))).Length > 0)
            {
                transaction.Error = error;
                switch (await ResolveAsync(transaction, asked, error).ConfigureAwait(false))
                {
                    case AfterConflict.Stop:
                        return false;
                    // A server that refuses the same thing again and again is not asked in a loop.
                    case AfterConflict.SendAgain when ++conflicts == 1:
                        continue;
                    // The database went away: only the storage can keep the write for later.
                    case AfterConflict.Wait when _stopping.IsCancellationRequested && !transaction.IsDurable:
                        throw;
                }
            }
            catch (Exception error) when (transaction.IsDurable && !transaction.Token.IsCancellationRequested && Options.ShouldRetry(error, transaction.Attempts))
            {
                TryCommit(() =>
                {
                    transaction.IsSending = false;
                    transaction.Error = error;
                    NotifyPending();
                });
            }
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(transaction.Token, _stopping.Token);
            try
            {
                await resume.WaitAsync(Backoff.Delay(transaction.Attempts, Options.MaxRetryDelay), Options.TimeProvider, waiting.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Rolled back or disposed: the next turn sees it.
            }
        }
    }

    /// <summary>Locked. The collections of the handler that failed, if they have an answer to a conflict.</summary>
    private static IEngineCollection[] CollectionsToAsk(LiveTransaction transaction) =>
        [.. (transaction.Persist is null && transaction.Sending is { } sending ? [sending.Collection] : transaction.Collections).Where(c => c.ResolvesConflicts)];

    private enum AfterConflict
    {
        /// <summary>The transaction ended, or waits for the user: this work must not send it, because another one may.</summary>
        Stop,

        SendAgain,

        /// <summary>The rows of the server could not be loaded.</summary>
        Wait,
    }

    /// <summary>Asks the app about the rows in conflict.</summary>
    private async Task<AfterConflict> ResolveAsync(LiveTransaction transaction, IEngineCollection[] collections, Exception error)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(transaction.Token, _stopping.Token);
        var kind = transaction.Persist is null ? transaction.Sending?.Kind : null;
        var resolutions = new List<ApplyResolution>();
        try
        {
            foreach (var collection in collections)
                resolutions.Add(await collection.AskAsync(transaction, kind, error, ending.Token).ConfigureAwait(false));
        }
        catch (Exception)
        {
            // No row to compare with for now, or the end of the transaction. The next turn sends it again, or stops.
            TryCommit(NotifyPending);
            return AfterConflict.Wait;
        }
        var next = AfterConflict.Stop;
        var committed = TryCommit(() =>
        {
            if (transaction.State != TransactionState.Pending)
                return;
            ApplyResolutions(transaction, resolutions, error);
            // Read in the lock: a handler of an event can resolve the conflict as soon as it is released.
            if (transaction.State == TransactionState.Pending)
                next = AfterConflict.SendAgain;
        });
        return committed ? next : AfterConflict.Wait;
    }

    /// <summary>Locked. Applies the decisions about the conflicts of a transaction, which then waits for the user, ends or is sent again.</summary>
    internal void ApplyResolutions(LiveTransaction transaction, IEnumerable<ApplyResolution> resolutions, Exception? error)
    {
        var (dependents, rebased) = (new HashSet<LiveTransaction>(), new HashSet<LiveTransaction>());
        var gaveUp = false;
        foreach (var apply in resolutions)
            gaveUp |= apply(dependents, rebased);

        if (transaction.Items.Exists(m => m.IsConflicted))
        {
            (transaction.State, transaction.IsSending) = (TransactionState.Conflicted, false);
            transaction.MarkPassed();
            rebased.Add(transaction);
        }
        else if (transaction.Items.Count == 0)
        {
            // Nothing is left to send: the app gave it up, or the server already has it.
            if (gaveUp)
            {
                End(transaction, TransactionState.RolledBack, null, rebased);
            }
            else
            {
                Complete(transaction);
                if (transaction.IsDurable)
                    Post(() => Observe(ForgetStoredAsync(transaction.Id)));
            }
        }
        else
        {
            if (transaction.State == TransactionState.Conflicted)
                Post(() => transaction.Processing = ProcessAsync(transaction));
            transaction.State = TransactionState.Pending;
            rebased.Add(transaction);
        }
        foreach (var dependent in dependents)
            End(dependent, TransactionState.Failed, new DependentTransactionException(error), rebased);
        StoreAgain(rebased);
        NotifyPending();
    }

    internal bool RollbackTransaction(LiveTransaction transaction)
    {
        var wasSending = Locked(() => transaction.IsSending);
        if (!End(transaction, TransactionState.RolledBack, null))
            return false;
        if (wasSending)
            RefreshInBackground(transaction);
        return true;
    }

    /// <summary>Undoes a transaction, with those that cannot stand without it.</summary>
    private bool End(LiveTransaction transaction, TransactionState state, Exception? error)
    {
        var done = false;
        var committed = TryCommit(() =>
        {
            var rebased = new HashSet<LiveTransaction>();
            done = End(transaction, state, error, rebased);
            StoreAgain(rebased);
        });
        if (!committed)
        {
            // Disposed: nobody sees the rows any more, but the caller may still await the result.
            (transaction.State, transaction.Error) = (state, error);
            transaction.Finish();
            if (transaction.IsDurable)
                Observe(ForgetStoredAsync(transaction.Id));
        }
        return done || !committed;
    }

    /// <summary>Locked.</summary>
    private bool End(LiveTransaction transaction, TransactionState state, Exception? error, HashSet<LiveTransaction> rebased)
    {
        var done = false;
        var queue = new Queue<(LiveTransaction Transaction, TransactionState State, Exception? Error)>([(transaction, state, error)]);
        while (queue.TryDequeue(out var next))
        {
            var ended = next.Transaction;
            if (ended.State is not (TransactionState.Open or TransactionState.Pending or TransactionState.Conflicted) || ended.SentAt > 0)
                continue;
            done = true;
            (ended.State, ended.Error) = (next.State, next.Error);
            var dependents = new HashSet<LiveTransaction>();
            foreach (var collection in ended.Collections)
                collection.Discard(ended, dependents, rebased);
            foreach (var dependent in dependents)
                queue.Enqueue((dependent, TransactionState.Failed, new DependentTransactionException(next.Error)));
            Forget(ended);
            PostLast(ended.Finish);
            if (ended.IsDurable)
                Post(() => Observe(ForgetStoredAsync(ended.Id)));
            if (ended.State == TransactionState.Failed)
                PostLast(() => TransactionFailed?.Invoke(this, ended));
        }
        return done;
    }

    /// <summary>Locked. Writes in the storage the transactions whose rows were computed again.</summary>
    internal void StoreAgain(IEnumerable<LiveTransaction> rebased)
    {
        foreach (var changed in rebased.Where(t => t is { IsDurable: true, State: TransactionState.Pending or TransactionState.Conflicted }))
            Post(() => Observe(StoreAsync(changed)));
    }

    /// <summary>After a failure nobody knows what the server kept.</summary>
    private void RefreshInBackground(LiveTransaction transaction)
    {
        foreach (var collection in Locked(() => transaction.Collections.ToArray()))
            Observe(collection.RefreshAfterWriteAsync(transaction, _stopping.Token));
    }

    /// <summary>Locked. Says that something changed in the transactions that wait.</summary>
    internal void NotifyPending() => Post(RaisePendingChanged);

    private void RaisePendingChanged() => PendingTransactionsChanged?.Invoke(this, EventArgs.Empty);

    // ---- Storage ----

    /// <summary>Uses the storage, one operation at a time, in the order of the calls.</summary>
    internal Task<TResult> UseStorageAsync<TResult>(Func<ILiveStorage, ValueTask<TResult>> use)
    {
        lock (_storageGate)
        {
            var task = RunAsync(_storageTail);
            _storageTail = task;
            return task;
        }

        async Task<TResult> RunAsync(Task previous)
        {
            // Always on another turn: a storage can be synchronous, and must not run in the lock or on the thread of the interface.
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ForceYielding);
            return _storageCleared ? default! : await use(Options.Storage!).ConfigureAwait(false);
        }
    }

    private async Task StoreAsync(LiveTransaction transaction)
    {
        var mutations = Locked(() => transaction.Items.ConvertAll(m => m.ToStored()));
        try
        {
            await UseStorageAsync(async storage =>
            {
                // Sent or given up since: it is about to be removed, or already was, and must not come back.
                if (Locked(() => transaction.SentAt > 0 || transaction.State is not (TransactionState.Pending or TransactionState.Conflicted)))
                    return false;
                await storage.SaveTransactionAsync(new(transaction.Id, transaction.CreatedAt, mutations), CancellationToken.None).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // A full disk must not keep the write from the server.
            ReportError(error);
        }
        transaction.MarkStored();
    }

    private Task<bool> ForgetStoredAsync(Guid id) => UseStorageAsync(async storage =>
    {
        await storage.RemoveTransactionAsync(id, CancellationToken.None).ConfigureAwait(false);
        return true;
    });

    /// <summary>Reads the transactions that the last run of the app did not send.</summary>
    /// <param name="again">Whether to look for new ones when it was already done: another tab may have been closed.</param>
    internal Task RestoreAsync(bool again = false)
    {
        if (Options.Storage is null)
            return Task.CompletedTask;
        lock (_gate)
            return _restored is null || (again && _restored.IsCompleted) ? _restored = LoadAsync() : _restored;

        async Task LoadAsync()
        {
            try
            {
                var stored = await UseStorageAsync(storage => storage.LoadTransactionsAsync(CancellationToken.None)).ConfigureAwait(false);
                TryCommit(() =>
                {
                    // Null when the storage was cleared.
                    _unclaimed.AddRange((stored ?? []).Where(s => _known.Add(s.Id)));
                    ClaimTransactions();
                });
            }
            catch (Exception error)
            {
                ReportError(error);
            }
        }
    }

    /// <summary>Locked. Takes the stored transactions whose collections exist. The others wait for <see cref="AddCollection"/>.</summary>
    private void ClaimTransactions()
    {
        if (_unclaimed.Count == 0)
            return;
        LiveTransaction? last = null;
        foreach (var stored in _unclaimed.ToArray())
        {
            if (!stored.Mutations.All(m => _collections.TryGetValue(m.Collection, out var c) && c.IsDurable))
                continue;
            _unclaimed.Remove(stored);
            var transaction = new LiveTransaction(this, stored.Id, stored.CreatedAt) { IsRestored = true, IsDurable = true, State = TransactionState.Pending };
            IEngineCollection? reading = null;
            try
            {
                foreach (var mutation in stored.Mutations)
                    (reading = _collections[mutation.Collection]).Restore(transaction, mutation);
            }
            catch (Exception error)
            {
                // It stays in the storage, unless the app says otherwise: a version of the app that can read it may come back.
                foreach (var collection in transaction.Collections.ToArray())
                    collection.Discard(transaction, [], []);
                var discarded = reading is { DiscardsUnreadableWrites: true };
                Post(() => ReportError(new InvalidDataException(
                    $"The stored transaction {stored.Id} cannot be read{(discarded ? " and was deleted" : "")}: {error.Message}", error)));
                if (discarded)
                    Post(() => Observe(ForgetStoredAsync(stored.Id)));
                continue;
            }
            transaction.MarkStored();
            if (transaction.Items.Exists(m => m.IsConflicted))
            {
                (transaction.State, transaction.Error) = (TransactionState.Conflicted, new LiveConflictException());
                transaction.MarkPassed();
            }
            FollowRows(transaction, t => t.IsRestored);
            if (last is not null)
                transaction.Predecessors.Add(last);
            last = transaction;
            Enlist(transaction);
            if (stored.IsOutdated)
                StoreAgain([transaction]);
        }
        if (last is null)
            return;
        // The writes of this run come after those of the last one.
        foreach (var transaction in _transactions.Where(t => t is { IsDurable: true, IsRestored: false, IsSending: false, SentAt: 0 }))
        {
            FollowRows(transaction, t => t.IsRestored);
            transaction.Predecessors.Add(last);
        }
        _lastDurable ??= last;
    }
}
