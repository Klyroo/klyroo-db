using System.Collections.ObjectModel;

namespace Klyroo.DB;

internal interface IEngineView
{
    IReadOnlyList<IEngineCollection> Sources { get; }

    /// <summary>Locked. Updates the rows and posts the event.</summary>
    void Apply(Tick tick);

    void RaiseStatusChanged();
}

/// <summary>What happened to a row of a view.</summary>
public enum RowChangeKind
{
    /// <summary>The row entered the view: it was inserted, or it now matches the query.</summary>
    Added,

    /// <summary>The row changed, or moved to another place.</summary>
    Updated,

    /// <summary>The row left the view.</summary>
    Removed,
}

/// <summary>The change of one row of a view.</summary>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <param name="Kind">What happened.</param>
/// <param name="Key">The identity of the row in the view: the key of the collection, or an object with a value equality for a join or a group.</param>
/// <param name="Previous">The row before. The default value when it was added.</param>
/// <param name="Current">The row now. The default value when it was removed.</param>
public readonly record struct RowChange<T>(RowChangeKind Kind, object Key, T? Previous, T? Current);

/// <summary>The argument of <see cref="LiveView{T}.Changed"/>.</summary>
/// <typeparam name="T">The type of the rows.</typeparam>
public sealed class LiveViewChangedEventArgs<T> : EventArgs
{
    internal LiveViewChangedEventArgs(IReadOnlyList<RowChange<T>> changes) => Changes = changes;

    /// <summary>The rows that changed, each once. Empty when only the status or the error of the view changed.</summary>
    public IReadOnlyList<RowChange<T>> Changes { get; }
}

/// <summary>
/// The rows of a query, kept up to date. A change of a collection updates the rows it concerns and does not run the query again, so the cost follows the size of
/// the change and not the size of the data.
/// </summary>
/// <typeparam name="T">The type of the rows.</typeparam>
public sealed class LiveView<T> : IEngineView, IDisposable
{
    private readonly LiveDb _db;
    private readonly Node<T> _node;
    private readonly SortedRows<T> _sorted = new();
    private Row<T>[]? _snapshot;
    private ReadOnlyCollection<T>? _rows;
    private Exception? _broken;

    /// <summary>Locked.</summary>
    internal LiveView(LiveDb db, LiveQuery<T> query)
    {
        (_db, Sources) = (db, query.Sources);
        _node = query.CreateNode();
        _sorted.Apply(_node.Evaluate(Tick.Initial));
    }

    /// <summary>
    /// Raised after the rows, the status or the error changed, outside the lock, on the thread that made the change. Events come one at a time and in order. Read
    /// <see cref="Rows"/> for the current state: it can already be more recent than the event.
    /// </summary>
    public event EventHandler<LiveViewChangedEventArgs<T>>? Changed;

    /// <summary>
    /// The rows now, in the order of the query. The list never changes: a change gives another list, so a component can compare references and a loop is safe on
    /// any thread.
    /// </summary>
    public ReadOnlyCollection<T> Rows => _db.Locked(() => _rows ??= Array.AsReadOnly(Array.ConvertAll(Snapshot(), row => row.Value)));

    /// <summary>The number of rows.</summary>
    public int Count => _db.Locked(() => _sorted.Count);

    /// <summary>
    /// <see cref="LiveStatus.Ready"/> when every collection of the query was loaded, <see cref="LiveStatus.Error"/> when one could not be, and
    /// <see cref="LiveStatus.Loading"/> otherwise.
    /// </summary>
    public LiveStatus Status => _db.Locked(() =>
        _broken is not null || Sources.Any(s => s.Status == LiveStatus.Error) ? LiveStatus.Error
        : Sources.All(s => s.Status == LiveStatus.Ready) ? LiveStatus.Ready : LiveStatus.Loading);

    /// <summary>
    /// The error of the first collection that has one, or of a lambda of the query. With <see cref="LiveStatus.Ready"/>, the rows are those of the last load that
    /// succeeded.
    /// </summary>
    public Exception? Error => _db.Locked(() => _broken ?? Sources.Select(s => s.Error).FirstOrDefault(e => e is not null));

    /// <inheritdoc cref="IEngineView.Sources"/>
    internal IReadOnlyList<IEngineCollection> Sources { get; }

    IReadOnlyList<IEngineCollection> IEngineView.Sources => Sources;

    /// <summary>Waits until every collection of the query was loaded once.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that fails with the error of the first load.</returns>
    public Task WhenReadyAsync(CancellationToken cancellationToken = default) =>
        Task.WhenAll(Sources.Select(s => s.Ready)).WaitAsync(cancellationToken);

    /// <summary>
    /// Gives a list for the native controls of .NET MAUI and WPF: it raises a collection event per row, on the thread of the interface. Call it on that thread.
    /// </summary>
    /// <param name="context">The thread that receives the events. By default, the one that calls the method.</param>
    /// <returns>The list. Dispose it to stop it; the view goes on.</returns>
    public LiveObservableList<T> ToObservableList(SynchronizationContext? context = null) => new(this, context ?? SynchronizationContext.Current);

    /// <summary>Stops the view. <see cref="Rows"/> keeps its last content.</summary>
    public void Dispose() => _db.RemoveView(this);

    /// <summary>The rows with their identity, in order.</summary>
    internal Row<T>[] CurrentRows() => _db.Locked(Snapshot);

    void IEngineView.RaiseStatusChanged() => Changed?.Invoke(this, new([]));

    void IEngineView.Apply(Tick tick)
    {
        if (_broken is not null)
            return;
        try
        {
            var changes = _node.Evaluate(tick);
            if (changes.Count == 0)
                return;
            _sorted.Apply(changes);
            (_snapshot, _rows) = (null, null);
            _db.Post(() => Raise(changes));
        }
        catch (Exception error)
        {
            // The operators are between two states: the view stops there, and the others go on.
            _broken = error;
            _db.Post(() => _db.ReportError(error));
            _db.Post(((IEngineView)this).RaiseStatusChanged);
        }
    }

    private void Raise(IReadOnlyList<Delta<T>> deltas)
    {
        if (Changed is not { } changed)
            return;
        var changes = new RowChange<T>[deltas.Count];
        for (var i = 0; i < changes.Length; i++)
        {
            var (old, @new) = deltas[i];
            changes[i] = old is null ? new(RowChangeKind.Added, @new!.Key, default, @new.Value)
                : @new is null ? new(RowChangeKind.Removed, old.Key, old.Value, default)
                : new(RowChangeKind.Updated, old.Key, old.Value, @new.Value);
        }
        changed(this, new(changes));
    }

    private Row<T>[] Snapshot() => _snapshot ??= _sorted.ToArray();
}
