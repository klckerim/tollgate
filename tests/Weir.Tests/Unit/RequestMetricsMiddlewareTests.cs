using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Unit;

/// <summary>
/// How <c>UseRequestMetrics</c> resolves an outcome nothing else named (SPEC §5.7). Run directly: TestServer can't
/// make a client leave halfway through sending its body.
/// </summary>
public sealed class RequestMetricsMiddlewareTests
{
    [Theory]
    // The client left while its body was read: the read throws, and no log row names the outcome.
    [InlineData(true, true, null, "client_disconnected")]
    [InlineData(true, false, null, "client_disconnected")]
    // An exception with the client still there is a bug.
    [InlineData(false, true, null, "internal_error")]
    // A named outcome wins, unless the request then failed.
    [InlineData(true, false, "ok", "ok")]
    [InlineData(false, true, "ok", "internal_error")]
    public async Task Outcome_without_a_log_row(bool clientLeft, bool throws, string? named, string expected)
    {
        await using var services = new ServiceCollection().AddMetrics().AddSingleton<WeirMetrics>().BuildServiceProvider();
        using var requests = new MetricRecorder(services, WeirMetrics.MeterName, "weir.requests");
        var app = new ApplicationBuilder(services);
        app.UseRequestMetrics();
        app.Run(context =>
        {
            if (named is not null)
            {
                context.SetOutcome(named);
            }

            return throws ? throw new OperationCanceledException() : Task.CompletedTask;
        });
        var pipeline = app.Build();
        using var left = new CancellationTokenSource();
        if (clientLeft)
        {
            await left.CancelAsync();
        }

        var context = new DefaultHttpContext { RequestServices = services, RequestAborted = left.Token };
        context.Request.Path = "/v1/chat/completions";

        if (throws)
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => pipeline(context));
        }
        else
        {
            await pipeline(context);
        }

        Assert.Equal(expected, Assert.Single(requests.Measurements).Tag("weir.outcome"));
    }
}
