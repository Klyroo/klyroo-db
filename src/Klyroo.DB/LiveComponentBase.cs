using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;

namespace Klyroo.DB;

/// <summary>
/// The base of a component that shows live queries: it renders when their rows change, and stops them when it is removed. Call <see cref="Observe{T}(LiveQuery{T})"/> in
/// <c>OnInitialized</c>.
/// </summary>
public abstract class LiveComponentBase : ComponentBase, IDisposable
{
    private readonly LiveScope _scope;

    /// <summary>Creates the component.</summary>
    protected LiveComponentBase() => _scope = new(() => InvokeAsync(StateHasChanged));

    /// <summary>Observes a query for the life of the component.</summary>
    /// <typeparam name="T">The type of the rows.</typeparam>
    /// <param name="query">The query.</param>
    /// <returns>The view. The component disposes it.</returns>
    protected LiveView<T> Observe<T>(LiveQuery<T> query) => _scope.Observe(query);

    /// <summary>Observes a count, a sum or another value for the life of the component.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="scalar">The description of the value: <c>todos.Where(t =&gt; !t.Done).LiveCount()</c>.</param>
    /// <returns>The value. The component disposes it.</returns>
    protected LiveValue<T> Observe<T>(LiveScalar<T> scalar) => _scope.Observe(scalar);

    /// <summary>
    /// Observes another query in place of a view, when the query itself changes: another order, another join. For a value that changes, a search or a page, use a
    /// <see cref="LiveParameter{T}"/> instead.
    /// </summary>
    /// <typeparam name="T">The type of the rows.</typeparam>
    /// <param name="view">The field of the view, <see langword="null"/> the first time.</param>
    /// <param name="query">The query.</param>
    protected void Observe<T>([NotNull] ref LiveView<T>? view, LiveQuery<T> query) => _scope.Observe(ref view, query);

    /// <summary>Stops the views. Call the base method when you override it.</summary>
    /// <param name="disposing">Whether <see cref="Dispose()"/> was called.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
            _scope.Dispose();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
