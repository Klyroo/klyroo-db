using Klyroo.DB.Sqlite;

namespace Klyroo.DB.Tests;

public sealed class OfflineTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("klyroo-db-").FullName;
    private readonly MemoryLiveStorage _memory = new();
    private readonly ManualTime _time = new();
    private readonly List<Exception> _errors = [];

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private LiveDb Open(bool sqlite)
    {
        var db = new LiveDb(new() { Storage = sqlite ? new SqliteLiveStorage(Path.Combine(_folder, "sub", "app.db")) : _memory, TimeProvider = _time });
        db.BackgroundError += (_, e) => _errors.Add(e);
        return db;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Writes_made_offline_survive_a_restart_and_leave_in_order(bool sqlite)
    {
        var online = true;
        var server = new FakeServer(new Todo(1, "a"), new Todo(2, "b"));
        server.Before = _ => online ? Task.CompletedTask : throw new HttpRequestException("offline");
        await using (var db = Open(sqlite))
        {
            var todos = db.AddCollection(server.Collection(persist: true));
            await todos.PreloadAsync(Wait.Token).Soon();
            online = false;
            var insert = todos.Insert(new(3, "c"));
            var update = todos.Update(3, t => t with { Title = "c1" });
            todos.Update(1, t => t with { Done = true });
            var last = todos.Delete(2);
            await last.Stored.Soon();
            await Wait.Until(() => insert.Error is HttpRequestException);
            Assert.True(insert.IsDurable);
            Assert.Equal(TransactionState.Pending, insert.State);
            Assert.Equal(0, update.Attempts);
            Assert.Equal(4, db.PendingTransactions.Count);
        }

        // The app starts again without a network: the rows and the changes are there.
        await using (var db = Open(sqlite))
        {
            var todos = db.AddCollection(server.Collection(persist: true));
            using var view = todos.OrderBy(t => t.Id).Observe();
            await view.WhenReadyAsync(Wait.Token).Soon();
            Assert.Equal([new Todo(1, "a", Done: true), new Todo(3, "c1")], view.Rows);
            Assert.Equal(4, db.PendingTransactions.Count);
            // A write of this run comes after those of the last one.
            var more = todos.Update(3, t => t with { Title = "c2" });
            await more.Stored.Soon();
            Assert.Empty(server.Log);

            var states = Wait.Record(view, t => $"{t.Id}{t.Title}{t.Done}");
            online = true;
            db.Resume();
            await more.Persisted.Soon();
            Assert.Equal(["Insert 3 c", "Update 3 c1", "Update 1 a", "Delete 2", "Update 3 c2"], server.Log);
            Assert.Equal([new Todo(1, "a", Done: true), new Todo(3, "c2")], server.Rows);
            Assert.Equal(server.Rows, view.Rows);
            Assert.Single(states);
        }

        await using (var db = Open(sqlite))
        {
            var todos = db.AddCollection(server.Collection(persist: true));
            await todos.PreloadAsync(Wait.Token).Soon();
            Assert.Empty(db.PendingTransactions);
        }
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task The_same_id_is_sent_again_after_a_delay()
    {
        var ids = new List<Guid>();
        await using var db = Open(false);
        var todos = db.AddCollection(new QueryCollectionOptions<Todo, int>
        {
            Name = "todos",
            Key = t => t.Id,
            Fetch = _ => Task.FromResult<IEnumerable<Todo>?>([]),
            PersistWith = TestJson.Default.Todo,
            OnInsert = (m, _) =>
            {
                ids.Add(m.Transaction.Id);
                return ids.Count < 3 ? throw new TimeoutException() : Task.CompletedTask;
            },
        });
        var tx = todos.Insert(new(1, "a"));
        for (var i = 0; !tx.Persisted.IsCompleted; i++)
        {
            Assert.True(i < 1000);
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1, Wait.Token);
        }
        Assert.Equal([tx.Id, tx.Id, tx.Id], ids);
        await Wait.Until(() => _memory.Transactions.Count == 0);
    }

    [Fact]
    public async Task A_refusal_lets_the_next_writes_go()
    {
        var server = new FakeServer(new Todo(1, "a"), new Todo(2, "b"));
        server.Before = r => r == "Update 1 bad" ? throw new HttpRequestException("400", null, System.Net.HttpStatusCode.BadRequest) : Task.CompletedTask;
        await using var db = Open(false);
        var todos = db.AddCollection(server.Collection(persist: true));
        await todos.PreloadAsync(Wait.Token).Soon();
        var bad = todos.Update(1, t => t with { Title = "bad" });
        var good = todos.Update(2, t => t with { Title = "good" });
        await good.Persisted.Soon();
        Assert.Equal(TransactionState.Failed, bad.State);
        Assert.Equal("a", todos[1].Title);
        await Wait.Until(() => _memory.Transactions.Count == 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_local_collection_keeps_its_rows(bool sqlite)
    {
        await using (var db = Open(sqlite))
        {
            var drafts = db.AddCollection(new CollectionOptions<Todo, int>("drafts", t => t.Id) { PersistWith = TestJson.Default.Todo });
            await drafts.PreloadAsync(Wait.Token).Soon();
            drafts.InsertRange([new(2, "b"), new(1, "a"), new(3, "it's \"quoted\" é")]);
            drafts.Update(2, t => t with { Title = "b1" });
            drafts.Delete(1);
        }
        await using (var db = Open(sqlite))
        {
            var drafts = db.AddCollection(new CollectionOptions<Todo, int>("drafts", t => t.Id) { PersistWith = TestJson.Default.Todo });
            Assert.Equal(LiveStatus.Idle, drafts.Status);
            await drafts.PreloadAsync(Wait.Token).Soon();
            Assert.Equal([new Todo(2, "b1"), new Todo(3, "it's \"quoted\" é")], drafts.ToList());
        }
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task Resume_takes_the_writes_that_a_closed_tab_left_and_never_its_own_twice()
    {
        var server = new FakeServer(new Todo(1, "a"));
        await using var db = Open(false);
        var todos = db.AddCollection(server.Collection(persist: true));
        using var view = todos.Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        var own = todos.Update(1, t => t with { Title = "own" });
        await own.Persisted.Soon();
        await Wait.Until(() => _memory.Transactions.Count == 0);

        // The removal of a sent write can be late.
        await _memory.SaveTransactionAsync(new(own.Id, default, [new("todos", MutationKind.Insert, null, "{\"Id\":8,\"Title\":\"twice\"}")]), Wait.Token);
        await _memory.SaveTransactionAsync(new(Guid.NewGuid(), default, [new("todos", MutationKind.Insert, null, "{\"Id\":2,\"Title\":\"left\"}")]), Wait.Token);
        db.Resume();
        await Wait.Until(() => server.Rows.Length == 2 && db.PendingTransactions.Count == 0);
        db.Resume();
        await todos.RefreshAsync(Wait.Token).Soon();
        Assert.Equal(["Update 1 own", "Insert 2 left"], server.Log);
        Assert.Equal([1, 2], view.Rows.Select(t => t.Id));

        await db.ClearStorageAsync();
        db.Resume();
        await todos.RefreshAsync(Wait.Token).Soon();
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task Closing_the_database_while_another_thread_raises_events_stores_the_last_rows()
    {
        var options = new CollectionOptions<Todo, int>("drafts", t => t.Id) { PersistWith = TestJson.Default.Todo };
        var db = Open(true);
        var drafts = db.AddCollection(options);
        await drafts.PreloadAsync(Wait.Token).Soon();
        using var raising = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        using var view = drafts.Observe();
        view.Changed += (_, _) =>
        {
            raising.Set();
            go.Wait(Wait.Token);
        };
        var other = Task.Run(() => drafts.Insert(new(1, "a")), Wait.Token);
        raising.Wait(Wait.Token);
        drafts.Insert(new(2, "b"));
        var closing = db.DisposeAsync().AsTask();
        await Task.Delay(50, Wait.Token);
        Assert.False(closing.IsCompleted);
        go.Set();
        await Task.WhenAll(other, closing).Soon();

        await using var next = Open(true);
        var again = next.AddCollection(options);
        await again.PreloadAsync(Wait.Token).Soon();
        Assert.Equal([1, 2], again.ToList().Select(t => t.Id));
    }

    [Fact]
    public async Task What_cannot_be_read_is_reported_and_kept()
    {
        await _memory.SaveRowsAsync("todos", [new("1", "{\"Id\":1,\"Title\":\"a\"}"), new("2", "not json")], [], Wait.Token);
        await _memory.SaveTransactionAsync(new(Guid.NewGuid(), default, [new("todos", MutationKind.Update, "{", "{")]), Wait.Token);
        await _memory.SaveTransactionAsync(new(Guid.NewGuid(), default, [new("unknown", MutationKind.Delete, "{}", null)]), Wait.Token);
        await using var db = Open(false);
        var todos = db.AddCollection(new CollectionOptions<Todo, int>("todos", t => t.Id) { PersistWith = TestJson.Default.Todo });
        await todos.PreloadAsync(Wait.Token).Soon();
        Assert.Equal([1], todos.ToList().Select(t => t.Id));
        Assert.Equal(2, _errors.Count);
        Assert.All(_errors, e => Assert.IsType<InvalidDataException>(e));
        Assert.Equal(2, _memory.Transactions.Count);
        Assert.Empty(db.PendingTransactions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Signing_out_leaves_nothing(bool sqlite)
    {
        var server = new FakeServer(new Todo(1, "a"));
        await using (var db = Open(sqlite))
        {
            var todos = db.AddCollection(server.Collection(persist: true));
            using var view = todos.Observe();
            await view.WhenReadyAsync(Wait.Token).Soon();
            server.Before = _ => throw new HttpRequestException("offline");
            var waiting = todos.Insert(new(2, "b"));
            await waiting.Stored.Soon();
            await db.ClearStorageAsync().Soon();
            Assert.Equal(TransactionState.RolledBack, waiting.State);
            todos.ApplyFromServer(new() { Upserts = [new(5, "late")] });
        }
        server.Before = _ => Task.FromException(new HttpRequestException("offline"));
        await using (var db = Open(sqlite))
        {
            var todos = db.AddCollection(server.Collection(persist: true));
            await Assert.ThrowsAsync<HttpRequestException>(() => todos.PreloadAsync(Wait.Token).Soon());
            Assert.Equal(0, todos.Count);
            Assert.Empty(db.PendingTransactions);
        }
    }

    [Theory]
    [InlineData(null, 1000, true)]
    [InlineData(503, 1, true)]
    [InlineData(503, 10, false)]
    [InlineData(400, 1, false)]
    [InlineData(409, 1, false)]
    public void Only_passing_errors_are_retried(int? status, int attempts, bool expected) =>
        Assert.Equal(expected, LiveDbOptions.IsTransient(new HttpRequestException("", null, (System.Net.HttpStatusCode?)status), attempts));
}
