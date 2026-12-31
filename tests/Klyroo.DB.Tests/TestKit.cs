using System.Text.Json.Serialization;

namespace Klyroo.DB.Tests;

public sealed record Todo(int Id, string Title, bool Done = false, int? UserId = null, int Votes = 0);

public sealed record User(int Id, string Name);

[JsonSerializable(typeof(Todo))]
[JsonSerializable(typeof(User))]
internal sealed partial class TestJson : JsonSerializerContext;

/// <summary>A clock that moves only when the test says so.</summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _now;
    }

    public override long GetTimestamp() => GetUtcNow().Ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _now += by;
            due = [.. _timers.Where(t => t.Due <= _now).OrderBy(t => t.Due)];
            foreach (var timer in due)
                _timers.Remove(timer);
        }
        foreach (var timer in due)
            timer.Fire();
    }

    private sealed class ManualTimer(ManualTime time, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset Due { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (time._gate)
            {
                time._timers.Remove(this);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    Due = time._now + dueTime;
                    time._timers.Add(this);
                }
            }
            return true;
        }

        public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>The real clock, with delays a thousand times shorter: several failures in a row do not make a test wait for seconds.</summary>
internal sealed class ShortDelays : TimeProvider
{
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        base.CreateTimer(callback, state, Shorten(dueTime), Shorten(period));

    private static TimeSpan Shorten(TimeSpan delay) => delay > TimeSpan.Zero ? delay / 1000 : delay;
}

/// <summary>A server with one table. Requests can be held, to order them by hand.</summary>
internal sealed class FakeServer
{
    private readonly Lock _gate = new();
    private readonly Dictionary<int, Todo> _rows = [];

    public FakeServer(params Todo[] rows)
    {
        foreach (var row in rows)
            _rows[row.Id] = row;
    }

    public int Fetches;

    public List<string> Log { get; } = [];

    /// <summary>What a request awaits before the server handles it.</summary>
    public Func<string, Task> Before { get; set; } = _ => Task.CompletedTask;

    /// <summary>What a fetch awaits after the server read the rows.</summary>
    public Func<Task> AfterRead { get; set; } = () => Task.CompletedTask;

    public Todo[] Rows
    {
        get
        {
            lock (_gate)
                return [.. _rows.Values.OrderBy(r => r.Id)];
        }
    }

    public void Set(Todo row)
    {
        lock (_gate)
            _rows[row.Id] = row;
    }

    public void Remove(int id)
    {
        lock (_gate)
            _rows.Remove(id);
    }

    public async Task<IEnumerable<Todo>?> FetchAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Fetches);
        await Before("fetch");
        var rows = Rows;
        await AfterRead();
        return rows;
    }

    public async Task SaveAsync(MutationContext<Todo, int> context, CancellationToken cancellationToken)
    {
        foreach (var mutation in context.Mutations)
        {
            var entry = $"{mutation.Kind} {mutation.Key} {mutation.Modified?.Title}".Trim();
            await Before(entry);
            lock (_gate)
            {
                Log.Add(entry);
                if (mutation.Kind == MutationKind.Delete)
                    _rows.Remove(mutation.Key);
                else
                    _rows[mutation.Key] = mutation.Modified!;
            }
        }
    }

    public QueryCollectionOptions<Todo, int> Collection(string name = "todos", int retries = 0, TimeSpan? interval = null, bool persist = false) => new()
    {
        Name = name,
        Key = t => t.Id,
        Fetch = FetchAsync,
        Retries = retries,
        RefetchInterval = interval,
        OnInsert = SaveAsync,
        OnUpdate = SaveAsync,
        OnDelete = SaveAsync,
        PersistWith = persist ? TestJson.Default.Todo : null,
    };
}

internal static class Wait
{
    public static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Waits for something that happens on another thread. Fails after ten seconds.</summary>
    public static async Task Until(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        var until = Environment.TickCount64 + 10_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < until, $"Never true: {what}");
            await Task.Delay(1, Token);
        }
    }

    public static Task Soon(this Task task) => task.WaitAsync(TimeSpan.FromSeconds(10), Token);

    /// <summary>Records every state of a view that a component could show.</summary>
    public static List<string> Record<T>(LiveView<T> view, Func<T, string> text)
    {
        List<string> states = [string.Join(",", view.Rows.Select(text))];
        view.Changed += (_, _) =>
        {
            var state = string.Join(",", view.Rows.Select(text));
            if (states[^1] != state)
                states.Add(state);
        };
        return states;
    }
}
