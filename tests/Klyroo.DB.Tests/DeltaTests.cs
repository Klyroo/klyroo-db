using System.Globalization;
using System.Text.Json;
using Klyroo.DB.Sqlite;

namespace Klyroo.DB.Tests;

public sealed class DeltaTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("klyroo-db-").FullName;
    private readonly MemoryLiveStorage _memory = new();
    private readonly List<Exception> _errors = [];

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>A server that numbers its changes and remembers what it deleted.</summary>
    private sealed class ChangeServer
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<int, (Todo? Row, int At)> _rows = [];
        private int _version;

        public ChangeServer(params Todo[] rows)
        {
            foreach (var row in rows)
                Set(row);
        }

        /// <summary>Each request: its cursor, and what it received.</summary>
        public List<string> Requests { get; } = [];

        public List<string> Log { get; } = [];

        /// <summary>The changes before this one are forgotten.</summary>
        public int Oldest { get; set; }

        public Func<Task> BeforeRead { get; set; } = () => Task.CompletedTask;

        /// <summary>What a request awaits after the server read its rows.</summary>
        public Func<Task> AfterRead { get; set; } = () => Task.CompletedTask;

        public Func<Task> BeforeSave { get; set; } = () => Task.CompletedTask;

        public bool Confirms { get; init; }

        public Todo[] Rows
        {
            get
            {
                lock (_gate)
                    return [.. _rows.Values.Where(r => r.Row is not null).Select(r => r.Row!).OrderBy(r => r.Id)];
            }
        }

        public void Set(Todo row)
        {
            lock (_gate)
                _rows[row.Id] = (row, ++_version);
        }

        public void Remove(int id)
        {
            lock (_gate)
                _rows[id] = (null, ++_version);
        }

        public async Task<SyncBatch<Todo, int>?> ChangesAsync(string? cursor, CancellationToken cancellationToken)
        {
            await BeforeRead();
            SyncBatch<Todo, int> batch;
            lock (_gate)
            {
                var since = cursor is null ? 0 : int.Parse(cursor, CultureInfo.InvariantCulture);
                var all = since < Oldest || cursor is null;
                var changes = _rows.Where(r => all || r.Value.At > since).ToList();
                batch = new()
                {
                    // As the first answer of a naive server, which does not say that it is everything.
                    IsSnapshot = all && cursor is not null,
                    Upserts = [.. changes.Where(c => c.Value.Row is not null).Select(c => c.Value.Row!)],
                    Deletes = all ? [] : [.. changes.Where(c => c.Value.Row is null).Select(c => c.Key)],
                    Cursor = $"{_version}",
                };
                lock (Requests)
                    Requests.Add($"{cursor ?? "all"}: {batch.Upserts.Count}+{batch.Deletes.Count}");
            }
            await AfterRead();
            return batch;
        }

        public async Task SaveAsync(MutationContext<Todo, int> m, CancellationToken cancellationToken)
        {
            await BeforeSave();
            foreach (var mutation in m.Mutations)
            {
                Log.Add($"{mutation.Kind} {mutation.Key}");
                if (mutation.Kind == MutationKind.Delete)
                    Remove(mutation.Key);
                else
                    Set(mutation.Modified!);
            }
            if (Confirms)
                m.Confirm();
        }

        public DeltaCollectionOptions<Todo, int> Collection(int version = 0) => new()
        {
            Name = "todos",
            Key = t => t.Id,
            FetchChanges = ChangesAsync,
            Retries = 0,
            PersistWith = TestJson.Default.Todo,
            SchemaVersion = version,
            MigrateRow = (_, json) => json.Deserialize(TestJson.Default.Todo)!,
            OnInsert = SaveAsync,
            OnUpdate = SaveAsync,
            OnDelete = SaveAsync,
        };
    }

    private LiveDb Open(ILiveStorage? storage)
    {
        var db = new LiveDb(new() { Storage = storage, TimeProvider = new ShortDelays() });
        db.BackgroundError += (_, e) => { lock (_errors) _errors.Add(e); };
        return db;
    }

    /// <summary>Opens the app, waits for its rows to be those of the server, and closes it.</summary>
    private async Task RunAsync(ChangeServer server, ILiveStorage? storage = null, int version = 0)
    {
        await using var db = Open(storage ?? _memory);
        var todos = db.AddCollection(server.Collection(version));
        await todos.RefreshAsync(Wait.Token).Soon();
        Assert.Equal(server.Rows, todos.OrderBy(t => t.Id).ToList());
    }

    [Fact]
    public async Task Only_the_changes_are_asked_for_also_after_a_restart()
    {
        var file = Path.Combine(_folder, "app.db");
        var server = new ChangeServer(new(1, "a"), new(2, "b"), new(3, "c"));
        await using (var db = Open(new SqliteLiveStorage(file)))
        {
            var todos = db.AddCollection(server.Collection());
            await todos.PreloadAsync(Wait.Token).Soon();
            server.Set(new(2, "b2"));
            server.Remove(3);
            await todos.RefreshAsync(Wait.Token).Soon();
            Assert.Equal([new Todo(1, "a"), new Todo(2, "b2")], todos.OrderBy(t => t.Id).ToList());
            await todos.RefreshAsync(Wait.Token).Soon();
        }
        server.Set(new(4, "d"));
        server.Remove(1);
        await using (var db = Open(new SqliteLiveStorage(file)))
        {
            var todos = db.AddCollection(server.Collection());
            using var view = todos.OrderBy(t => t.Id).Observe();
            await Wait.Until(() => view.Count == 2 && view.Rows[1].Id == 4);
            Assert.Equal([new Todo(2, "b2"), new Todo(4, "d")], view.Rows);
        }
        Assert.Equal(["all: 3+0", "3: 1+1", "5: 0+0", "5: 1+1"], server.Requests);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task A_server_that_forgot_the_cursor_sends_every_row()
    {
        var server = new ChangeServer(new(1, "a"), new(2, "b"));
        await RunAsync(server);
        server.Remove(1);
        server.Oldest = 3;
        await RunAsync(server);
        Assert.Equal(["all: 2+0", "2: 1+0"], server.Requests);
        Assert.Equal(new Todo(2, "b"), Assert.Single(server.Rows));
    }

    [Fact]
    public async Task A_write_becomes_the_row_of_the_server_without_a_flicker()
    {
        var server = new ChangeServer(new Todo(1, "a"));
        await using var db = Open(null);
        var todos = db.AddCollection(server.Collection());
        using var view = todos.OrderBy(t => t.Id).Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        var states = Wait.Record(view, t => $"{t.Title}{t.Votes}");
        await todos.Update(1, t => t with { Votes = 1 }).Persisted.Soon();
        await todos.Insert(new(2, "b")).Persisted.Soon();
        await todos.Delete(1).Persisted.Soon();
        Assert.Equal(["a0", "a1", "a1,b0", "b0"], states);
        Assert.Equal(["all: 1+0", "1: 1+0", "2: 1+0", "3: 0+1"], server.Requests);
        Assert.False(todos.IsPending(1) || todos.IsPending(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_that_comes_while_a_write_is_confirmed_is_not_lost(bool snapshot)
    {
        var server = new ChangeServer(new Todo(1, "a")) { Confirms = true };
        await using var db = Open(null);
        var todos = db.AddCollection(server.Collection());
        if (!snapshot)
            await todos.PreloadAsync(Wait.Token).Soon();
        else
            todos.ApplyFromServer(new() { Upserts = [new(1, "a")] });

        // The request waits at the door of the server while the write is accepted, then somebody else changes the row: the answer has it.
        var (atDoor, open) = (new TaskCompletionSource(), new TaskCompletionSource());
        server.BeforeRead = () => { atDoor.TrySetResult(); return open.Task; };
        var refresh = todos.RefreshAsync(Wait.Token);
        await atDoor.Task.Soon();
        await todos.Update(1, t => t with { Votes = 1 }).Persisted.Soon();
        server.Set(new(1, "theirs", Votes: 1));
        open.SetResult();
        await refresh.Soon();
        Assert.Equal(new Todo(1, "theirs", Votes: 1), todos[1]);

        // And the other way: the server had read the rows before the write.
        var (hasRead, answer) = (new TaskCompletionSource(), new TaskCompletionSource());
        server.AfterRead = () => { hasRead.TrySetResult(); return answer.Task; };
        server.Set(new(1, "older"));
        refresh = todos.RefreshAsync(Wait.Token);
        await hasRead.Task.Soon();
        var states = new List<string>();
        using var view = todos.Observe();
        view.Changed += (_, _) => states.Add(view.Rows[0].Title);
        await todos.Update(1, t => t with { Title = "mine" }).Persisted.Soon();
        answer.SetResult();
        await refresh.Soon();
        Assert.Equal("mine", todos[1].Title);
        Assert.DoesNotContain("older", states);
        Assert.Equal(server.Rows, todos.ToList());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_change_that_the_app_learns_before_the_end_of_its_own_write_is_not_lost(bool confirms, bool restart)
    {
        var server = new ChangeServer(new(1, "a"), new(2, "b")) { Confirms = confirms };
        if (restart)
        {
            await RunAsync(server);
            server.BeforeSave = () => throw new HttpRequestException("offline");
            await using var db = Open(_memory);
            var todos = db.AddCollection(server.Collection());
            await todos.PreloadAsync(Wait.Token).Soon();
            await todos.Update(1, t => t with { Votes = 1 }).Stored.Soon();
            // The request of a second write would hide that the one of the first failed.
            if (confirms)
                await todos.Insert(new(3, "c")).Stored.Soon();
        }
        await using (var db = Open(_memory))
        {
            // The server takes the first write, somebody else changes the row, and a request says it before the write is answered.
            var (taken, answer) = (new TaskCompletionSource(), new TaskCompletionSource());
            server.BeforeSave = () => Task.CompletedTask;
            var options = server.Collection();
            var todos = db.AddCollection(new DeltaCollectionOptions<Todo, int>
            {
                Name = options.Name,
                Key = options.Key,
                FetchChanges = options.FetchChanges,
                Retries = 0,
                PersistWith = options.PersistWith,
                OnInsert = SaveThenWait,
                OnUpdate = SaveThenWait,
            });
            await todos.PreloadAsync(Wait.Token).Soon();
            if (!restart)
            {
                todos.Update(1, t => t with { Votes = 1 });
                if (confirms)
                    todos.Insert(new(3, "c"));
            }
            await taken.Task.Soon();
            var writes = db.PendingTransactions.Select(t => t.Persisted).ToList();
            server.Set(new(1, "theirs", Votes: 1));
            await todos.RefreshAsync(Wait.Token).Soon();
            var failed = false;
            server.BeforeRead = () => failed ? Task.CompletedTask : throw new HttpRequestException($"offline {failed = true}");
            answer.SetResult();
            await Task.WhenAll(writes).Soon();
            // The request after the write fails: what the app sent stands for the row, and the cursor is already after the change of the other.
            await Wait.Until(() => { db.Resume(); return todos[1].Title == "theirs"; });
            await todos.RefreshAsync(Wait.Token).Soon();
            Assert.Equal(server.Rows, todos.OrderBy(t => t.Id).ToList());
            // The cursor went back to where it was, not to the start.
            Assert.Single(server.Requests, r => r.StartsWith("all", StringComparison.Ordinal));

            async Task SaveThenWait(MutationContext<Todo, int> m, CancellationToken cancellationToken)
            {
                await server.SaveAsync(m, cancellationToken);
                taken.TrySetResult();
                await answer.Task.Soon();
            }
        }
        await RunAsync(server);
    }

    [Fact]
    public async Task A_request_that_was_on_its_way_does_not_move_a_cursor_that_went_back()
    {
        var server = new ChangeServer(new Todo(1, "a"));
        await using var db = Open(null);
        var answer = new TaskCompletionSource();
        var todos = db.AddCollection(new DeltaCollectionOptions<Todo, int>
        {
            Name = "todos",
            Key = t => t.Id,
            FetchChanges = server.ChangesAsync,
            Retries = 0,
            OnUpdate = async (m, ct) =>
            {
                await server.SaveAsync(m, ct);
                await answer.Task.Soon();
                m.Confirm();
            },
        });
        await todos.PreloadAsync(Wait.Token).Soon();
        var write = todos.Update(1, t => t with { Votes = 1 });
        await Wait.Until(() => server.Rows[0].Votes == 1);
        server.Set(new(1, "theirs", Votes: 1));
        await todos.RefreshAsync(Wait.Token).Soon();

        server.Set(new(2, "b"));
        var (hasRead, open) = (new TaskCompletionSource(), new TaskCompletionSource());
        server.AfterRead = () => { hasRead.TrySetResult(); return open.Task; };
        var refresh = todos.RefreshAsync(Wait.Token);
        await hasRead.Task.Soon();
        answer.SetResult();
        await write.Persisted.Soon();
        open.SetResult();
        await refresh.Soon();
        await todos.RefreshAsync(Wait.Token).Soon();
        Assert.Equal(server.Rows, todos.OrderBy(t => t.Id).ToList());
    }

    [Fact]
    public async Task A_write_whose_first_answer_was_lost_goes_back_to_the_first_attempt()
    {
        var server = new ChangeServer(new Todo(1, "a"));
        var time = new ManualTime();
        await using var db = new LiveDb(new() { Storage = _memory, TimeProvider = time });
        var todos = db.AddCollection(new DeltaCollectionOptions<Todo, int>
        {
            Name = "todos",
            Key = t => t.Id,
            FetchChanges = server.ChangesAsync,
            Retries = 0,
            PersistWith = TestJson.Default.Todo,
            OnUpdate = async (m, ct) =>
            {
                // The server knows the write by its id: it does not do it twice, and answers as the first time.
                if (server.Log.Count == 0)
                {
                    await server.SaveAsync(m, ct);
                    throw new HttpRequestException("cut");
                }
                m.Confirm();
            },
        });
        await todos.PreloadAsync(Wait.Token).Soon();
        var write = todos.Update(1, t => t with { Votes = 1 });
        await Wait.Until(() => write.Error is not null);
        server.Set(new(1, "theirs", Votes: 1));
        await todos.RefreshAsync(Wait.Token).Soon();
        db.Resume();
        await write.Persisted.Soon();
        await todos.RefreshAsync(Wait.Token).Soon();
        Assert.Equal(server.Rows, todos.ToList());
    }

    [Fact]
    public async Task Another_version_of_the_rows_asks_for_them_all()
    {
        var server = new ChangeServer(new(1, "a"), new(2, "b"));
        await RunAsync(server);
        await RunAsync(server, version: 1);
        await RunAsync(server, version: 1);
        Assert.Equal(["all: 2+0", "all: 2+0", "2: 0+0"], server.Requests);
    }

    [Fact]
    public async Task A_row_that_cannot_be_read_is_asked_for_again()
    {
        var server = new ChangeServer(new(1, "a"), new(2, "b"));
        await RunAsync(server);
        await _memory.SaveRowsAsync("todos", [new("2", "{")], [], Wait.Token);
        await RunAsync(server);
        Assert.IsType<InvalidDataException>(Assert.Single(_errors));
        await RunAsync(server);
        await RunAsync(server);
        Assert.Equal(["all: 2+0", "all: 2+0", "all: 2+0", "2: 0+0"], server.Requests);
    }

    [Fact]
    public async Task Rows_that_could_not_be_stored_are_asked_for_again()
    {
        var server = new ChangeServer(new Todo(1, "a"));
        var storage = new FullDisk(_memory);
        await using (var db = Open(storage))
        {
            var todos = db.AddCollection(server.Collection());
            await todos.PreloadAsync(Wait.Token).Soon();
            await Wait.Until(() => storage.Saves == 1);
            server.Set(new(2, "b"));
            storage.IsFull = true;
            await todos.RefreshAsync(Wait.Token).Soon();
            await Wait.Until(() => storage.Saves == 2);
            storage.IsFull = false;
            // Stored, with a cursor that would hide the row before.
            server.Set(new(3, "c"));
            await todos.RefreshAsync(Wait.Token).Soon();
        }
        await Wait.Until(() => { lock (_errors) return _errors.Count > 0; });
        Assert.IsType<IOException>(Assert.Single(_errors));
        await RunAsync(server);
        Assert.Equal(["all: 1+0", "1: 1+0", "2: 1+0", "1: 2+0"], server.Requests);
    }

    [Fact]
    public async Task Two_tabs_that_store_the_same_rows_do_not_hide_a_change()
    {
        var server = new ChangeServer(new Todo(1, "a"));
        await RunAsync(server);
        await using (var a = Open(_memory))
        await using (var b = Open(_memory))
        {
            var (inA, inB) = (a.AddCollection(server.Collection()), b.AddCollection(server.Collection()));
            await inA.PreloadAsync(Wait.Token).Soon();
            await inB.PreloadAsync(Wait.Token).Soon();
            await a.UseStorageAsync(_ => ValueTask.FromResult(true)).Soon();
            server.Set(new(1, "a2"));
            await inA.RefreshAsync(Wait.Token).Soon();
            server.Set(new(1, "a3"));
            await inB.RefreshAsync(Wait.Token).Soon();
            await b.UseStorageAsync(_ => ValueTask.FromResult(true)).Soon();
            // The late save of a tab that is behind: the row goes back to a2 in the storage, and the cursor of the other tab is after a3.
            inA.ApplyFromServer(new() { Upserts = [new(1, "a2")] });
        }
        await RunAsync(server);
        await RunAsync(server);
        Assert.StartsWith("all", server.Requests[^2], StringComparison.Ordinal);
        Assert.StartsWith("3: 0+0", server.Requests[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_cursor_every_request_is_for_all_the_rows()
    {
        var asked = new List<string?>();
        await using var db = Open(_memory);
        var todos = db.AddCollection(new DeltaCollectionOptions<Todo, int>
        {
            Name = "todos",
            Key = t => t.Id,
            PersistWith = TestJson.Default.Todo,
            FetchChanges = (since, _) =>
            {
                asked.Add(since);
                return Task.FromResult<SyncBatch<Todo, int>?>(new() { Upserts = [new(asked.Count, "a")] });
            },
        });
        await todos.PreloadAsync(Wait.Token).Soon();
        await todos.RefreshAsync(Wait.Token).Soon();
        Assert.Equal([null, null], asked);
        Assert.Equal(2, Assert.Single(todos.ToList()).Id);
    }

    /// <summary>Random writes here and there, with requests that cross them, cuts and restarts: at the end, the app has the rows of the server.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public async Task The_app_ends_with_the_rows_of_the_server(int seed, bool confirms)
    {
        var random = new Random(seed);
        var server = new ChangeServer([.. Enumerable.Range(0, 10).Select(i => new Todo(i, "0"))]) { Confirms = confirms };
        server.BeforeRead = server.AfterRead = server.BeforeSave = async () =>
        {
            if (Random.Shared.Next(3) == 0)
                await Task.Delay(1);
            if (Random.Shared.Next(12) == 0)
                throw new HttpRequestException("offline");
        };
        for (var run = 0; run < 5; run++)
        {
            await using var db = Open(_memory);
            var todos = db.AddCollection(server.Collection());
            using var view = todos.OrderBy(t => t.Id).Observe();
            await Wait.Until(() => { db.Resume(); return view.Status == LiveStatus.Ready; });
            for (var i = 0; i < 40; i++)
            {
                var id = random.Next(10);
                switch (random.Next(6))
                {
                    case 0:
                        server.Set(new(id, $"theirs {run}/{i}"));
                        break;
                    case 1:
                        server.Remove(id);
                        break;
                    case 2 when todos.Contains(id):
                        Try(() => todos.Delete(id));
                        break;
                    case 3 when !todos.Contains(id):
                        Try(() => todos.Insert(new(id, $"mine {run}/{i}")));
                        break;
                    case 4 when todos.Contains(id):
                        Try(() => todos.Update(id, t => t with { Votes = t.Votes + 1 }));
                        break;
                    default:
                        _ = todos.RefreshAsync(Wait.Token).ContinueWith(t => t.Exception, TaskScheduler.Default);
                        break;
                }
                if (random.Next(3) == 0)
                    await Task.Delay(1, Wait.Token);
            }
            if (run % 2 == 0)
                continue;
            await Wait.Until(() => { db.Resume(); return db.PendingTransactions.Count == 0; });
            server.BeforeRead = server.AfterRead = () => Task.CompletedTask;
            await todos.RefreshAsync(Wait.Token).Soon();
            Assert.Equal(server.Rows, view.Rows);
        }
        lock (server.Requests)
            Assert.Contains(server.Requests, r => !r.StartsWith("all", StringComparison.Ordinal));
        Assert.Empty(_errors);

        // The row can come or go between the question and the write.
        static void Try(Func<LiveTransaction> write)
        {
            try
            {
                write();
            }
            catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException)
            {
            }
        }
    }

    private sealed class FullDisk(ILiveStorage inner) : ILiveStorage
    {
        public bool IsFull { get; set; }

        public int Saves { get; private set; }

        public ValueTask SaveRowsAsync(string collection, IReadOnlyList<StoredRow> upserts, IReadOnlyList<string> deletes, CancellationToken cancellationToken)
        {
            Saves++;
            return IsFull ? throw new IOException("The disk is full.") : inner.SaveRowsAsync(collection, upserts, deletes, cancellationToken);
        }

        public ValueTask<IReadOnlyList<StoredRow>> LoadRowsAsync(string collection, CancellationToken cancellationToken) => inner.LoadRowsAsync(collection, cancellationToken);

        public ValueTask<IReadOnlyList<StoredTransaction>> LoadTransactionsAsync(CancellationToken cancellationToken) => inner.LoadTransactionsAsync(cancellationToken);

        public ValueTask SaveTransactionAsync(StoredTransaction transaction, CancellationToken cancellationToken) => inner.SaveTransactionAsync(transaction, cancellationToken);

        public ValueTask RemoveTransactionAsync(Guid id, CancellationToken cancellationToken) => inner.RemoveTransactionAsync(id, cancellationToken);

        public ValueTask ClearAsync(CancellationToken cancellationToken) => inner.ClearAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
