namespace Klyroo.DB.Tests;

/// <summary>Random writes against a server that refuses some of them and loses the connection: at the end, the app and the server agree.</summary>
public class ChaosTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    public async Task The_app_and_the_server_agree_in_the_end(int seed, bool durable)
    {
        var random = new Random(seed);
        var gate = new Lock();
        var server = new FakeServer([.. Enumerable.Range(0, 10).Select(i => new Todo(i, "s"))]);
        server.Before = async request =>
        {
            int dice, delay;
            lock (gate)
                (dice, delay) = (random.Next(10), random.Next(3));
            await Task.Delay(delay, Wait.Token);
            if (dice == 0)
                throw new InvalidOperationException("refused");
            // Without a storage, a lost connection is a refusal like another.
            if (dice == 1)
                throw new HttpRequestException("offline");
        };
        server.AfterRead = () => Task.Delay(1, Wait.Token);

        var storage = new MemoryLiveStorage();
        var transactions = new List<LiveTransaction>();
        var next = 100;
        for (var run = 0; run < 3; run++)
        {
            await using var db = new LiveDb(new() { Storage = durable ? storage : null, TimeProvider = new ShortDelays() });
            var errors = new List<Exception>();
            db.BackgroundError += (_, e) => { lock (errors) errors.Add(e); };
            var todos = db.AddCollection(server.Collection(retries: 50, persist: true));
            using var view = todos.OrderBy(t => t.Id).Observe();
            await view.WhenReadyAsync(Wait.Token).Soon();
            for (var step = 0; step < 150; step++)
            {
                int dice, pick;
                lock (gate)
                    (dice, pick) = (random.Next(10), random.Next(1000));
                var rows = view.Rows;
                switch (dice)
                {
                    case 0 or 1:
                        transactions.Add(todos.Insert(new(next++, "n")));
                        break;
                    case 2 when rows.Count > 5:
                        Try(() => todos.Delete(rows[pick % rows.Count].Id));
                        break;
                    case 3:
                        _ = todos.RefreshAsync(Wait.Token);
                        await Task.Delay(1, Wait.Token);
                        break;
                    case 4 when transactions.Count > 0:
                        transactions[^1].Rollback();
                        break;
                    case 5 when rows.Count > 2:
                        using (var tx = db.BeginTransaction())
                        {
                            Try(() => todos.Update(rows[pick % rows.Count].Id, t => t with { Title = $"t{pick}" }, tx), tx);
                            Try(() => todos.Insert(new(next++, "m"), tx), tx);
                            Try(() =>
                            {
                                _ = tx.CommitAsync();
                                return tx;
                            }, tx);
                        }
                        break;
                    default:
                        if (rows.Count > 0)
                            Try(() => todos.Update(rows[pick % rows.Count].Id, t => t with { Votes = t.Votes + 1 }));
                        break;
                }
            }
            // The first runs stop in the middle of the work.
            if (run < 2)
                continue;
            await Wait.Until(() => db.PendingTransactions.Count == 0);
            await todos.RefreshAsync(Wait.Token).Soon();
            Assert.Equal(server.Rows, view.Rows);
            Assert.DoesNotContain(view.Rows, t => todos.IsPending(t.Id));
            Assert.Empty(errors);
        }
        Assert.Empty(storage.Transactions);

        // Between two steps, a refresh can remove the row, and the refusal of an insert can end an open transaction that changed the inserted row.
        void Try(Func<LiveTransaction> write, LiveTransaction? open = null)
        {
            try
            {
                transactions.Add(write());
            }
            catch (KeyNotFoundException)
            {
            }
            catch (InvalidOperationException) when (open is { State: TransactionState.Failed, Error: DependentTransactionException })
            {
            }
        }
    }
}
