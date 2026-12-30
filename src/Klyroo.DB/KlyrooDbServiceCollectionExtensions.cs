using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Klyroo.DB;

/// <summary>Registers a <see cref="LiveDb"/> in the dependency injection container.</summary>
public static class KlyrooDbServiceCollectionExtensions
{
    /// <summary>
    /// Registers a database, unless it already is. Its constructor receives a <see cref="LiveDbOptions"/> and any service. Errors that no caller can receive, and
    /// failed transactions, are written to the log.
    /// </summary>
    /// <typeparam name="TDb">The class of the database.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Changes the settings: the storage, the retries.</param>
    /// <param name="lifetime">
    /// The default, <see cref="ServiceLifetime.Scoped"/>, gives one database per circuit in Blazor Server and one per app in WebAssembly. A .NET MAUI app that
    /// shares it with native pages can use a singleton. On a server, a singleton would show the rows of a user to the others.
    /// </param>
    /// <returns>The same collection, to chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddKlyrooDB<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDb>(
        this IServiceCollection services, Action<IServiceProvider, LiveDbOptions>? configure = null, ServiceLifetime lifetime = ServiceLifetime.Scoped)
        where TDb : LiveDb
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAdd(new ServiceDescriptor(typeof(TDb), Create, lifetime));
        return services;

        object Create(IServiceProvider provider)
        {
            var options = new LiveDbOptions();
            configure?.Invoke(provider, options);
            var db = ActivatorUtilities.CreateInstance<TDb>(provider, options);
            if (provider.GetService<ILoggerFactory>()?.CreateLogger<TDb>() is { } logger)
            {
                db.BackgroundError += (_, error) => LogBackgroundError(logger, error);
                db.TransactionFailed += (_, transaction) => LogTransactionFailed(logger, transaction.Error, transaction.Id);
            }
            return db;
        }
    }

    private static readonly Action<ILogger, Exception?> _backgroundError =
        LoggerMessage.Define(LogLevel.Error, new(1, "BackgroundError"), "An error in the background of the database.");

    private static readonly Action<ILogger, Guid, Exception?> _transactionFailed =
        LoggerMessage.Define<Guid>(LogLevel.Warning, new(2, "TransactionFailed"), "The transaction {TransactionId} failed and was rolled back.");

    private static void LogBackgroundError(ILogger logger, Exception error) => _backgroundError(logger, error);

    private static void LogTransactionFailed(ILogger logger, Exception? error, Guid id) => _transactionFailed(logger, id, error);
}
