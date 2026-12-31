namespace Klyroo.DB;

/// <summary>
/// One value computed from a query: a count, a sum, the first row. It is a description, like <see cref="LiveQuery{T}"/>, until <see cref="Observe"/> turns it into a
/// <see cref="LiveValue{T}"/>.
/// </summary>
/// <typeparam name="T">The type of the value.</typeparam>
public sealed class LiveScalar<T>
{
    internal LiveScalar(LiveQuery<T> query) => Query = query;

    /// <summary>The query, whose result is always one row.</summary>
    internal LiveQuery<T> Query { get; }

    /// <summary>Starts to follow the value. It is right at once for the rows that are loaded, and changes with them until it is disposed.</summary>
    /// <returns>The value. Dispose it.</returns>
    public LiveValue<T> Observe() => new(Query.Observe());
}

/// <summary>A value kept up to date. A change of a row costs what the change costs: the other rows are not read again.</summary>
/// <typeparam name="T">The type of the value.</typeparam>
public sealed class LiveValue<T> : IDisposable
{
    private readonly LiveView<T> _view;

    internal LiveValue(LiveView<T> view)
    {
        _view = view;
        view.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Raised after the value, the status or the error changed, and not when a change of the rows gives an equal value. It is raised as
    /// <see cref="LiveView{T}.Changed"/> is.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>The value now. While <see cref="Status"/> is <see cref="LiveStatus.Loading"/>, it is the one of the rows that are there: 0 for a count, usually.</summary>
    public T Value => _view.Rows[0];

    /// <inheritdoc cref="LiveView{T}.Status"/>
    public LiveStatus Status => _view.Status;

    /// <inheritdoc cref="LiveView{T}.Error"/>
    public Exception? Error => _view.Error;

    /// <summary>Waits until every collection of the query was loaded once.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that fails with the error of the first load.</returns>
    public Task WhenReadyAsync(CancellationToken cancellationToken = default) => _view.WhenReadyAsync(cancellationToken);

    /// <summary>Stops following the rows. <see cref="Value"/> stays as it is.</summary>
    public void Dispose() => _view.Dispose();
}
