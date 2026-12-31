namespace Klyroo.DB;

/// <summary>
/// The views of a component: it renders the component when one of them changes, and disposes them together. <see cref="LiveComponentBase"/> has one; create one
/// yourself in a component that already has another base class: <c>new LiveScope(() =&gt; InvokeAsync(StateHasChanged))</c>.
/// </summary>
/// <param name="render">Renders the component. It is called from any thread, and never again before it completes: the changes that come meanwhile make one more render.</param>
public sealed class LiveScope(Func<Task> render) : IDisposable
{
    // At most one render runs, and one more follows it whatever the number of changes in between: a fast stream cannot fill the queue of the renderer.
    private const int Idle = 0, Rendering = 1, Changed = 2;

    private readonly Lock _gate = new();
    private readonly List<IDisposable> _views = [];
    private volatile bool _disposed;
    private int _state;

    /// <summary>Observes a query until the scope is disposed.</summary>
    /// <typeparam name="T">The type of the rows.</typeparam>
    /// <param name="query">The query.</param>
    /// <returns>The view.</returns>
    public LiveView<T> Observe<T>(LiveQuery<T> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var view = query.Observe();
        view.Changed += (_, _) => Render();
        return Keep(view);
    }

    /// <summary>Observes a count, a sum or another value until the scope is disposed.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="scalar">The description of the value: <c>todos.Where(t =&gt; !t.Done).LiveCount()</c>.</param>
    /// <returns>The value.</returns>
    public LiveValue<T> Observe<T>(LiveScalar<T> scalar)
    {
        ArgumentNullException.ThrowIfNull(scalar);
        var value = scalar.Observe();
        value.Changed += (_, _) => Render();
        return Keep(value);
    }

    private TView Keep<TView>(TView view) where TView : IDisposable
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _views.Add(view);
                return view;
            }
        }
        view.Dispose();
        throw new ObjectDisposedException(nameof(LiveScope));
    }

    /// <summary>
    /// Observes another query in place of a view, when the query itself changes: another order, another join. For a value that changes, a search or a page, a
    /// <see cref="LiveParameter{T}"/> keeps the view. The old view is disposed.
    /// </summary>
    /// <typeparam name="T">The type of the rows.</typeparam>
    /// <param name="view">The view to replace, or <see langword="null"/> the first time.</param>
    /// <param name="query">The query.</param>
    public void Observe<T>([System.Diagnostics.CodeAnalysis.NotNull] ref LiveView<T>? view, LiveQuery<T> query)
    {
        var old = view;
        // The new view first: the collections they share never stop.
        view = Observe(query);
        if (old is null)
            return;
        lock (_gate)
            _views.Remove(old);
        old.Dispose();
    }

    /// <summary>Disposes the views.</summary>
    public void Dispose()
    {
        IDisposable[] views;
        lock (_gate)
        {
            _disposed = true;
            views = [.. _views];
            _views.Clear();
        }
        foreach (var view in views)
            view.Dispose();
    }

    private void Render()
    {
        if (!_disposed && Interlocked.Exchange(ref _state, Changed) == Idle)
            _ = RenderAsync();
    }

    private async Task RenderAsync()
    {
        try
        {
            // Another turn, so that several collections loaded together make one render.
            await Task.Yield();
            do
            {
                Interlocked.Exchange(ref _state, Rendering);
                if (_disposed)
                    return;
                await render().ConfigureAwait(false);
            }
            while (Interlocked.CompareExchange(ref _state, Idle, Rendering) == Changed);
        }
        catch
        {
            Interlocked.Exchange(ref _state, Idle);
            throw;
        }
    }
}
