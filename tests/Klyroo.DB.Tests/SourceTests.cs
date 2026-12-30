using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Klyroo.DB.Tests;

public class SourceTests
{
    private readonly ManualTime _time = new();
    private readonly LiveDb _db;

    public SourceTests() => _db = new(new() { TimeProvider = _time });

    [Fact]
    public async Task Waiting_for_a_load_that_already_failed_gives_its_error_until_a_load_succeeds()
    {
        var failing = true;
        await using var db = new LiveDb();
        var todos = db.AddCollection(new QueryCollectionOptions<Todo, int>
        {
            Name = "todos",
            Key = t => t.Id,
            Retries = 0,
            Fetch = _ => failing ? throw new InvalidOperationException("down") : Task.FromResult<IEnumerable<Todo>?>([new(1, "a")]),
        });
        using var view = todos.Observe();
        await Wait.Until(() => view.Status == LiveStatus.Error);
        await Assert.ThrowsAsync<InvalidOperationException>(() => view.WhenReadyAsync(Wait.Token).Soon());
        await Assert.ThrowsAsync<InvalidOperationException>(() => todos.RefreshAsync(Wait.Token).Soon());
        await Assert.ThrowsAsync<InvalidOperationException>(() => view.WhenReadyAsync(Wait.Token).Soon());
        failing = false;
        await todos.RefreshAsync(Wait.Token).Soon();
        await view.WhenReadyAsync(Wait.Token).Soon();
        Assert.Equal([new Todo(1, "a")], view.Rows);
    }

    [Fact]
    public async Task A_collection_loads_with_its_first_view_and_stops_after_the_last()
    {
        var server = new FakeServer(new Todo(1, "a"));
        var todos = _db.AddCollection(server.Collection(interval: TimeSpan.FromMinutes(1)));
        Assert.Equal(LiveStatus.Idle, todos.Status);
        Assert.Equal(0, server.Fetches);
        var view = todos.Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        using (todos.Where(t => t.Done).Observe())
            Assert.Equal(1, server.Fetches);

        server.Set(new(2, "b"));
        await Advance(TimeSpan.FromMinutes(1), () => view.Rows.Count == 2);

        view.Dispose();
        _time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(20, Wait.Token);
        var fetches = server.Fetches;
        _time.Advance(TimeSpan.FromHours(1));
        await Task.Delay(20, Wait.Token);
        Assert.Equal(fetches, server.Fetches);

        // Coming back shows the known rows at once, and loads again.
        server.Set(new(3, "c"));
        var hold = new TaskCompletionSource();
        server.Before = _ => hold.Task;
        using var back = todos.Observe();
        Assert.Equal(LiveStatus.Ready, back.Status);
        Assert.Equal(2, back.Rows.Count);
        hold.SetResult();
        await Wait.Until(() => back.Rows.Count == 3);
    }

    [Fact]
    public async Task Going_back_to_a_page_does_not_load_again()
    {
        var server = new FakeServer(new Todo(1, "a"));
        var todos = _db.AddCollection(server.Collection());
        await todos.PreloadAsync(Wait.Token).Soon();
        _time.Advance(TimeSpan.FromMinutes(4));
        using var view = todos.Observe();
        _time.Advance(TimeSpan.FromMinutes(4));
        await Task.Delay(20, Wait.Token);
        Assert.Equal(1, server.Fetches);
    }

    [Fact]
    public async Task A_failed_first_load_is_an_error_until_the_next_one()
    {
        var down = true;
        var server = new FakeServer(new Todo(1, "a"));
        server.Before = _ => down ? throw new HttpRequestException("down") : Task.CompletedTask;
        var todos = _db.AddCollection(server.Collection(retries: 2));
        using var view = todos.Observe();
        var statuses = new List<LiveStatus>();
        view.Changed += (_, _) => statuses.Add(view.Status);
        var ready = view.WhenReadyAsync(Wait.Token);
        await Wait.Until(() => server.Fetches == 1);
        Assert.Equal(LiveStatus.Loading, view.Status);
        await Advance(TimeSpan.FromSeconds(3), () => view.Status == LiveStatus.Error);
        Assert.Equal(3, server.Fetches);
        await Assert.ThrowsAsync<HttpRequestException>(() => ready.Soon());
        await Assert.ThrowsAsync<HttpRequestException>(() => Refresh());
        down = false;
        await Refresh();
        Assert.Equal(LiveStatus.Ready, view.Status);
        Assert.Null(view.Error);
        Assert.Single(view.Rows);
        Assert.Equal(LiveStatus.Ready, statuses[^1]);

        async Task Refresh()
        {
            var refresh = todos.RefreshAsync(Wait.Token);
            await Advance(TimeSpan.FromSeconds(3), () => refresh.IsCompleted);
            await refresh;
        }
    }

    [Fact]
    public async Task A_refresh_that_changes_nothing_renders_nothing()
    {
        var server = new FakeServer(new Todo(1, "a"), new Todo(2, "b"));
        var todos = _db.AddCollection(server.Collection());
        using var view = todos.Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        await Task.Delay(10, Wait.Token);
        var events = 0;
        view.Changed += (_, _) => events++;
        await todos.RefreshAsync(Wait.Token).Soon();
        Assert.Equal(0, events);
        Assert.Equal(2, server.Fetches);
    }

    [Fact]
    public async Task Refreshes_asked_together_make_one_request()
    {
        var server = new FakeServer(new Todo(1, "a"));
        var todos = _db.AddCollection(server.Collection());
        // Stopped: the refresh starts it, with one request and not two.
        await todos.RefreshAsync(Wait.Token).Soon();
        Assert.Equal(1, server.Fetches);
        var hold = new TaskCompletionSource();
        server.Before = _ => hold.Task;
        var first = todos.RefreshAsync(Wait.Token);
        await Wait.Until(() => server.Fetches == 2);
        var others = Enumerable.Range(0, 10).Select(_ => todos.RefreshAsync(Wait.Token)).ToArray();
        hold.SetResult();
        await Task.WhenAll([first, .. others]).Soon();
        Assert.Equal(3, server.Fetches);
    }

    [Fact]
    public async Task A_stream_starts_with_a_snapshot_and_opens_again()
    {
        var connections = new List<Channel<SyncBatch<Todo, int>>>();
        var sent = new List<string>();
        var todos = _db.AddCollection(new StreamCollectionOptions<Todo, int>
        {
            Name = "todos",
            Key = t => t.Id,
            Connect = Connect,
            OnUpdate = (m, _) => { sent.Add(m.Rows.Single().Title); return Task.CompletedTask; },
        });
        using var view = todos.Select(t => $"{t.Id}{t.Title}").Observe();
        await Wait.Until(() => connections.Count == 1);
        connections[0].Writer.TryWrite(new() { IsSnapshot = true, Upserts = [new(1, "a"), new(2, "b")] });
        await view.WhenReadyAsync(Wait.Token).Soon();
        connections[0].Writer.TryWrite(new() { Upserts = [new(3, "c")], Deletes = [2] });
        await Wait.Until(() => view.Rows.SequenceEqual(["1a", "3c"]));

        // The write stays visible until the server sends it back, and the echo changes nothing.
        var states = Wait.Record(view, s => s);
        await todos.Update(1, t => t with { Title = "z" }).Persisted.Soon();
        connections[0].Writer.TryWrite(new() { Upserts = [new(1, "z")] });
        connections[0].Writer.TryWrite(new() { Upserts = [new(3, "d")] });
        await Wait.Until(() => view.Rows.Contains("3d"));
        Assert.Equal(["1a,3c", "1z,3c", "1z,3d"], states);

        connections[0].Writer.Complete(new IOException("cut"));
        await Wait.Until(() => view.Error is IOException);
        Assert.Equal(LiveStatus.Ready, view.Status);
        await Advance(TimeSpan.FromSeconds(2), () => connections.Count == 2);
        connections[1].Writer.TryWrite(new() { IsSnapshot = true, Upserts = [new(9, "n")] });
        await Wait.Until(() => view.Rows.SequenceEqual(["9n"]));
        Assert.Null(view.Error);

        async IAsyncEnumerable<SyncBatch<Todo, int>> Connect([EnumeratorCancellation] CancellationToken ct)
        {
            var channel = Channel.CreateUnbounded<SyncBatch<Todo, int>>();
            connections.Add(channel);
            await foreach (var batch in channel.Reader.ReadAllAsync(ct))
                yield return batch;
        }
    }

    [Fact]
    public async Task A_server_push_can_feed_a_query_collection()
    {
        var server = new FakeServer(new Todo(1, "a"));
        var todos = _db.AddCollection(server.Collection());
        await todos.PreloadAsync(Wait.Token).Soon();
        todos.ApplyFromServer(new() { Upserts = [new(2, "pushed")], Deletes = [1] });
        Assert.Equal([new Todo(2, "pushed")], todos.ToList());
        Assert.Empty(server.Log);
    }

    [Fact]
    public async Task Collections_are_made_on_demand()
    {
        var one = _db.GetOrAddCollection("messages/1", Options);
        Assert.Same(one, _db.GetOrAddCollection("messages/1", Options));
        Assert.NotSame(one, _db.GetOrAddCollection("messages/2", Options));
        Assert.Throws<InvalidOperationException>(() => _db.GetOrAddCollection("messages/1", n => new CollectionOptions<User, int>(n, u => u.Id)));
        await one.PreloadAsync(Wait.Token).Soon();
        Assert.Equal("messages/1", one[1].Title);

        static CollectionOptions<Todo, int> Options(string name) => new QueryCollectionOptions<Todo, int>
        {
            Name = name,
            Key = t => t.Id,
            Fetch = _ => Task.FromResult<IEnumerable<Todo>?>([new(1, name)]),
        };
    }

    /// <summary>Moves the clock until something that waits for it has happened.</summary>
    private async Task Advance(TimeSpan by, Func<bool> until)
    {
        for (var i = 0; !until(); i++)
        {
            Assert.True(i < 500, "Never true.");
            _time.Advance(i % 20 == 0 ? by : TimeSpan.Zero);
            await Task.Delay(1, Wait.Token);
        }
    }
}
