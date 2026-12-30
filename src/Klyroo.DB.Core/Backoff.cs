namespace Klyroo.DB;

internal static class Backoff
{
    /// <summary>One second, doubled at each attempt, with up to 20 % more so that clients cut off together do not come back together.</summary>
    public static TimeSpan Delay(int attempt, TimeSpan max)
    {
        var seconds = Math.Min(Math.Pow(2, Math.Min(attempt - 1, 20)), max.TotalSeconds);
        return TimeSpan.FromSeconds(seconds * (1 + (Random.Shared.NextDouble() * 0.2)));
    }
}

/// <summary>A delay that can be cut short, once.</summary>
internal sealed class Signal
{
    private readonly TaskCompletionSource _set = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Set() => _set.TrySetResult();

    public async Task WaitAsync(TimeSpan delay, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        try
        {
            await _set.Task.WaitAsync(delay, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The delay is over.
        }
    }
}
