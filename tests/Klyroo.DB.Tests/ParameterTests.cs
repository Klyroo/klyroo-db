namespace Klyroo.DB.Tests;

public sealed class ParameterTests
{
    private static LiveCollection<Todo, int> Todos(LiveDb db, int count = 10)
    {
        var todos = db.AddCollection(new CollectionOptions<Todo, int>("todos", t => t.Id));
        todos.InsertRange(Enumerable.Range(1, count).Select(i => new Todo(i, $"t{i}", Votes: i % 3)));
        return todos;
    }

    [Fact]
    public async Task A_view_goes_from_a_search_to_the_next_in_one_step()
    {
        var server = new FakeServer(new Todo(1, "ab"), new Todo(2, "bc"), new Todo(3, "cd"));
        await using var db = new LiveDb();
        var todos = db.AddCollection(server.Collection());
        var search = db.CreateParameter("a");
        using var view = todos.Where(search, (t, text) => t.Title.Contains(text, StringComparison.Ordinal)).Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        var states = new List<string>();
        view.Changed += (_, e) => states.Add($"{view.Status} {string.Join(",", view.Rows.Select(t => t.Title))} ({string.Join(",", e.Changes.Select(c => $"{c.Kind} {c.Key}").Order(StringComparer.Ordinal))})");
        search.Value = "b";
        Assert.Equal(["ab", "bc"], view.Rows.Select(t => t.Title));
        search.Value = "b";
        search.Value = "c";
        Assert.Equal("c", search.Value);
        // Never empty, never loading, and the rows that stay are not in the event.
        Assert.Equal(["Ready ab,bc (Added 2)", "Ready bc,cd (Added 3,Removed 1)"], states);
        Assert.Equal(1, server.Fetches);
        // A row that did not match the last search is there for this one.
        todos.ApplyFromServer(new() { Upserts = [new(1, "ac")] });
        Assert.Equal(["ac", "bc", "cd"], view.Rows.Select(t => t.Title));
    }

    [Fact]
    public void Only_the_views_that_use_it_are_evaluated()
    {
        using var db = new LiveDb();
        var todos = Todos(db);
        var (used, other) = (db.CreateParameter(1), db.CreateParameter(1));
        var evaluated = 0;
        using var view = todos.Where(used, (t, votes) => { evaluated++; return t.Votes == votes; }).Observe();
        using var unrelated = todos.Where(t => t.Votes == 1).Observe();
        var changed = 0;
        unrelated.Changed += (_, _) => changed++;
        evaluated = 0;
        other.Value = 2;
        Assert.Equal(0, evaluated);
        used.Value = 2;
        Assert.Equal((10, 0), (evaluated, changed));
        // A change of a row reads that row only.
        todos.Update(1, t => t with { Votes = 2 });
        Assert.Equal((11, 1), (evaluated, changed));
    }

    [Fact]
    public void A_page_and_its_size_change_together()
    {
        using var db = new LiveDb();
        var todos = Todos(db);
        var page = db.CreateParameter((Index: 0, Size: 3));
        var query = todos.OrderByDescending(t => t.Id).Skip(page, p => p.Index * p.Size).Take(page, p => p.Size).Select(t => t.Id);
        using var view = query.Observe();
        var states = Wait.Record(view, id => $"{id}");
        page.Value = (1, 3);
        page.Value = (1, 4);
        todos.Delete(10);
        page.Value = (-1, 2);
        page.Value = (5, 4);
        Assert.Equal(["10,9,8", "7,6,5", "6,5,4,3", "5,4,3,2", "9,8", ""], states);
        Assert.Empty(query.ToList());
    }

    [Fact]
    public void A_parameter_belongs_to_one_database_and_is_not_set_by_a_query()
    {
        using var db = new LiveDb();
        using var another = new LiveDb();
        var todos = Todos(db);
        var foreign = another.CreateParameter(1);
        Assert.Throws<ArgumentException>(() => todos.Where(foreign, (_, _) => true));
        Assert.Throws<ArgumentException>(() => todos.Skip(foreign, n => n));
        Assert.Throws<ArgumentException>(() => todos.Take(foreign, n => n));
        var own = db.CreateParameter(1);
        Assert.Throws<InvalidOperationException>(() => todos.Where(own, (_, n) => { own.Value = n + 1; return true; }).ToList());
        Assert.Equal(1, own.Value);
    }

    [Fact]
    public void An_error_of_the_condition_stops_its_view_only()
    {
        using var db = new LiveDb();
        var errors = new List<Exception>();
        db.BackgroundError += (_, e) => errors.Add(e);
        var todos = Todos(db);
        var divisor = db.CreateParameter(1);
        using var broken = todos.Where(divisor, (t, d) => t.Id % d == 0).Observe();
        using var fine = todos.Where(divisor, (t, d) => t.Id > d).Observe();
        divisor.Value = 0;
        Assert.Equal((LiveStatus.Error, LiveStatus.Ready, 10), (broken.Status, fine.Status, fine.Count));
        Assert.IsType<DivideByZeroException>(Assert.Single(errors));
    }

    [Fact]
    public async Task Threads_can_set_it_while_others_write()
    {
        await using var db = new LiveDb();
        var todos = Todos(db, 50);
        var votes = db.CreateParameter(0);
        using var view = todos.Where(votes, (t, v) => t.Votes == v).OrderBy(t => t.Id).Observe();
        using var count = todos.Where(votes, (t, v) => t.Votes == v).LiveCount().Observe();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(n => Task.Run(() =>
        {
            var random = new Random(n);
            for (var i = 0; i < 500; i++)
            {
                if (n % 2 == 0)
                    votes.Value = random.Next(4);
                else
                    todos.Update(random.Next(1, 51), t => t with { Votes = random.Next(4) });
            }
        }, Wait.Token))).Soon();
        Assert.Equal(todos.ToList().Where(t => t.Votes == votes.Value).Select(t => t.Id).Order(), view.Rows.Select(t => t.Id));
        Assert.Equal(view.Count, count.Value);
    }

    // ---- Live values ----

    [Fact]
    public async Task A_live_value_says_when_it_changes_and_not_when_a_row_does()
    {
        var hold = new TaskCompletionSource();
        var server = new FakeServer(new Todo(1, "a", Votes: 2), new Todo(2, "b", Votes: 3)) { Before = _ => hold.Task };
        await using var db = new LiveDb();
        var todos = db.AddCollection(server.Collection());
        using var count = todos.Where(t => !t.Done).LiveCount().Observe();
        using var any = todos.Where(t => !t.Done).LiveAny().Observe();
        using var votes = todos.LiveSum(t => t.Votes).Observe();
        using var first = todos.OrderByDescending(t => t.Votes).LiveFirst().Observe();
        Assert.Equal((0, false, 0, null, LiveStatus.Loading), (count.Value, any.Value, votes.Value, first.Value, count.Status));
        hold.SetResult();
        await Task.WhenAll(count.WhenReadyAsync(Wait.Token), first.WhenReadyAsync(Wait.Token)).Soon();
        Assert.Equal((2, true, 5, "b", LiveStatus.Ready), (count.Value, any.Value, votes.Value, first.Value?.Title, count.Status));

        var changes = new List<string>();
        count.Changed += (_, _) => changes.Add($"count {count.Value}");
        any.Changed += (_, _) => changes.Add($"any {any.Value}");
        votes.Changed += (_, _) => changes.Add($"votes {votes.Value}");
        first.Changed += (_, _) => changes.Add($"first {first.Value?.Title}");
        todos.ApplyFromServer(new() { Upserts = [new(1, "a2", Votes: 2)] });
        Assert.Empty(changes);
        todos.ApplyFromServer(new() { Upserts = [new(1, "a2", Done: true, Votes: 4)] });
        Assert.Equal(["count 1", "votes 7", "first a2"], changes);
        changes.Clear();
        todos.ApplyFromServer(new() { Deletes = [1, 2] });
        Assert.Equal(["count 0", "any False", "votes 0", "first "], changes);
        count.Dispose();
        todos.ApplyFromServer(new() { Upserts = [new(3, "c")] });
        Assert.Equal((0, true), (count.Value, any.Value));
    }

    [Fact]
    public async Task A_live_value_has_the_error_of_its_collection_and_of_its_sum()
    {
        var server = new FakeServer { Before = _ => throw new HttpRequestException("offline") };
        await using var db = new LiveDb();
        using var count = db.AddCollection(server.Collection()).LiveCount().Observe();
        await Assert.ThrowsAsync<HttpRequestException>(() => count.WhenReadyAsync(Wait.Token).Soon());
        Assert.Equal((LiveStatus.Error, "offline"), (count.Status, count.Error?.Message));

        var local = db.AddCollection(new CollectionOptions<Todo, int>("local", t => t.Id));
        using var sum = local.LiveSum(t => t.Votes).Observe();
        using var large = local.LiveSum(t => (long)t.Votes).Observe();
        local.Insert(new(1, "a", Votes: int.MaxValue));
        // One goes and another comes, in one step: the total fits all along.
        local.ApplyFromServer(new() { Upserts = [new(2, "b", Votes: int.MaxValue)], Deletes = [1] });
        Assert.Equal((int.MaxValue, LiveStatus.Ready), (sum.Value, sum.Status));
        local.Insert(new(3, "c", Votes: 1));
        Assert.IsType<OverflowException>(sum.Error);
        Assert.Equal(int.MaxValue + 1L, large.Value);
    }
}
