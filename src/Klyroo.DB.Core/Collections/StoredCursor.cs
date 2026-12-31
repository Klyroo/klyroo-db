using System.Text.Json;

namespace Klyroo.DB;

/// <summary>
/// Where the cursor of a collection is kept: a row among its own rows, saved with them all or none, because a cursor that is ahead of the rows would hide changes for
/// ever. Used in the operations of the storage, one at a time.
/// </summary>
/// <remarks>
/// Two tabs can write the same rows, each with its own cursor. So every save, also one that does not move the cursor, replaces the cursor row it knows by one with
/// another key. A tab that did not see the last save leaves its own beside: two of them, or one without a value, say that the rows are a mix, and that the server
/// has to send them all.
/// </remarks>
internal sealed class StoredCursor(bool isUsed, int schemaVersion)
{
    // No key of an app starts like this.
    private const string Prefix = "\nklyroo:cursor:";

    private readonly List<string> _keys = [];
    private string? _value;
    private bool _isFrozen;

    /// <summary>Takes a stored row if it is a cursor.</summary>
    public bool Read(StoredRow row)
    {
        if (!row.Key.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        _keys.Add(row.Key);
        // Another version of the rows can have a property that only the server knows.
        _value = _keys.Count == 1 && row.Unreadable is null && row.Version == schemaVersion
            ? JsonSerializer.Deserialize(row.Json, LiveStorageJsonContext.Default.String) : null;
        return true;
    }

    /// <summary>The rows were read. Gives the cursor they go with, if there is one to trust.</summary>
    /// <param name="isComplete">Whether every row could be read. If not, those that stay in the storage may be deleted on the server without our knowing: no cursor is kept in this run.</param>
    public string? Open(bool isComplete)
    {
        if (!isComplete)
            (_value, _isFrozen) = (null, true);
        return isUsed ? _value : null;
    }

    public async ValueTask SaveAsync(ILiveStorage storage, string collection, List<StoredRow> upserts, List<string> deletes, string? cursor)
    {
        var value = _isFrozen ? _value : cursor;
        var key = Prefix + Guid.NewGuid().ToString("N");
        deletes.AddRange(_keys);
        if (isUsed)
            upserts.Add(new(key, JsonSerializer.Serialize(value, LiveStorageJsonContext.Default.String)) { Version = schemaVersion });
        try
        {
            await storage.SaveRowsAsync(collection, upserts, deletes, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The rows of this save are missing in the storage. The cursor stays before them until the next start, which asks for them again.
            _isFrozen = true;
            throw;
        }
        _keys.Clear();
        if (isUsed)
            _keys.Add(key);
        _value = value;
    }
}

/// <summary>A cursor of the server, and the clock of the database when it was received: 0 for the one of the last run.</summary>
internal readonly record struct CursorPoint(string? Value, long At);
