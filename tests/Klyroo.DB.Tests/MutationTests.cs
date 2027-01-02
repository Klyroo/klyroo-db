namespace Klyroo.DB.Tests;

public class MutationTests
{
    private readonly LiveDb _db = new();

    [Fact]
    public async Task A_write_shows_at_once_and_settles_without_a_flicker()
    {
        var answer = new TaskCompletionSource();
        var server = new FakeServer(new Todo(1, "a")) { Before = r => r == "fetch" ? Task.CompletedTask : answer.Task };
        var todos = _db.AddCollection(server.Collection());
        using var view = todos.Select(t => $"{t.Id}{t.Title}{(t.Done ? "!" : "")}").Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        var states = Wait.Record(view, s => s);

        var insert = todos.Insert(new(2, "b"));
        Assert.Equal(["1a", "2b"], view.Rows);
        Assert.True(todos.IsPending(2));
        var update = todos.Update(1, t => t with { Done = true });
        var delete = todos.Delete(2);
        answer.SetResult();
        await Task.WhenAll(insert.Persisted, update.Persisted, delete.Persisted).Soon();

        Assert.Equal(["1a", "1a,2b", "1a!,2b", "1a!"], states);
        Assert.False(todos.IsPending(2));
        Assert.Equal([new Todo(1, "a", Done: true)], server.Rows);
        Assert.Empty(_db.PendingTransactions);
    }

    [Fact]
    public async Task The_views_change_before_the_app_learns_the_end_of_a_load_or_of_a_write()
    {
        var server = new FakeServer(new Todo(1, "a")) { Before = r => r.StartsWith("Update", StringComparison.Ordinal) ? throw new InvalidOperationException("no") : Task.CompletedTask };
        var read = new TaskCompletionSource();
        server.AfterRead = () => read.Task;
        var todos = _db.AddCollection(server.Collection());
        using var view = todos.Select(t => t.Title).Observe();
        var events = new List<string>();
        view.Changed += (_, e) =>
        {
            lock (events)
                events.AddRange(e.Changes.Select(c => c.Current!));
        };
        _db.TransactionFailed += (_, tx) =>
        {
            lock (events)
                events.Add("failed");
        };
        read.SetResult();
        await view.WhenReadyAsync(Wait.Token).Soon();
        lock (events)
            Assert.Equal(["a"], events);
        events.Clear();

        var write = todos.Update(1, t => t with { Title = "b" });
        await Task.WhenAny(write.Persisted).Soon();
        await Wait.Until(() => { lock (events) return events.Contains("failed"); });
        Assert.Equal(["b", "a", "failed"], events);
    }

    [Fact]
    public async Task An_increment_is_never_shown_twice()
    {
        var server = new FakeServer(new Todo(1, "a", Votes: 5));
        var todos = _db.AddCollection(server.Collection());
        using var view = todos.Select(t => t.Votes).Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        var states = Wait.Record(view, v => v.ToString());
        for (var i = 0; i < 20; i++)
        {
            await todos.Update(1, t => t with { Votes = t.Votes + 1 }).Persisted.Soon();
            _ = todos.RefreshAsync(Wait.Token);
        }
        Assert.Equal(Enumerable.Range(5, 21).Select(v => v.ToString()), states);
    }

    [Fact]
    public async Task A_refused_write_is_rolled_back_and_reported()
    {
        var server = new FakeServer(new Todo(1, "a")) { Before = r => r.StartsWith("Update", StringComparison.Ordinal) ? throw new InvalidOperationException("no") : Task.CompletedTask };
        var todos = _db.AddCollection(server.Collection());
        LiveTransaction? failed = null;
        _db.TransactionFailed += (_, tx) => failed = tx;
        await todos.PreloadAsync(Wait.Token).Soon();
        var tx = todos.Update(1, t => t with { Title = "b" });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tx.Persisted.Soon());
        Assert.Equal("no", error.Message);
        Assert.Equal("a", todos[1].Title);
        Assert.Equal(TransactionState.Failed, tx.State);
        await Wait.Until(() => failed is not null);
        Assert.Same(tx, failed);
    }

    [Fact]
    public async Task Writes_of_a_row_reach_the_server_in_order_and_the_others_do_not_wait()
    {
        var first = new TaskCompletionSource();
        var server = new FakeServer();
        server.Before = r => r == "Insert 1 a" ? first.Task : Task.CompletedTask;
        var todos = _db.AddCollection(server.Collection());
        await todos.PreloadAsync(Wait.Token).Soon();
        var insert = todos.Insert(new(1, "a"));
        var update = todos.Update(1, t => t with { Title = "b" });
        await todos.Insert(new(2, "other")).Persisted.Soon();
        Assert.Equal(["Insert 2 other"], server.Log);
        first.SetResult();
        await Task.WhenAll(insert.Persisted, update.Persisted).Soon();
        Assert.Equal(["Insert 2 other", "Insert 1 a", "Update 1 b"], server.Log);
    }

    [Fact]
    public async Task A_later_write_is_computed_again_without_the_refused_one()
    {
        var refuse = new TaskCompletionSource();
        var server = new FakeServer(new Todo(1, "a"));
        server.Before = r => r == "Update 1 bad" ? refuse.Task : Task.CompletedTask;
        var todos = _db.AddCollection(server.Collection());
        await todos.PreloadAsync(Wait.Token).Soon();
        var bad = todos.Update(1, t => t with { Title = "bad" });
        var good = todos.Update(1, t => t with { Done = true });
        Assert.Equal(new(1, "bad", Done: true), todos[1]);
        refuse.SetException(new InvalidOperationException("no"));
        await good.Persisted.Soon();
        Assert.True(bad.Persisted.IsFaulted);
        // The title that the server refused is not sent again with the second write.
        Assert.Equal(new(1, "a", Done: true), todos[1]);
        Assert.Equal([new Todo(1, "a", Done: true)], server.Rows);
    }

    [Fact]
    public async Task A_write_of_a_row_that_was_never_created_fails_without_a_request()
    {
        var refuse = new TaskCompletionSource();
        var server = new FakeServer { Before = r => r.StartsWith("Insert", StringComparison.Ordinal) ? refuse.Task : Task.CompletedTask };
        var todos = _db.AddCollection(server.Collection());
        await todos.PreloadAsync(Wait.Token).Soon();
        _ = todos.Insert(new(1, "a"));
        var update = todos.Update(1, t => t with { Done = true });
        refuse.SetException(new InvalidOperationException("no"));
        var error = await Assert.ThrowsAsync<DependentTransactionException>(() => update.Persisted.Soon());
        Assert.Equal("no", error.InnerException!.Message);
        Assert.Empty(server.Log);
        Assert.Equal(0, todos.Count);
    }

    [Fact]
    public async Task An_open_transaction_ends_with_the_insert_that_it_depends_on()
    {
        var refuse = new TaskCompletionSource();
        var server = new FakeServer { Before = r => r.StartsWith("Insert", StringComparison.Ordinal) ? refuse.Task : Task.CompletedTask };
        var todos = _db.AddCollection(server.Collection());
        await todos.PreloadAsync(Wait.Token).Soon();
        var insert = todos.Insert(new(1, "a"));
        using var transaction = _db.BeginTransaction();
        todos.Update(1, t => t with { Done = true }, transaction);
        refuse.SetException(new InvalidOperationException("no"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => insert.Persisted.Soon());

        Assert.Equal(TransactionState.Failed, transaction.State);
        // Neither a new write nor the commit is lost in silence: both say why.
        var write = Assert.Throws<InvalidOperationException>(() => todos.Insert(new(2, "b"), transaction));
        Assert.IsType<DependentTransactionException>(write.InnerException);
        var commit = Assert.Throws<InvalidOperationException>(() => { _ = transaction.CommitAsync(); });
        Assert.IsType<DependentTransactionException>(commit.InnerException);
        Assert.Empty(server.Log);
        Assert.Equal(0, todos.Count);
    }

    [Fact]
    public async Task Confirm_avoids_the_request_and_can_change_the_key()
    {
        var server = new FakeServer();
        var options = server.Collection();
        var answer = new TaskCompletionSource();
        var todos = _db.AddCollection(new QueryCollectionOptions<Todo, int>
        {
            Name = "todos",
            Key = t => t.Id,
            Fetch = options.Fetch,
            OnInsert = async (m, _) =>
            {
                await answer.Task;
                m.Confirm(m.Rows.Select(r => r with { Id = 100 + Math.Abs(r.Id) }));
            },
            OnUpdate = (m, _) => { m.Confirm(); return Task.CompletedTask; },
        });
        using var view = todos.Select(t => $"{t.Id}{t.Title}").Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        var states = Wait.Record(view, s => s);
        var insert = todos.Insert(new(-1, "a"));
        answer.SetResult();
        await insert.Persisted.Soon();
        await todos.Update(101, t => t with { Title = "b" }).Persisted.Soon();
        Assert.Equal(["", "-1a", "101a", "101b"], states);
        Assert.Equal(1, server.Fetches);
    }

    [Fact]
    public async Task A_request_older_than_a_write_does_not_undo_it()
    {
        var server = new FakeServer(new Todo(1, "a"), new Todo(2, "gone"));
        var todos = _db.AddCollection(new QueryCollectionOptions<Todo, int>
        {
            Name = "todos",
            Key = t => t.Id,
            Fetch = server.FetchAsync,
            OnInsert = Confirmed,
            OnUpdate = Confirmed,
            OnDelete = Confirmed,
        });
        using var view = todos.Select(t => $"{t.Id}{t.Title}").Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        var hold = new TaskCompletionSource();
        var read = new TaskCompletionSource();
        server.AfterRead = () => { read.TrySetResult(); return hold.Task; };
        // The request reads the rows, then three writes complete, then its answer arrives.
        var stale = todos.RefreshAsync(Wait.Token);
        await read.Task.Soon();
        await todos.Update(1, t => t with { Title = "b" }).Persisted.Soon();
        await todos.Delete(2).Persisted.Soon();
        await todos.Insert(new(3, "new")).Persisted.Soon();
        var states = Wait.Record(view, s => s);
        hold.SetResult();
        await stale.Soon();
        Assert.Equal(["1b,3new"], states);
        // A request that is more recent than the writes is the truth again.
        await todos.RefreshAsync(Wait.Token).Soon();
        Assert.Equal(["1b", "3new"], view.Rows);
        server.Remove(3);
        server.Set(new(2, "back"));
        await todos.RefreshAsync(Wait.Token).Soon();
        Assert.Equal(["1b", "2back"], view.Rows);

        async Task Confirmed(MutationContext<Todo, int> m, CancellationToken ct)
        {
            await server.SaveAsync(m, ct);
            m.Confirm();
        }
    }

    [Fact]
    public async Task A_write_the_server_took_stays_when_the_rows_cannot_be_loaded_again()
    {
        var server = new FakeServer(new Todo(1, "a"));
        var todos = _db.AddCollection(server.Collection());
        using var view = todos.Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        server.Before = r => r == "fetch" ? throw new HttpRequestException("down") : Task.CompletedTask;
        await todos.Update(1, t => t with { Title = "b" }).Persisted.Soon();
        Assert.Equal("b", todos[1].Title);
        Assert.Equal(LiveStatus.Ready, view.Status);
        Assert.IsType<HttpRequestException>(view.Error);
    }

    [Fact]
    public async Task A_view_has_the_error_before_the_refresh_that_failed_ends()
    {
        var server = new FakeServer(new Todo(1, "a"));
        var todos = _db.AddCollection(server.Collection());
        using var view = todos.Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Before = async _ => { await start.Task; throw new HttpRequestException("down"); };
        var refresh = todos.RefreshAsync(Wait.Token);
        bool? endedFirst = null;
        view.Changed += (_, _) =>
        {
            // Time for the task to end, if it was told to before the view.
            if (view.Error is not null)
                endedFirst ??= ((IAsyncResult)refresh).AsyncWaitHandle.WaitOne(200);
        };
        start.SetResult();
        await Assert.ThrowsAsync<HttpRequestException>(() => refresh.Soon());
        Assert.IsType<HttpRequestException>(view.Error);
        Assert.False(endedFirst);
    }

    [Fact]
    public async Task Writes_of_a_row_in_a_transaction_are_merged()
    {
        var todos = _db.AddCollection(new CollectionOptions<Todo, int>("todos", t => t.Id));
        todos.InsertRange([new(1, "a"), new(2, "b"), new(3, "c")]);
        IReadOnlyList<LiveMutation> sent = [];
        using var tx = _db.BeginTransaction((t, _) => { sent = t.Mutations; return Task.CompletedTask; });
        todos.Insert(new(10, "x"), tx);
        todos.Update(10, t => t with { Title = "y" }, tx);
        todos.Insert(new(11, "z"), tx);
        todos.Delete(11, tx);
        todos.Update(1, t => t with { Title = "a1" }, tx);
        todos.Update(1, t => t with { Done = true }, tx);
        todos.Update(2, t => t with { Title = "b1" }, tx);
        todos.Delete(2, tx);
        todos.Delete(3, tx);
        todos.Insert(new(3, "c1"), tx);
        await tx.CommitAsync().Soon();
        Assert.Equal(
            [
                (MutationKind.Insert, 10, null, new Todo(10, "y")),
                (MutationKind.Update, 1, new Todo(1, "a"), new Todo(1, "a1", Done: true)),
                (MutationKind.Delete, 2, new Todo(2, "b"), null),
                (MutationKind.Update, 3, new Todo(3, "c"), new Todo(3, "c1")),
            ],
            sent.Cast<LiveMutation<Todo, int>>().Select(m => (m.Kind, m.Key, m.Original, m.Modified)));
        Assert.Equal([1, 3, 10], todos.ToList().Select(t => t.Id));
    }

    [Fact]
    public async Task A_transaction_is_private_until_its_commit_and_undone_without_it()
    {
        var server = new FakeServer(new Todo(1, "a"));
        var todos = _db.AddCollection(server.Collection());
        await todos.PreloadAsync(Wait.Token).Soon();
        using (var tx = _db.BeginTransaction())
        {
            todos.Update(1, t => t with { Title = "b" }, tx);
            todos.Insert(new(2, "c"), tx);
            Assert.Equal(2, todos.Count);
        }
        Assert.Equal([new Todo(1, "a")], todos.ToList());
        Assert.Empty(server.Log);

        using var open = _db.BeginTransaction();
        todos.Insert(new(2, "c"), open);
        todos.Update(1, t => t with { Title = "b" }, open);
        await open.CommitAsync().Soon();
        Assert.Equal(["Insert 2 c", "Update 1 b"], server.Log);
        Assert.Throws<InvalidOperationException>(() => todos.Delete(1, open));
        Assert.False(open.Rollback());
    }

    [Fact]
    public async Task A_write_can_be_canceled_while_it_is_sent()
    {
        var server = new FakeServer(new Todo(1, "a"));
        var todos = _db.AddCollection(new QueryCollectionOptions<Todo, int>
        {
            Name = "todos",
            Key = t => t.Id,
            Fetch = server.FetchAsync,
            OnUpdate = (_, ct) => Task.Delay(Timeout.Infinite, ct),
        });
        await todos.PreloadAsync(Wait.Token).Soon();
        var tx = todos.Update(1, t => t with { Title = "b" });
        Assert.True(tx.Rollback());
        Assert.Equal("a", todos[1].Title);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tx.Persisted.Soon());
        Assert.Equal(TransactionState.RolledBack, tx.State);
    }

    [Fact]
    public void Misuse_is_explained_and_changes_nothing()
    {
        var todos = _db.AddCollection(new CollectionOptions<Todo, int>("todos", t => t.Id));
        var readOnly = _db.AddCollection(new QueryCollectionOptions<Todo, int> { Name = "remote", Key = t => t.Id, Fetch = _ => Task.FromResult<IEnumerable<Todo>?>([]) });
        todos.Insert(new(1, "a"));
        Assert.Contains("already has a row", Assert.Throws<InvalidOperationException>(() => todos.InsertRange([new(2, "b"), new(1, "b")])).Message);
        Assert.Contains("already has a row", Assert.Throws<InvalidOperationException>(() => todos.InsertRange([new(2, "b"), new(2, "b")])).Message);
        Assert.Contains("with { ... }", Assert.Throws<InvalidOperationException>(() => todos.Update(1, t => t)).Message);
        Assert.Contains("changed the key", Assert.Throws<InvalidOperationException>(() => todos.Update(1, t => t with { Id = 2 })).Message);
        Assert.Throws<KeyNotFoundException>(() => todos.UpdateRange([1, 5], t => t with { Done = true }));
        Assert.Throws<KeyNotFoundException>(() => todos.Delete(5));
        Assert.Contains("set OnInsert", Assert.Throws<InvalidOperationException>(() => readOnly.Insert(new(1, "a"))).Message);
        Assert.Contains("cannot write", Assert.Throws<InvalidOperationException>(() => todos.Update(1, t => { todos.Delete(1); return t with { Done = true }; })).Message);
        Assert.Throws<InvalidOperationException>(() => _db.AddCollection(new CollectionOptions<Todo, int>("todos", t => t.Id)));
        Assert.Equal([new Todo(1, "a")], todos.ToList());
        Assert.Equal(TransactionState.Completed, todos.Update(1, t => t with { Title = "a" }).State);
        using var other = new LiveDb();
        using var foreign = other.BeginTransaction();
        Assert.Contains("another database", Assert.Throws<InvalidOperationException>(() => todos.Delete(1, foreign)).Message);
    }

    [Fact]
    public async Task A_debouncer_sends_the_net_result_after_a_pause()
    {
        var time = new ManualTime();
        await using var db = new LiveDb(new() { TimeProvider = time });
        var server = new FakeServer(new Todo(1, ""));
        var todos = db.AddCollection(server.Collection());
        await todos.PreloadAsync(Wait.Token).Soon();
        var typing = db.Debounce(TimeSpan.FromMilliseconds(500));
        LiveTransaction? tx = null;
        foreach (var text in (string[])["h", "he", "hey"])
        {
            tx = typing.Run(t => todos.Update(1, r => r with { Title = text }, t));
            Assert.Equal(text, todos[1].Title);
            time.Advance(TimeSpan.FromMilliseconds(400));
        }
        Assert.Empty(server.Log);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await tx!.Persisted.Soon();
        Assert.Equal(["Update 1 hey"], server.Log);
        // Leaving the page does not lose the last words.
        tx = typing.Run(t => todos.Update(1, r => r with { Title = "hey!" }, t));
        typing.Dispose();
        await tx.Persisted.Soon();
        Assert.Equal(["Update 1 hey", "Update 1 hey!"], server.Log);
        Assert.Throws<ObjectDisposedException>(() => typing.Run(_ => { }));
    }

    [Fact]
    public async Task Dispose_waits_for_the_writes_already_sent()
    {
        var hold = new TaskCompletionSource();
        var server = new FakeServer();
        server.Before = r => r.StartsWith("Insert", StringComparison.Ordinal) ? hold.Task : Task.CompletedTask;
        var db = new LiveDb();
        var todos = db.AddCollection(server.Collection());
        var tx = todos.Insert(new(1, "a"));
        var dispose = db.DisposeAsync().AsTask();
        Assert.False(dispose.IsCompleted);
        hold.SetResult();
        await dispose.Soon();
        await tx.Persisted.Soon();
        Assert.Single(server.Rows);
        Assert.Throws<ObjectDisposedException>(() => todos.Insert(new(2, "b")));
    }
}
