using Microsoft.AspNetCore.Components;

namespace Klyroo.DB;

/// <summary>
/// Shows the rows of a live query. When they change, only this component renders, not the page around it.
/// </summary>
/// <typeparam name="T">The type of the rows.</typeparam>
public partial class KlyLive<T>
{
    private LiveQuery<T>? _query;
    private LiveView<T>? _view;

    /// <summary>
    /// The query. Another instance starts another view, so keep the query in a field: written in the markup, it would be a new one at each render of the page.
    /// </summary>
    [Parameter, EditorRequired] public LiveQuery<T> Query { get; set; } = default!;

    /// <summary>The content, from the rows.</summary>
    [Parameter] public RenderFragment<IReadOnlyList<T>>? ChildContent { get; set; }

    /// <summary>Shown during the first load.</summary>
    [Parameter] public RenderFragment? Loading { get; set; }

    /// <summary>Shown when there is no row. By default, the content with an empty list.</summary>
    [Parameter] public RenderFragment? Empty { get; set; }

    /// <summary>Shown when the first load failed. Rows that were loaded before an error stay on screen.</summary>
    [Parameter] public RenderFragment<Exception>? Failed { get; set; }

    /// <inheritdoc/>
    protected override void OnParametersSet()
    {
        ArgumentNullException.ThrowIfNull(Query);
        if (ReferenceEquals(_query, Query))
            return;
        _query = Query;
        Observe(ref _view, Query);
    }
}
