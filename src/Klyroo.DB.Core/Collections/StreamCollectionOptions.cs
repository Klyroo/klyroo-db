namespace Klyroo.DB;

/// <summary>
/// A collection pushed by a server over one long connection: SignalR streaming, server-sent events, gRPC streaming, a WebSocket. Anything that gives an
/// <see cref="IAsyncEnumerable{T}"/> fits. When the stream ends or fails, it is opened again after a growing delay.
/// </summary>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public class StreamCollectionOptions<T, TKey> : CollectionOptions<T, TKey> where TKey : notnull
{
    /// <summary>
    /// Opens the stream: <c>ct =&gt; hub.StreamAsync&lt;SyncBatch&lt;Todo, Guid&gt;&gt;("Todos", ct)</c>. Send a snapshot first on every connection, even an
    /// empty one, then every change, those of this client included.
    /// </summary>
    public required Func<CancellationToken, IAsyncEnumerable<SyncBatch<T, TKey>>> Connect { get; init; }

    /// <summary>The longest delay before the stream is opened again. The default is 30 seconds.</summary>
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <inheritdoc/>
    protected internal override CollectionSource<T, TKey>? CreateSource() => new StreamSource<T, TKey>(this);
}

internal sealed class StreamSource<T, TKey>(StreamCollectionOptions<T, TKey> options) : CollectionSource<T, TKey> where TKey : notnull
{
    private volatile Signal _wake = new();

    protected internal override void Resume() => _wake.Set();

    protected internal override async Task RunAsync(CollectionSync<T, TKey> sync, CancellationToken cancellationToken)
    {
        for (var failures = 1; ; failures++)
        {
            var wake = _wake = new();
            Exception error;
            try
            {
                var point = sync.BeginSnapshot();
                await foreach (var batch in options.Connect(cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    failures = 1;
                    if (batch.IsSnapshot)
                        sync.Replace(batch.Upserts, point);
                    else
                        sync.Apply(batch);
                }
                error = new EndOfStreamException($"The stream of the collection \"{options.Name}\" ended.");
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                error = exception;
            }
            cancellationToken.ThrowIfCancellationRequested();
            sync.Fail(error);
            await wake.WaitAsync(Backoff.Delay(failures, options.MaxReconnectDelay), sync.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
    }
}
