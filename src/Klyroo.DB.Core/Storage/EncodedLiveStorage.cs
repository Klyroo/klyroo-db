using System.Buffers.Text;
using System.Text;

namespace Klyroo.DB;

/// <summary>
/// Passes the rows and the waiting writes of another storage through an <see cref="ILiveStorageCodec"/>:
/// <c>new EncodedLiveStorage(new SqliteLiveStorage(path), codec)</c>.
/// </summary>
/// <remarks>
/// Only the content of the rows is encoded. The names of the collections, the keys of the rows, the kinds and the dates of the writes stay as they are, because the
/// storage needs them. If a key says too much, an e-mail address for example, give its hash with <see cref="CollectionOptions{T,TKey}.KeyText"/>.
/// </remarks>
/// <param name="storage">The storage to write to. It is disposed with this one.</param>
/// <param name="codec">The codec. It is not disposed.</param>
public sealed class EncodedLiveStorage(ILiveStorage storage, ILiveStorageCodec codec) : ILiveStorage
{
    // What is stored stays a JSON text, for the storages that read it: a string, with this mark. Base64Url has no character that JSON escapes.
    private const string Prefix = "\"klyroo:1:";

    private readonly ILiveStorage _storage = storage ?? throw new ArgumentNullException(nameof(storage));
    private readonly ILiveStorageCodec _codec = codec ?? throw new ArgumentNullException(nameof(codec));

    /// <summary>
    /// Whether rows and writes stored without a codec are read, then encoded in their place: what an app has on its devices when it starts to use one. The default
    /// is <see langword="true"/>. With <see langword="false"/> they cannot be read, so nobody can add a row to the storage without the key.
    /// </summary>
    public bool AcceptsPlain { get; init; } = true;

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<StoredRow>> LoadRowsAsync(string collection, CancellationToken cancellationToken)
    {
        var rows = await _storage.LoadRowsAsync(collection, cancellationToken).ConfigureAwait(false);
        var decoded = new List<StoredRow>(rows.Count);
        foreach (var row in rows)
        {
            if (row.Unreadable is not null)
            {
                decoded.Add(row);
                continue;
            }
            try
            {
                decoded.Add(IsEncoded(row.Json)
                    ? row with { Json = await DecodeAsync(row.Json, RowContext(collection, row.Key), cancellationToken).ConfigureAwait(false) }
                    : row with { Json = Plain(row.Json), IsOutdated = true });
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                decoded.Add(row with { Unreadable = error });
            }
        }
        return decoded;
    }

    /// <inheritdoc/>
    public async ValueTask SaveRowsAsync(string collection, IReadOnlyList<StoredRow> upserts, IReadOnlyList<string> deletes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(upserts);
        var encoded = new List<StoredRow>(upserts.Count);
        foreach (var row in upserts)
            encoded.Add(row with { Json = await EncodeAsync(row.Json, RowContext(collection, row.Key), cancellationToken).ConfigureAwait(false) });
        await _storage.SaveRowsAsync(collection, encoded, deletes, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<StoredTransaction>> LoadTransactionsAsync(CancellationToken cancellationToken)
    {
        var transactions = await _storage.LoadTransactionsAsync(cancellationToken).ConfigureAwait(false);
        var decoded = new List<StoredTransaction>(transactions.Count);
        foreach (var transaction in transactions)
        {
            var outdated = transaction.IsOutdated;
            var mutations = new List<StoredMutation>(transaction.Mutations.Count);
            foreach (var mutation in transaction.Mutations)
            {
                if (mutation.Unreadable is not null)
                {
                    mutations.Add(mutation);
                    continue;
                }
                try
                {
                    mutations.Add(await EachAsync(transaction.Id, mutations.Count, mutation, async (json, context) =>
                    {
                        if (IsEncoded(json))
                            return await DecodeAsync(json, context, cancellationToken).ConfigureAwait(false);
                        outdated = true;
                        return Plain(json);
                    }).ConfigureAwait(false));
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                {
                    mutations.Add(mutation with { Unreadable = error });
                }
            }
            decoded.Add(transaction with { Mutations = mutations, IsOutdated = outdated });
        }
        return decoded;
    }

    /// <inheritdoc/>
    public async ValueTask SaveTransactionAsync(StoredTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var mutations = new List<StoredMutation>(transaction.Mutations.Count);
        foreach (var mutation in transaction.Mutations)
        {
            mutations.Add(await EachAsync(transaction.Id, mutations.Count, mutation, (json, context) => EncodeAsync(json, context, cancellationToken))
                .ConfigureAwait(false));
        }
        await _storage.SaveTransactionAsync(transaction with { Mutations = mutations }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public ValueTask RemoveTransactionAsync(Guid id, CancellationToken cancellationToken) => _storage.RemoveTransactionAsync(id, cancellationToken);

    /// <inheritdoc/>
    public ValueTask ClearAsync(CancellationToken cancellationToken) => _storage.ClearAsync(cancellationToken);

    /// <summary>Closes the storage it writes to.</summary>
    /// <returns>A task that completes when it is closed.</returns>
    public ValueTask DisposeAsync() => _storage.DisposeAsync();

    private static string RowContext(string collection, string key) => $"row\n{collection}\n{key}";

    /// <summary>Applies a function to each row of a mutation.</summary>
    private static async ValueTask<StoredMutation> EachAsync(Guid id, int index, StoredMutation mutation, Func<string, string, ValueTask<string>> change)
    {
        return mutation with
        {
            Original = await ChangeAsync(mutation.Original, "original").ConfigureAwait(false),
            Modified = await ChangeAsync(mutation.Modified, "modified").ConfigureAwait(false),
            Server = await ChangeAsync(mutation.Server, "server").ConfigureAwait(false),
        };

        async ValueTask<string?> ChangeAsync(string? json, string part) =>
            json is null ? null : await change(json, $"write\n{id}\n{index}\n{mutation.Collection}\n{part}").ConfigureAwait(false);
    }

    private static bool IsEncoded(string json) => json.StartsWith(Prefix, StringComparison.Ordinal);

    private string Plain(string json) => AcceptsPlain ? json : throw new InvalidDataException("It was stored without a codec, and AcceptsPlain is false.");

    private async ValueTask<string> EncodeAsync(string json, string context, CancellationToken cancellationToken) =>
        $"{Prefix}{Base64Url.EncodeToString(await _codec.EncodeAsync(Encoding.UTF8.GetBytes(json), context, cancellationToken).ConfigureAwait(false))}\"";

    private async ValueTask<string> DecodeAsync(string json, string context, CancellationToken cancellationToken) =>
        Encoding.UTF8.GetString(await _codec.DecodeAsync(Base64Url.DecodeFromChars(json.AsSpan()[Prefix.Length..^1]), context, cancellationToken).ConfigureAwait(false));
}
