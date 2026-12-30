using System.Diagnostics;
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
