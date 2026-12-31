namespace Klyroo.DB;

/// <summary>What a view depends on: a collection, or a parameter. The methods marked "locked" run inside the lock of the database.</summary>
internal interface IEngineInput
{
    LiveStatus Status { get; }

    Exception? Error { get; }

    /// <summary>Completes with the first load.</summary>
    Task Ready { get; }

    void Acquire();

    void Release();

    /// <summary>Locked. Says in the tick what changed.</summary>
    void Flush(Tick tick);
}

/// <summary>
/// A value that queries follow: the text of a search box, a page, a selected project. Create it with <see cref="LiveDb.CreateParameter"/>, give it to
/// <see cref="LiveQuery{T}.Where{TValue}(LiveParameter{TValue}, Func{T, TValue, bool})"/>, <c>Skip</c> or <c>Take</c>, and set <see cref="Value"/>: the views that use
/// it go from the old rows to the new ones in one step, and stay the same views.
/// </summary>
/// <typeparam name="T">The type of the value. Use an immutable type with an equality. For several values that change together, use one record.</typeparam>
public sealed class LiveParameter<T> : IEngineInput
{
    private T _value;

    internal LiveParameter(LiveDb db, T value) => (Db, _value) = (db, value);

    /// <summary>The database whose queries can use it.</summary>
    public LiveDb Db { get; }

    /// <summary>
    /// The value. When it is set to a different one, the views are up to date before the setter returns. It can be set from any thread, and not from the lambda of a query.
    /// </summary>
    public T Value
    {
        get => Db.Locked(() => _value);
        set => Db.Commit(() =>
        {
            if (EqualityComparer<T>.Default.Equals(_value, value))
                return;
            _value = value;
            Db.MarkDirty(this);
        });
    }

    LiveStatus IEngineInput.Status => LiveStatus.Ready;

    Exception? IEngineInput.Error => null;

    Task IEngineInput.Ready => Task.CompletedTask;

    void IEngineInput.Acquire() { }

    void IEngineInput.Release() { }

    void IEngineInput.Flush(Tick tick) => tick.Set(this);
}
