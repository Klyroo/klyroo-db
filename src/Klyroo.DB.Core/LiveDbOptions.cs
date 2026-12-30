using System.Net;

namespace Klyroo.DB;

/// <summary>The settings of a <see cref="LiveDb"/>.</summary>
public sealed class LiveDbOptions
{
    /// <summary>
    /// Where the collections that set <see cref="CollectionOptions{T,TKey}.PersistWith"/> keep their rows and their waiting writes. The default is nowhere. The
    /// database disposes it.
    /// </summary>
    public ILiveStorage? Storage { get; set; }

    /// <summary>The clock used for delays and dates. Replace it in tests.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Tells whether a durable transaction that failed must be sent again, from its error and the number of attempts so far. The others wait behind it, so say no
    /// to an error that will not go away. The default is <see cref="IsTransient"/>. A transaction that is not durable is never sent again.
    /// </summary>
    public Func<Exception, int, bool> ShouldRetry { get; set; } = IsTransient;

    /// <summary>The longest delay between two attempts. The first is one second, and it doubles each time. The default is five minutes.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The default of <see cref="ShouldRetry"/>. No answer at all (no network, a timeout) is retried for ever. An answer that asks to come back later (408, 429,
    /// 500, 502, 503, 504) is retried ten times. Anything else is a refusal.
    /// </summary>
    /// <param name="error">The error.</param>
    /// <param name="attempts">The number of attempts so far.</param>
    /// <returns>Whether to send again.</returns>
    public static bool IsTransient(Exception error, int attempts) => error switch
    {
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: { } status } => attempts < 10 && status is (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout),
        // An HttpClient that times out throws a cancellation whose cause is a TimeoutException.
        OperationCanceledException { InnerException: TimeoutException } => true,
        TimeoutException or IOException => true,
        _ => false,
    };
}
