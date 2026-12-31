using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Klyroo.DB;

/// <summary>
/// Calls <see cref="LiveDb.Resume"/> when the browser is online again, when the user comes back to the page and when a tab that had waiting writes is gone, so that
/// these writes leave at once and the rows are fresh. Put it once in the layout, in an interactive render mode. It shows nothing.
/// </summary>
public sealed class KlyDbConnection : ComponentBase, IAsyncDisposable
{
    private IJSObjectReference? _module;
    private IJSObjectReference? _listener;
    private DotNetObjectReference<KlyDbConnection>? _self;
    private bool _disposed;

    /// <summary>The database.</summary>
    [Parameter, EditorRequired] public LiveDb Db { get; set; } = default!;

    /// <summary>Whether to load again when the page becomes visible. The default is true.</summary>
    [Parameter] public bool RefreshOnFocus { get; set; } = true;

    [Inject] private IJSRuntime JS { get; set; } = default!;

    /// <summary>Called by the script.</summary>
    [JSInvokable]
    public void OnResume() => Db.Resume();

    /// <inheritdoc/>
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
            return;
        _self = DotNetObjectReference.Create(this);
        try
        {
            _module = await JS.InvokeAsync<IJSObjectReference>("import", BrowserLiveStorage.ModulePath);
            if (!_disposed)
                _listener = await _module.InvokeAsync<IJSObjectReference>("listen", _self, RefreshOnFocus);
        }
        catch (JSDisconnectedException)
        {
            // The page went away during its first render: there is nothing to listen to.
            return;
        }
        // Removed during one of the calls: what they returned came too late for DisposeAsync.
        if (_disposed)
            await DisposeAsync();
    }

    /// <summary>Stops listening.</summary>
    /// <returns>A task that completes when the page no longer calls the component.</returns>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        try
        {
            if (Interlocked.Exchange(ref _listener, null) is { } listener)
            {
                await listener.InvokeVoidAsync("dispose");
                await listener.DisposeAsync();
            }
            if (Interlocked.Exchange(ref _module, null) is { } module)
                await module.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
            // The page is gone, and its listeners with it.
        }
        _self?.Dispose();
    }
}
