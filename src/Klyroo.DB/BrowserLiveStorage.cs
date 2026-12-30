using System.Text.Json;
using Microsoft.JSInterop;

// BL0016 asks for a try/catch around each call. An error of the storage must reach the LiveDb, which reports it and still sends the write: swallowed here,
// it would lose data without a word.
#pragma warning disable BL0016

namespace Klyroo.DB;

/// <summary>
/// Keeps the rows and the waiting writes of a <see cref="LiveDb"/> in the IndexedDB of the browser. For Blazor WebAssembly, and for a .NET MAUI Blazor Hybrid app that
/// does not use <c>Klyroo.DB.Sqlite</c>. Several tabs can share it: a waiting write is sent by the tab that made it, or by the next one to open or to resume when that tab is gone.
/// </summary>
/// <remarks>
/// Not for Blazor Server: the database is on the server there, and an app that loses the connection has nothing left to run.
/// </remarks>
/// <param name="js">The JavaScript runtime.</param>
/// <param name="name">The name of the storage. Use one per user, with the id of the user in it.</param>
public sealed class BrowserLiveStorage(IJSRuntime js, string name) : ILiveStorage
{
    internal const string ModulePath = "./_content/Klyroo.DB/klyroo-db.js";

    private IJSObjectReference? _module;
    private IJSObjectReference? _storage;

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<StoredRow>> LoadRowsAsync(string collection, CancellationToken cancellationToken)
    {
        var storage = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // JSON text both ways: the serializer of the interop uses reflection, which a trimmed app does not support for these types.
        var json = await storage.InvokeAsync<string>("loadRows", cancellationToken, collection).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, LiveStorageJsonContext.Default.StoredRowArray)!;
    }

    /// <inheritdoc/>
    public async ValueTask SaveRowsAsync(string collection, IReadOnlyList<StoredRow> upserts, IReadOnlyList<string> deletes, CancellationToken cancellationToken)
    {
        var storage = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var json = JsonSerializer.Serialize([.. upserts], LiveStorageJsonContext.Default.StoredRowArray);
        await storage.InvokeVoidAsync("saveRows", cancellationToken, collection, json, deletes.ToArray()).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<StoredTransaction>> LoadTransactionsAsync(CancellationToken cancellationToken)
    {
        var storage = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var json = await storage.InvokeAsync<string>("loadTransactions", cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, LiveStorageJsonContext.Default.StoredTransactionArray)!;
    }

    /// <inheritdoc/>
    public async ValueTask SaveTransactionAsync(StoredTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var storage = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(transaction, LiveStorageJsonContext.Default.StoredTransaction);
        await storage.InvokeVoidAsync("saveTransaction", cancellationToken, transaction.Id.ToString(), json).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask RemoveTransactionAsync(Guid id, CancellationToken cancellationToken)
    {
        var storage = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await storage.InvokeVoidAsync("removeTransaction", cancellationToken, id.ToString()).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask ClearAsync(CancellationToken cancellationToken)
    {
        var storage = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await storage.InvokeVoidAsync("clear", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes the storage.</summary>
    /// <returns>A task that completes when it is closed.</returns>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_storage is not null)
            {
                await _storage.InvokeVoidAsync("close").ConfigureAwait(false);
                await _storage.DisposeAsync().ConfigureAwait(false);
            }
            if (_module is not null)
                await _module.DisposeAsync().ConfigureAwait(false);
        }
        catch (JSDisconnectedException)
        {
            // The page is gone, and the connection with it.
        }
    }

    // The database makes one call at a time, so there is no race on the fields.
    private async ValueTask<IJSObjectReference> OpenAsync(CancellationToken cancellationToken)
    {
        _module ??= await js.InvokeAsync<IJSObjectReference>("import", cancellationToken, ModulePath).ConfigureAwait(false);
        return _storage ??= await _module.InvokeAsync<IJSObjectReference>("open", cancellationToken, name).ConfigureAwait(false);
    }
}
