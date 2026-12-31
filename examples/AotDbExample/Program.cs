using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Klyroo.DB;
using Klyroo.DB.Sqlite;

// A console app published with NativeAOT: live queries, optimistic writes, and an outbox in SQLite that survives a restart. Exits with 1 when a check fails.

var file = Path.Combine(Path.GetTempPath(), $"klyroo-db-{Guid.NewGuid():N}.db");
var server = new Dictionary<Guid, Todo>();
var online = true;
var failures = 0;
try
{
    await using (var db = new AppDb(new() { Storage = new SqliteLiveStorage(file) }, server, () => online))
    {
        var ana = new User(1, "Ana");
        db.Users.InsertRange([ana, new(2, "Bo")]);

        using var open = (from todo in db.Todos
                          where !todo.Done
                          join user in db.Users on todo.UserId equals user.Id
                          orderby user.Name, todo.Title descending
                          select $"{user.Name}: {todo.Title}").Observe();
        using var perUser = (from todo in db.Todos
                             group todo by todo.UserId into g
                             select $"{g.Key}: {g.Count(t => t.Done)}/{g.Count}").Observe();
        using var withTodos = (from user in db.Users
                               join todo in db.Todos on user.Id equals todo.UserId into todos
                               select $"{user.Name}={todos.Count}").Observe();
        await open.WhenReadyAsync();

        var milk = new Todo(Guid.CreateVersion7(), "Buy milk", 1);
        await db.Todos.InsertRange([milk, new(Guid.CreateVersion7(), "Call Bo", 1), new(Guid.CreateVersion7(), "Rest", 2)]).Persisted;
        Check("join and orderby", ["Ana: Call Bo", "Ana: Buy milk", "Bo: Rest"], open.Rows);

        online = false;
        var offline = db.Todos.Update(milk.Id, t => t with { Done = true });
        Check("optimistic", ["Ana: Call Bo", "Bo: Rest"], open.Rows);
        Check("group by", ["1: 1/2", "2: 0/1"], perUser.Rows);
        Check("join into", ["Ana=2", "Bo=1"], withTodos.Rows);
        await offline.Stored;
        Check("not sent", [false], [server[milk.Id].Done]);
    }

    online = true;
    await using (var db = new AppDb(new() { Storage = new SqliteLiveStorage(file) }, server, () => online))
    {
        await db.Todos.PreloadAsync();
        await Task.WhenAll(db.PendingTransactions.Select(t => t.Persisted));
        Check("sent after a restart", [1], [server.Values.Count(t => t.Done)]);

        // A search, and the values of its result.
        var search = db.CreateParameter("Rest");
        var found = db.Todos.Where(search, (t, text) => t.Title.Contains(text, StringComparison.Ordinal));
        using var view = found.Select(t => t.Title).Observe();
        using var count = found.LiveCount().Observe();
        using var users = found.LiveSum(t => (decimal)t.UserId).Observe();
        search.Value = "B";
        Check("parameter", ["Buy milk", "Call Bo"], view.Rows.Order(StringComparer.Ordinal).ToArray());
        Check("live values", [2m, 2m], [count.Value, users.Value]);

        // Two queries one after the other, and the elements of a row: here, the words of a title.
        var words = from t in db.Todos.OrderBy(t => t.Title) from word in t.Title.Split(' ') select word;
        using var both = db.Todos.OrderByDescending(t => t.Title).Select(t => t.Title).Concat(words).Union(words).Observe();
        Check("concat and select many", ["Rest", "Call Bo", "Buy milk", "Buy", "milk", "Call", "Bo"], both.Rows);
    }

    // An encrypted storage over the same file, a new version of the rows, changes since a cursor, and a write in conflict that waits for the user.
    online = false;
    var asked = new List<string?>();
    var key = RandomNumberGenerator.GetBytes(32);
    DeltaCollectionOptions<Todo, Guid> options = new()
    {
        Name = "todos",
        Key = t => t.Id,
        PersistWith = AppJson.Default.Todo,
        Retries = 0,
        SchemaVersion = 1,
        MigrateRow = (_, json) => json.Deserialize(AppJson.Default.Todo)! with { Title = "migrated" },
        FetchChanges = (since, _) =>
        {
            if (!online)
                throw new HttpRequestException("No network.");
            asked.Add(since);
            return Task.FromResult<SyncBatch<Todo, Guid>?>(new() { Upserts = since is null ? [.. server.Values] : [], Cursor = "1" });
        },
        OnUpdate = (m, _) => m.Rows.First().Title == "both" ? Task.CompletedTask : throw m.Conflict(m.Rows.First() with { Title = "theirs" }),
        OnConflict = (conflict, _) => Task.FromResult(conflict.DeferToUser()),
    };
    await using (var db = new LiveDb(new() { Storage = new EncodedLiveStorage(new SqliteLiveStorage(file), new AesGcmCodec(key)) }))
    {
        var todos = db.AddCollection(options);
        await todos.PreloadAsync();
        Check("migrated", [3], [todos.Where(t => t.Title == "migrated").ToList().Count]);
        online = true;
        await todos.RefreshAsync();
        var first = todos.OrderBy(t => t.Id).ToList()[0];
        var write = todos.Update(first.Id, t => t with { Title = "mine" });
        while (write.State != TransactionState.Conflicted)
            await Task.Delay(1);
    }
    await using (var db = new LiveDb(new() { Storage = new EncodedLiveStorage(new SqliteLiveStorage(file), new AesGcmCodec(key)) { AcceptsPlain = false } }))
    {
        db.BackgroundError += (_, error) => Check(error.Message, [true], [false]);
        var todos = db.AddCollection(options);
        await todos.PreloadAsync();
        await todos.RefreshAsync();
        Check("changes since the cursor of the last run", [null, "1"], [asked[0], asked[^1]]);
        var conflict = todos.Conflicts.Single();
        Check("conflict after a restart", ["mine", "theirs"], [conflict.Local!.Title, conflict.Server!.Title]);
        await conflict.Resolve(conflict.Merge(conflict.Server with { Title = "both" })).Persisted;
        Check("resolved", [0], [todos.Conflicts.Count]);
    }

    // One change in a sorted view of 100,000 rows.
    using (var db = new LiveDb())
    {
        var rows = db.AddCollection(new CollectionOptions<Todo, Guid>("rows", t => t.Id));
        var random = new Random(1);
        var all = Enumerable.Range(0, 100_000).Select(i => new Todo(Guid.CreateVersion7(), random.Next().ToString(), i % 100)).ToArray();
        rows.InsertRange(all);
        using var view = rows.Where(t => !t.Done).OrderBy(t => t.Title, StringComparer.Ordinal).Observe();
        for (var i = 0; i < 2_000; i++)
            rows.Update(all[random.Next(all.Length)].Id, t => t with { Title = random.Next().ToString() });
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < 2_000; i++)
            rows.Update(all[random.Next(all.Length)].Id, t => t with { Title = random.Next().ToString() });
        Console.WriteLine($"one update in a sorted view of 100,000 rows: {Stopwatch.GetElapsedTime(start).TotalMicroseconds / 2_000:F0} µs");
        Check("still sorted", view.Rows.Select(t => t.Title).Order(StringComparer.Ordinal).ToArray(), view.Rows.Select(t => t.Title).ToArray());
    }
}
finally
{
    foreach (var path in (string[])[file, file + "-wal", file + "-shm"])
        File.Delete(path);
}
Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} checks failed.");
return failures == 0 ? 0 : 1;

void Check<T>(string what, IReadOnlyList<T> expected, IReadOnlyList<T> actual)
{
    var ok = expected.SequenceEqual(actual);
    failures += ok ? 0 : 1;
    Console.WriteLine(ok ? $"ok   {what}" : $"FAIL {what}: expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
}

internal sealed record Todo(Guid Id, string Title, int UserId, bool Done = false);

internal sealed record User(int Id, string Name);

[JsonSerializable(typeof(Todo))]
internal sealed partial class AppJson : JsonSerializerContext;

internal sealed class AppDb : LiveDb
{
    public AppDb(LiveDbOptions options, Dictionary<Guid, Todo> server, Func<bool> online) : base(options)
    {
        Users = AddCollection(new CollectionOptions<User, int>("users", u => u.Id));
        Todos = AddCollection(new QueryCollectionOptions<Todo, Guid>
        {
            Name = "todos",
            Key = t => t.Id,
            Fetch = _ => Send<IEnumerable<Todo>?>(() => [.. server.Values]),
            OnInsert = Save,
            OnUpdate = Save,
            PersistWith = AppJson.Default.Todo,
        });

        Task Save(MutationContext<Todo, Guid> m, CancellationToken cancellationToken) => Send(() =>
        {
            foreach (var row in m.Rows)
                server[row.Id] = row;
            return true;
        });

        async Task<T> Send<T>(Func<T> request)
        {
            await Task.Yield();
            return online() ? request() : throw new HttpRequestException("No network.");
        }
    }

    public LiveCollection<User, int> Users { get; }

    public LiveCollection<Todo, Guid> Todos { get; }
}

/// <summary>The codec of the guide "Encrypt what is stored".</summary>
internal sealed class AesGcmCodec(byte[] key) : ILiveStorageCodec
{
    private const int Nonce = 12;
    private const int Tag = 16;

    public ValueTask<byte[]> EncodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken)
    {
        var stored = new byte[Nonce + Tag + payload.Length];
        var nonce = stored.AsSpan(0, Nonce);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, Tag);
        aes.Encrypt(nonce, payload.Span, stored.AsSpan(Nonce + Tag), stored.AsSpan(Nonce, Tag), Encoding.UTF8.GetBytes(context));
        return new(stored);
    }

    public ValueTask<byte[]> DecodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken)
    {
        if (payload.Length < Nonce + Tag)
            throw new CryptographicException("The payload is too short.");
        var stored = payload.Span;
        var json = new byte[stored.Length - Nonce - Tag];
        using var aes = new AesGcm(key, Tag);
        aes.Decrypt(stored[..Nonce], stored[(Nonce + Tag)..], stored.Slice(Nonce, Tag), json, Encoding.UTF8.GetBytes(context));
        return new(json);
    }
}
