using System.Collections.Concurrent;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Weir.Tests.Infrastructure;

/// <summary>
/// Collects the errors the generic host logs when it fails to start, so a test can tell why an in-memory app's startup
/// failed even when <see cref="WebApplicationFactory{TEntryPoint}"/> throws something else.
/// </summary>
/// <remarks>
/// Why the thrown exception isn't enough: with the minimal hosting model the app's own <c>await app.RunAsync()</c>
/// starts the host on the entry-point thread while the factory waits for that start in
/// <c>DeferredHost.StartAsync</c>. When start fails (e.g. <c>ValidateOnStart</c>), <c>RunAsync</c> disposes the host
/// before the exception reaches the factory. If the factory thread asks the host's services for
/// <c>IHostApplicationLifetime</c> only after that dispose, it throws <see cref="ObjectDisposedException"/> and the real
/// error is lost (seen on CI; reproduced by delaying the factory between building and starting the host). The host
/// logs the real error before it disposes, so this log is complete in both orders.
/// </remarks>
public sealed class HostStartupErrors : ILoggerProvider
{
    private const string HostCategory = "Microsoft.Extensions.Hosting.Internal.Host";

    private readonly ConcurrentQueue<Exception> _errors = new();

    /// <summary>
    /// Runs <paramref name="start"/>, which must throw, and returns the thrown exception followed by every startup error
    /// the host logged.
    /// </summary>
    public string Describe(Action start)
    {
        var thrown = Assert.ThrowsAny<Exception>(start);
        return string.Join(Environment.NewLine, [thrown.ToString(), .. _errors.Select(error => error.ToString())]);
    }

    public ILogger CreateLogger(string categoryName) =>
        categoryName == HostCategory ? new ErrorCollector(_errors) : NullLogger.Instance;

    public void Dispose()
    {
    }

    private sealed class ErrorCollector(ConcurrentQueue<Exception> errors) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel) && exception is not null)
            {
                errors.Enqueue(exception);
            }
        }
    }
}
