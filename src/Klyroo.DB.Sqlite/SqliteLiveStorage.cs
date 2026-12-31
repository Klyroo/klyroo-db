using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Klyroo.DB.Sqlite;

/// <summary>
/// Keeps the rows and the waiting writes of a <see cref="LiveDb"/> in a SQLite file. Use one file per user, and one database at a time per file.
/// </summary>
public sealed class SqliteLiveStorage : ILiveStorage
{
    // 1: 0.1.0-preview.4. 2: Rows.Version.
    private const int SchemaVersion = 2;

    private readonly string _connectionString;
    private SqliteConnection? _connection;

    /// <summary>Creates a storage. The file is created on first use, with its folder.</summary>
    /// <param name="path">
    /// The path of the file. In a .NET MAUI app: <c>Path.Combine(FileSystem.AppDataDirectory, "app.db")</c>.
    /// </param>
    public SqliteLiveStorage(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = path;
        // No pool: the storage has one connection, and closing it must release the file.
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
    }

    /// <summary>The path of the file.</summary>
    public string Path { get; }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<StoredRow>> LoadRowsAsync(string collection, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = Command("SELECT Key, Json, Version FROM Rows WHERE Collection = $collection ORDER BY Seq", ("$collection", collection));
        using var reader = command.ExecuteReader();
        var rows = new List<StoredRow>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), reader.GetString(1)) { Version = reader.GetInt32(2) });
        return ValueTask.FromResult<IReadOnlyList<StoredRow>>(rows);
    }

    /// <inheritdoc/>
    public ValueTask SaveRowsAsync(string collection, IReadOnlyList<StoredRow> upserts, IReadOnlyList<string> deletes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(upserts);
        ArgumentNullException.ThrowIfNull(deletes);
        cancellationToken.ThrowIfCancellationRequested();
        using var transaction = Open().BeginTransaction();
        if (deletes.Count > 0)
        {
            using var delete = Command("DELETE FROM Rows WHERE Collection = $collection AND Key = $key", ("$collection", collection), ("$key", ""));
            foreach (var key in deletes)
            {
                delete.Parameters["$key"].Value = key;
                delete.ExecuteNonQuery();
            }
        }
        if (upserts.Count > 0)
        {
            using var upsert = Command(
                """
                INSERT INTO Rows (Collection, Key, Json, Version) VALUES ($collection, $key, $json, $version)
                ON CONFLICT (Collection, Key) DO UPDATE SET Json = excluded.Json, Version = excluded.Version
                """,
                ("$collection", collection), ("$key", ""), ("$json", ""), ("$version", 0));
            foreach (var row in upserts)
            {
                upsert.Parameters["$key"].Value = row.Key;
                upsert.Parameters["$json"].Value = row.Json;
                upsert.Parameters["$version"].Value = row.Version;
                upsert.ExecuteNonQuery();
            }
        }
        transaction.Commit();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<StoredTransaction>> LoadTransactionsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = Command("SELECT Json FROM Transactions ORDER BY Seq");
        using var reader = command.ExecuteReader();
        var transactions = new List<StoredTransaction>();
        while (reader.Read())
            transactions.Add(JsonSerializer.Deserialize(reader.GetString(0), LiveStorageJsonContext.Default.StoredTransaction)!);
        return ValueTask.FromResult<IReadOnlyList<StoredTransaction>>(transactions);
    }

    /// <inheritdoc/>
    public ValueTask SaveTransactionAsync(StoredTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();
        using var command = Command(
            "INSERT INTO Transactions (Id, Json) VALUES ($id, $json) ON CONFLICT (Id) DO UPDATE SET Json = excluded.Json",
            ("$id", transaction.Id.ToString()), ("$json", JsonSerializer.Serialize(transaction, LiveStorageJsonContext.Default.StoredTransaction)));
        command.ExecuteNonQuery();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask RemoveTransactionAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = Command("DELETE FROM Transactions WHERE Id = $id", ("$id", id.ToString()));
        command.ExecuteNonQuery();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask ClearAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = Command("DELETE FROM Rows; DELETE FROM Transactions;");
        command.ExecuteNonQuery();
        return ValueTask.CompletedTask;
    }

    /// <summary>Closes the file.</summary>
    /// <returns>A completed task.</returns>
    public ValueTask DisposeAsync()
    {
        _connection?.Dispose();
        _connection = null;
        return ValueTask.CompletedTask;
    }

    private SqliteCommand Command(string text, params ReadOnlySpan<(string Name, object Value)> parameters)
    {
        var command = Open().CreateCommand();
        command.CommandText = text;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    private SqliteConnection Open()
    {
        if (_connection is not null)
            return _connection;
        if (System.IO.Path.GetDirectoryName(Path) is { Length: > 0 } folder)
            Directory.CreateDirectory(folder);
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            var version = (long)command.ExecuteScalar()!;
            if (version > SchemaVersion)
                throw new InvalidOperationException($"The file {Path} was written by a more recent version of Klyroo.DB.Sqlite.");
            // Write-ahead logging: a commit is one append, and a crash never leaves half a transaction.
            command.CommandText = "PRAGMA journal_mode = WAL";
            command.ExecuteNonQuery();
            if (version < SchemaVersion)
            {
                // All or nothing: a crash in the middle leaves the file at the version it had.
                using var upgrade = connection.BeginTransaction();
                command.Transaction = upgrade;
                command.CommandText = $"""
                    CREATE TABLE IF NOT EXISTS Rows (Seq INTEGER PRIMARY KEY, Collection TEXT NOT NULL, Key TEXT NOT NULL, Json TEXT NOT NULL, UNIQUE (Collection, Key));
                    CREATE TABLE IF NOT EXISTS Transactions (Seq INTEGER PRIMARY KEY AUTOINCREMENT, Id TEXT NOT NULL UNIQUE, Json TEXT NOT NULL);
                    ALTER TABLE Rows ADD COLUMN Version INTEGER NOT NULL DEFAULT 0;
                    PRAGMA user_version = {SchemaVersion};
                    """;
                command.ExecuteNonQuery();
                upgrade.Commit();
            }
        }
        catch
        {
            connection.Dispose();
            throw;
        }
        return _connection = connection;
    }
}
