using System.Collections.Specialized;

namespace Klyroo.DB.Tests;

/// <summary>
/// Every operator against LINQ to Objects: after each random write, the incremental result must equal the query run again on a plain list, order included.
/// </summary>
public class QueryFuzzTests
{
    public sealed record Order(int Id, int? CustomerId, int Amount, string Tag);

    public sealed record Customer(int Id, string? City);

    private static readonly Dictionary<string, (Func<LiveCollection<Order, int>, LiveCollection<Customer, int>, LiveQuery<string>> Live,
        Func<List<Order>, List<Customer>, IEnumerable<string>> Linq)> _queries = new()
        {
            ["where select"] = (
            (o, _) => from x in o where x.Amount > 50 select $"{x.Id}:{x.Tag}",
            (o, _) => from x in o where x.Amount > 50 select $"{x.Id}:{x.Tag}"),
            ["orderby"] = (
            (o, _) => from x in o orderby x.Tag, x.Amount descending select $"{x.Id}:{x.Tag}:{x.Amount}",
            (o, _) => from x in o orderby x.Tag, x.Amount descending select $"{x.Id}:{x.Tag}:{x.Amount}"),
            ["orderby then where"] = (
            (o, _) => o.OrderByDescending(x => x.Amount).Where(x => x.Tag != "a").Select(x => $"{x.Id}:{x.Amount}"),
            (o, _) => o.OrderByDescending(x => x.Amount).Where(x => x.Tag != "a").Select(x => $"{x.Id}:{x.Amount}")),
            ["skip take"] = (
            (o, _) => o.OrderBy(x => x.Amount).Skip(3).Take(5).Select(x => $"{x.Id}:{x.Amount}"),
            (o, _) => o.OrderBy(x => x.Amount).Skip(3).Take(5).Select(x => $"{x.Id}:{x.Amount}")),
            ["take then where then order"] = (
            (o, _) => o.Take(10).Where(x => x.Amount % 2 == 0).OrderBy(x => x.Tag).Select(x => $"{x.Id}:{x.Tag}"),
            (o, _) => o.Take(10).Where(x => x.Amount % 2 == 0).OrderBy(x => x.Tag).Select(x => $"{x.Id}:{x.Tag}")),
            ["join"] = (
            (o, c) => from x in o join y in c on x.CustomerId equals y.Id select $"{x.Id}:{x.Tag}:{y.Id}:{y.City}",
            (o, c) => from x in o join y in c on x.CustomerId equals y.Id select $"{x.Id}:{x.Tag}:{y.Id}:{y.City}"),
            ["join on many, null keys"] = (
            (o, c) => from y in c join x in o on y.City equals x.Tag orderby y.Id descending select $"{y.Id}:{x.Id}",
            (o, c) => from y in c join x in o on y.City equals x.Tag orderby y.Id descending select $"{y.Id}:{x.Id}"),
            ["left join"] = (
            (o, c) => o.LeftJoin(c, x => x.CustomerId, y => y.Id, (x, y) => $"{x.Id}:{y?.Id}:{y?.City}"),
            (o, c) => o.LeftJoin(c, x => x.CustomerId, y => y.Id, (x, y) => $"{x.Id}:{y?.Id}:{y?.City}")),
            ["left join on many"] = (
            (o, c) => c.LeftJoin(o, y => y.City, x => x.Tag, (y, x) => $"{y.Id}:{x?.Id}"),
            (o, c) => c.LeftJoin(o, y => y.City, x => x.Tag, (y, x) => $"{y.Id}:{x?.Id}")),
            ["join into"] = (
            (o, c) => from y in c join x in o.OrderBy(x => x.Amount) on y.Id equals x.CustomerId into g select $"{y.Id}:{string.Join('+', g.Select(x => x.Id))}",
            (o, c) => from y in c join x in o.OrderBy(x => x.Amount) on y.Id equals x.CustomerId into g select $"{y.Id}:{string.Join('+', g.Select(x => x.Id))}"),
            ["group having"] = (
            (o, _) => from x in o group x by x.Tag into g where g.Count() > 1 orderby g.Key select $"{g.Key}:{g.Count()}:{g.Sum(x => x.Amount)}:{g.First().Id}",
            (o, _) => from x in o group x by x.Tag into g where g.Count() > 1 orderby g.Key select $"{g.Key}:{g.Count()}:{g.Sum(x => x.Amount)}:{g.First().Id}"),
            ["group null key, element"] = (
            (o, _) => from g in o.GroupBy(x => x.CustomerId, x => x.Amount) orderby g.Key select $"{g.Key}:{string.Join('+', g)}",
            (o, _) => from g in o.GroupBy(x => x.CustomerId, x => x.Amount) orderby g.Key select $"{g.Key}:{string.Join('+', g)}"),
            ["distinct"] = (
            (o, _) => o.OrderBy(x => x.Amount).Select(x => x.Tag).Distinct(),
            (o, _) => o.OrderBy(x => x.Amount).Select(x => x.Tag).Distinct()),
            ["self join"] = (
            (o, _) => from x in o join y in o on x.Tag equals y.Tag where x.Id < y.Id select $"{x.Id}<{y.Id}",
            (o, _) => from x in o join y in o on x.Tag equals y.Tag where x.Id < y.Id select $"{x.Id}<{y.Id}"),
            ["join then group"] = (
            (o, c) => from r in (from x in o join y in c on x.CustomerId equals y.Id select new { y.City, x.Amount })
                      group r by r.City into g
                      orderby g.Sum(r => r.Amount) descending, g.Key
                      select $"{g.Key}:{g.Sum(r => r.Amount)}",
            (o, c) => from r in (from x in o join y in c on x.CustomerId equals y.Id select new { y.City, x.Amount })
                      group r by r.City into g
                      orderby g.Sum(r => r.Amount) descending, g.Key
                      select $"{g.Key}:{g.Sum(r => r.Amount)}"),
            ["concat of two orders"] = (
            (o, c) => o.Where(x => x.Amount > 30).OrderByDescending(x => x.Amount).Select(x => $"{x.Tag}{x.Amount}").Concat(c.OrderBy(y => y.City).Select(y => $"{y.City}{y.Id}")),
            (o, c) => o.Where(x => x.Amount > 30).OrderByDescending(x => x.Amount).Select(x => $"{x.Tag}{x.Amount}").Concat(c.OrderBy(y => y.City).Select(y => $"{y.City}{y.Id}"))),
            ["concat with itself, three times, then page"] = (
            (o, c) => o.Concat(o.OrderBy(x => x.Amount)).Concat(o.Where(x => x.Amount > 50)).Skip(4).Take(30).Select(x => $"{x.Id}:{x.Amount}"),
            (o, c) => o.Concat(o.OrderBy(x => x.Amount)).Concat(o.Where(x => x.Amount > 50)).Skip(4).Take(30).Select(x => $"{x.Id}:{x.Amount}")),
            ["concat then order"] = (
            (o, c) => o.Select(x => (x.Tag, x.Id)).Concat(c.Select(y => (Tag: y.City ?? "", y.Id))).OrderBy(x => x.Tag).Select(x => $"{x}"),
            (o, c) => o.Select(x => (x.Tag, x.Id)).Concat(c.Select(y => (Tag: y.City ?? "", y.Id))).OrderBy(x => x.Tag).Select(x => $"{x}")),
            ["union"] = (
            (o, c) => o.OrderBy(x => x.Amount).Select(x => x.Tag).Union(c.Select(y => y.City ?? "none")),
            (o, c) => o.OrderBy(x => x.Amount).Select(x => x.Tag).Union(c.Select(y => y.City ?? "none"))),
            ["from in a list of the row"] = (
            (o, _) => from x in o orderby x.Tag from n in Enumerable.Range(x.Amount, x.Amount % 4) where n % 3 != 0 select $"{x.Id}:{n}",
            (o, _) => from x in o orderby x.Tag from n in Enumerable.Range(x.Amount, x.Amount % 4) where n % 3 != 0 select $"{x.Id}:{n}"),
            ["select many of a group"] = (
            (o, _) => o.GroupBy(x => x.Tag).OrderByDescending(g => g.Key).SelectMany(g => g.Take(2)).Select(x => $"{x.Tag}:{x.Id}"),
            (o, _) => o.GroupBy(x => x.Tag).OrderByDescending(g => g.Key).SelectMany(g => g.Take(2)).Select(x => $"{x.Tag}:{x.Id}")),
            ["count"] = (
            (o, _) => o.Where(x => x.Amount > 50).LiveCount().Query.Select(n => $"{n}"),
            (o, _) => [$"{o.Count(x => x.Amount > 50)}"]),
            ["any"] = (
            (o, _) => o.Where(x => x.Amount > 97).LiveAny().Query.Select(n => $"{n}"),
            (o, _) => [$"{o.Any(x => x.Amount > 97)}"]),
            ["sum"] = (
            (o, _) => o.LiveSum(x => x.Amount).Query.Select(n => $"{n}"),
            (o, _) => [$"{o.Sum(x => x.Amount)}"]),
            ["sum of decimals, zeros included"] = (
            (o, _) => o.Where(x => x.Amount > 80).LiveSum(x => x.Amount % 2 == 0 ? x.Amount : x.Amount * 1.10m).Query.Select(n => $"{n}"),
            (o, _) => [$"{o.Where(x => x.Amount > 80).Sum(x => x.Amount % 2 == 0 ? x.Amount : x.Amount * 1.10m)}"]),
            ["sum of doubles, not a number included"] = (
            (o, _) => o.Where(x => x.Amount > 90).LiveSum(x => x.Amount == 95 ? double.NaN : x.Amount * 0.1).Query.Select(n => $"{n:0.0000}"),
            (o, _) => [$"{o.Where(x => x.Amount > 90).Sum(x => x.Amount == 95 ? double.NaN : x.Amount * 0.1):0.0000}"]),
            ["first"] = (
            (o, _) => o.Where(x => x.Amount > 90).OrderBy(x => x.Tag).ThenByDescending(x => x.Amount).LiveFirst().Query.Select(x => $"{x?.Id}"),
            (o, _) => [$"{o.Where(x => x.Amount > 90).OrderBy(x => x.Tag).ThenByDescending(x => x.Amount).FirstOrDefault()?.Id}"]),
            ["count of a join"] = (
            (o, c) => (from x in o join y in c on x.CustomerId equals y.Id select x).LiveCount().Query.Select(n => $"{n}"),
            (o, c) => [$"{(from x in o join y in c on x.CustomerId equals y.Id select x).Count()}"]),
        };

    public sealed record Filter(int Min, int Page, int Size);

    /// <summary>The queries that follow a value, which changes between the writes.</summary>
    private static readonly Dictionary<string, (Func<LiveCollection<Order, int>, LiveCollection<Customer, int>, LiveParameter<Filter>, LiveQuery<string>> Live,
        Func<List<Order>, List<Customer>, Filter, IEnumerable<string>> Linq)> _queriesWithParameter = new()
        {
            ["where parameter"] = (
            (o, _, p) => o.Where(p, (x, f) => x.Amount > f.Min).Select(x => $"{x.Id}:{x.Amount}"),
            (o, _, f) => o.Where(x => x.Amount > f.Min).Select(x => $"{x.Id}:{x.Amount}")),
            ["search, order and page"] = (
            (o, _, p) => o.Where(p, (x, f) => x.Amount > f.Min).OrderBy(x => x.Tag).Skip(p, f => f.Page * f.Size).Take(p, f => f.Size).Select(x => $"{x.Id}:{x.Tag}"),
            (o, _, f) => o.Where(x => x.Amount > f.Min).OrderBy(x => x.Tag).Skip(f.Page * f.Size).Take(f.Size).Select(x => $"{x.Id}:{x.Tag}")),
            ["take parameter then where parameter"] = (
            (o, _, p) => o.OrderByDescending(x => x.Amount).Take(p, f => f.Size - 2).Where(p, (x, f) => x.Amount > f.Min).Select(x => $"{x.Id}"),
            (o, _, f) => o.OrderByDescending(x => x.Amount).Take(f.Size - 2).Where(x => x.Amount > f.Min).Select(x => $"{x.Id}")),
            ["skip parameter then take"] = (
            (o, _, p) => o.Skip(p, f => f.Page).Take(4).Select(x => $"{x.Id}"),
            (o, _, f) => o.Skip(f.Page).Take(4).Select(x => $"{x.Id}")),
            ["join of two queries with the same parameter"] = (
            (o, c, p) => from x in o.Where(p, (x, f) => x.Amount > f.Min) join y in c.Where(p, (y, f) => y.Id > f.Page) on x.CustomerId equals y.Id select $"{x.Id}:{y.Id}:{y.City}",
            (o, c, f) => from x in o.Where(x => x.Amount > f.Min) join y in c.Where(y => y.Id > f.Page) on x.CustomerId equals y.Id select $"{x.Id}:{y.Id}:{y.City}"),
            ["group after a parameter"] = (
            (o, _, p) => from x in o.Where(p, (x, f) => x.Amount > f.Min) group x by x.Tag into g orderby g.Key select $"{g.Key}:{g.Sum(x => x.Amount)}",
            (o, _, f) => from x in o.Where(x => x.Amount > f.Min) group x by x.Tag into g orderby g.Key select $"{g.Key}:{g.Sum(x => x.Amount)}"),
            ["count after a parameter"] = (
            (o, _, p) => o.Where(p, (x, f) => x.Amount > f.Min * 2).LiveCount().Query.Select(n => $"{n}"),
            (o, _, f) => [$"{o.Count(x => x.Amount > f.Min * 2)}"]),
        };

    /// <summary>More of them on demand: KLYROO_FUZZ_SEEDS=200.</summary>
    private static int Seeds => int.TryParse(Environment.GetEnvironmentVariable("KLYROO_FUZZ_SEEDS"), out var seeds) ? seeds : 8;

    public static TheoryData<string, int> Cases()
    {
        var cases = new TheoryData<string, int>();
        foreach (var name in _queries.Keys.Concat(_queriesWithParameter.Keys))
        {
            for (var seed = 0; seed < Seeds; seed++)
                cases.Add(name, seed);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Incremental_result_equals_linq(string name, int seed)
    {
        var random = new Random(seed);
        using var db = new LiveDb();
        var orders = db.AddCollection(new CollectionOptions<Order, int>("orders", o => o.Id));
        var customers = db.AddCollection(new CollectionOptions<Customer, int>("customers", c => c.Id));
        List<Order> orderModel = [];
        List<Customer> customerModel = [];
        var parameter = db.CreateParameter(new Filter(50, 0, 5));
        var (live, linq) = _queries.TryGetValue(name, out var plain) ? plain
            : (Live: (o, c) => _queriesWithParameter[name].Live(o, c, parameter), Linq: (o, c) => _queriesWithParameter[name].Linq(o, c, parameter.Value));
        // Half of the runs start from rows that are already there, so the first evaluation is covered too.
        if (seed % 2 == 0)
        {
            for (var i = 0; i < 25; i++)
                Write(null);
        }

        using var view = live(orders, customers).Observe();
        var byKey = new Dictionary<object, string>();
        foreach (var row in view.CurrentRows())
            byKey[row.Key] = row.Value;
        view.Changed += (_, e) =>
        {
            foreach (var change in e.Changes)
            {
                if (change.Kind == RowChangeKind.Added)
                {
                    Assert.True(byKey.TryAdd(change.Key, change.Current!));
                    continue;
                }
                Assert.Equal(byKey[change.Key], change.Previous);
                if (change.Kind == RowChangeKind.Removed)
                    byKey.Remove(change.Key);
                else
                    byKey[change.Key] = change.Current!;
            }
        };
        db.BackgroundError += (_, error) => Assert.Fail(error.ToString());

        for (var step = 0; step < 150; step++)
        {
            switch (random.Next(10))
            {
                // Several writes over both collections, seen as one step.
                case 0:
                    using (var transaction = db.BeginTransaction())
                    {
                        for (var i = random.Next(1, 60); i > 0; i--)
                            Write(transaction);
                        _ = transaction.CommitAsync();
                    }
                    break;
                // Writes that leave no trace.
                case 1:
                    var (ordersBefore, customersBefore) = (orderModel.ToList(), customerModel.ToList());
                    using (var transaction = db.BeginTransaction())
                    {
                        for (var i = random.Next(1, 10); i > 0; i--)
                            Write(transaction);
                        Check();
                    }
                    (orderModel, customerModel) = (ordersBefore, customersBefore);
                    break;
                case 2 when !_queries.ContainsKey(name):
                    parameter.Value = new(random.Next(100), random.Next(3), random.Next(8));
                    break;
                default:
                    Write(null);
                    break;
            }
            Check();
        }

        void Check()
        {
            var expected = linq(orderModel, customerModel).ToList();
            Assert.Equal(expected, view.Rows);
            Assert.Equal(expected, live(orders, customers).ToList());
            Assert.Equal(expected.Order(StringComparer.Ordinal), byKey.Values.Order(StringComparer.Ordinal));
        }

        void Write(LiveTransaction? transaction)
        {
            if (random.Next(3) == 0)
            {
                var customer = new Customer(random.Next(8), random.Next(4) == 0 ? null : Tag());
                var index = customerModel.FindIndex(c => c.Id == customer.Id);
                if (index < 0)
                {
                    customers.Insert(customer, transaction);
                    customerModel.Add(customer);
                }
                // A row deleted and inserted again in one open transaction keeps its place, and a plain list cannot say so: only delete outside.
                else if (transaction is null && random.Next(3) == 0)
                {
                    customers.Delete(customer.Id);
                    customerModel.RemoveAt(index);
                }
                else
                {
                    customers.Update(customer.Id, _ => customer, transaction);
                    customerModel[index] = customer;
                }
                return;
            }
            var order = new Order(random.Next(40), random.Next(5) == 0 ? null : random.Next(8), random.Next(100), Tag());
            var at = orderModel.FindIndex(o => o.Id == order.Id);
            if (at < 0)
            {
                orders.Insert(order, transaction);
                orderModel.Add(order);
            }
            else if (transaction is null && random.Next(3) == 0)
            {
                orders.Delete(order.Id);
                orderModel.RemoveAt(at);
            }
            else
            {
                orders.Update(order.Id, _ => order, transaction);
                orderModel[at] = order;
            }
        }

        string Tag() => ((char)('a' + random.Next(5))).ToString();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Observable_list_follows_the_view_event_by_event(int seed)
    {
        var random = new Random(seed);
        using var db = new LiveDb();
        var orders = db.AddCollection(new CollectionOptions<Order, int>("orders", o => o.Id));
        using var view = orders.OrderBy(o => o.Amount).Take(30).Observe();
        using var list = view.ToObservableList(null);
        // What a native control does with the events.
        var mirror = list.ToList();
        var kinds = new HashSet<NotifyCollectionChangedAction>();
        ((INotifyCollectionChanged)list).CollectionChanged += (_, e) =>
        {
            kinds.Add(e.Action);
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    mirror.Insert(e.NewStartingIndex, (Order)e.NewItems![0]!);
                    break;
                case NotifyCollectionChangedAction.Remove:
                    mirror.RemoveAt(e.OldStartingIndex);
                    break;
                case NotifyCollectionChangedAction.Replace:
                    mirror[e.NewStartingIndex] = (Order)e.NewItems![0]!;
                    break;
                case NotifyCollectionChangedAction.Move:
                    var moved = mirror[e.OldStartingIndex];
                    mirror.RemoveAt(e.OldStartingIndex);
                    mirror.Insert(e.NewStartingIndex, moved);
                    break;
                default:
                    mirror = [.. list];
                    break;
            }
        };
        for (var step = 0; step < 400; step++)
        {
            using var transaction = db.BeginTransaction();
            for (var i = random.Next(1, 8); i > 0; i--)
            {
                var order = new Order(random.Next(60), null, random.Next(100), "");
                if (!orders.Contains(order.Id))
                    orders.Insert(order, transaction);
                else if (random.Next(3) == 0)
                    orders.Delete(order.Id, transaction);
                else
                    orders.Update(order.Id, _ => order, transaction);
            }
            _ = transaction.CommitAsync();
            Assert.Equal(view.Rows, list);
            Assert.Equal(view.Rows, mirror);
        }
        Assert.Superset(new HashSet<NotifyCollectionChangedAction>
        {
            NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Replace, NotifyCollectionChangedAction.Move,
        }, kinds);
    }
}
