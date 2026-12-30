namespace Klyroo.DB.Tests;

public class ThreadingTests
{
    [Fact]
    public async Task Writes_from_many_threads_leave_every_view_right()
    {
        await using var db = new LiveDb();
        var errors = new List<Exception>();
        db.BackgroundError += (_, e) => { lock (errors) errors.Add(e); };
        var server = new FakeServer([.. Enumerable.Range(0, 50).Select(i => new Todo(i, "s", UserId: i % 5))]);
        var todos = db.AddCollection(server.Collection());
        var users = db.AddCollection(new CollectionOptions<User, int>("users", u => u.Id));
        users.InsertRange(Enumerable.Range(0, 5).Select(i => new User(i, $"u{i}")));
        var query = from t in todos join u in users on t.UserId equals u.Id orderby t.Votes descending, t.Id select $"{t.Id}:{t.Votes}:{u.Name}";
        using var view = query.Observe();
        await view.WhenReadyAsync(Wait.Token).Soon();
        var order = 0;
        var overlapping = 0;
        view.Changed += (_, _) =>
        {
            if (Interlocked.Increment(ref order) != 1)
                Interlocked.Increment(ref overlapping);
            _ = view.Rows.Count;
            Interlocked.Decrement(ref order);
        };

        var writes = new System.Collections.Concurrent.ConcurrentBag<Task>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(thread => Task.Run(() =>
        {
            var random = new Random(thread);
            for (var i = 0; i < 150; i++)
            {
                var id = random.Next(50);
                switch (random.Next(6))
                {
                    case 0:
                        writes.Add(todos.Insert(new(1000 + (thread * 1000) + i, "n", UserId: id % 5)).Persisted);
                        break;
                    case 1:
                        users.Update(id % 5, u => u with { Name = $"u{random.Next(100)}" });
                        break;
                    case 2:
                        _ = todos.RefreshAsync(Wait.Token);
                        break;
                    case 3:
                        Assert.InRange(view.Rows.Count, 50, 2000);
                        using (query.Observe()) { }
                        break;
                    default:
                        writes.Add(todos.Update(id, t => t with { Votes = t.Votes + 1 }).Persisted);
                        break;
                }
            }
        }))).WaitAsync(TimeSpan.FromSeconds(30), Wait.Token);
        await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(30), Wait.Token);
        await todos.RefreshAsync(Wait.Token).Soon();

        Assert.Empty(errors);
        Assert.Equal(0, overlapping);
        Assert.Equal(server.Rows, todos.ToList().OrderBy(t => t.Id));
        // No increment was lost: each write started from the one before.
        Assert.Equal(writes.Count, server.Rows.Sum(t => t.Votes) + server.Rows.Count(t => t.Id >= 1000));
        Assert.Equal(query.ToList(), view.Rows);
    }
}
