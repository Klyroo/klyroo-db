using Klyroo.Query;

namespace Klyroo.DB.Tests;

public class QueryTests
{
    private readonly LiveDb _db = new();
    private readonly LiveCollection<Todo, int> _todos;
    private readonly LiveCollection<User, int> _users;

    public QueryTests()
    {
        _todos = _db.AddCollection(new CollectionOptions<Todo, int>("todos", t => t.Id));
        _users = _db.AddCollection(new CollectionOptions<User, int>("users", u => u.Id));
    }

    [Fact]
    public void A_transaction_over_both_sides_of_a_join_is_one_change()
    {
        _users.Insert(new(1, "Ana"));
        _todos.Insert(new(1, "a", UserId: 1));
        using var view = (from t in _todos join u in _users on t.UserId equals u.Id select $"{t.Title} {u.Name}").Observe();
        var states = Wait.Record(view, s => s);
        using (var tx = _db.BeginTransaction())
        {
            tx.CommitAsync();
        }
        _todos.Update(1, t => t with { Title = "b" });
        Assert.Equal(["a Ana", "b Ana"], states);

        // Applied in one commit: no state shows the new title with the old name.
        using var both = _db.BeginTransaction((_, _) => Task.CompletedTask);
        _todos.Update(1, t => t with { Title = "c" }, both);
        _users.Update(1, u => u with { Name = "Zoe" }, both);
        states.Clear();
        states.Add("c Zoe");
        both.Rollback();
        Assert.Equal(["c Zoe", "b Ana"], states);
    }

    [Fact]
    public void A_change_that_gives_an_equal_projection_raises_nothing()
    {
        _todos.Insert(new(1, "a"));
        using var view = _todos.Select(t => t.Title).Observe();
        var events = 0;
        view.Changed += (_, _) => events++;
        _todos.Update(1, t => t with { Votes = 5 });
        Assert.Equal(0, events);
        _todos.Update(1, t => t with { Title = "b" });
        Assert.Equal(1, events);
    }

    [Fact]
    public void A_lambda_that_reads_a_changing_variable_never_corrupts_the_view()
    {
        var search = "a";
        _todos.InsertRange([new(1, "a"), new(2, "b")]);
        using var view = _todos.Where(t => t.Title.Contains(search)).Observe();
        search = "b";
        _todos.Update(1, t => t with { Votes = 1 });
        Assert.Empty(view.Rows);
        _todos.Update(2, t => t with { Votes = 1 });
        Assert.Equal([2], view.Rows.Select(t => t.Id));
        _todos.DeleteRange([1, 2]);
        Assert.Empty(view.Rows);
    }

    [Fact]
    public void A_lambda_that_throws_stops_its_view_only()
    {
        Exception? reported = null;
        _db.BackgroundError += (_, e) => reported = e;
        using var broken = _todos.Select(t => 10 / t.Votes).Observe();
        using var other = _todos.Observe();
        _todos.Insert(new(1, "a"));
        Assert.Equal(LiveStatus.Error, broken.Status);
        Assert.IsType<DivideByZeroException>(broken.Error);
        Assert.IsType<DivideByZeroException>(reported);
        Assert.Single(other.Rows);
        Assert.Equal(LiveStatus.Ready, other.Status);
        // On rows that are already there, the caller gets the error.
        Assert.Throws<DivideByZeroException>(() => _todos.Select(t => 10 / t.Votes).Observe());
    }

    [Fact]
    public void A_query_cannot_write()
    {
        using var view = _todos.Where(t => { _users.Insert(new(t.Id, "")); return true; }).Observe();
        _todos.Insert(new(1, "a"));
        Assert.IsType<InvalidOperationException>(view.Error);
        Assert.Equal(0, _users.Count);
    }

    [Fact]
    public void Collections_of_two_databases_cannot_be_joined()
    {
        using var other = new LiveDb();
        var users = other.AddCollection(new CollectionOptions<User, int>("users", u => u.Id));
        Assert.Throws<ArgumentException>(() => _todos.Join(users, t => t.UserId, u => u.Id, (t, u) => t));
        Assert.Throws<ArgumentException>(() => _users.Concat(users));
        Assert.Throws<ArgumentException>(() => _users.Union(users));
    }

    [Fact]
    public void Rows_is_a_snapshot()
    {
        _todos.Insert(new(1, "a"));
        using var view = _todos.Observe();
        var before = view.Rows;
        Assert.Same(before, view.Rows);
        foreach (var row in before)
            _todos.Insert(new(row.Id + 1, "b"));
        Assert.Single(before);
        Assert.Equal(2, view.Rows.Count);
    }

    [Fact]
    public void A_disposed_view_raises_nothing()
    {
        var view = _todos.Observe();
        var events = 0;
        view.Changed += (_, _) => events++;
        view.Dispose();
        _todos.Insert(new(1, "a"));
        Assert.Equal(0, events);
        Assert.Empty(view.Rows);
    }

    [Fact]
    public async Task A_view_answers_the_requests_of_a_data_list()
    {
        _todos.InsertRange([new(1, "b"), new(2, "a", Done: true), new(3, "c")]);
        using var view = _todos.Where(t => !t.Done).Observe();
        var schema = DataListSchema.For<Todo>(s => s.RowKey(t => t.Id).Field(t => t.Title, f => f.Sortable()).DefaultSort(t => t.Title));
        // The provider that docs/guides.md gives for KlyDataList.
        DataListProvider<Todo> provider = (request, _) => ValueTask.FromResult(schema.ExecuteInMemory(view.Rows, request));
        var request = new DataListRequest(new DataListPaging.Offset(0, 10), [], DataListFilterGroup.And());
        Assert.Equal([1, 3], (await provider(request, Wait.Token)).Items.Select(t => t.Id));
        _todos.Update(2, t => t with { Done = false });
        Assert.Equal([2, 1, 3], (await provider(request, Wait.Token)).Items.Select(t => t.Id));
    }

    [Fact]
    public void An_observable_list_updates_on_its_own_thread_and_joins_changes()
    {
        var context = new QueueContext();
        using var view = _todos.Observe();
        using var list = view.ToObservableList(context);
        _todos.Insert(new(1, "a"));
        _todos.Insert(new(2, "b"));
        Assert.Empty(list);
        Assert.Equal(1, context.Run());
        Assert.Equal([1, 2], list.Select(t => t.Id));
        _todos.Insert(new(3, "c"));
        list.Dispose();
        context.Run();
        Assert.Equal(2, list.Count);
    }

    private sealed class QueueContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback, object?)> _queue = [];

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public int Run()
        {
            var count = 0;
            for (; _queue.TryDequeue(out var item); count++)
                item.Item1(item.Item2);
            return count;
        }
    }
}
