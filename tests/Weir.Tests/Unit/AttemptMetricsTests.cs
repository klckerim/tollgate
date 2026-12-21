using System.Net;
using Weir.Gateway.Providers;
using Weir.Gateway.Routing;
using Weir.Gateway.Usage;

namespace Weir.Tests.Unit;

/// <summary>Attribute values of the per-attempt metrics (SPEC §5.7, ADR-0004).</summary>
public sealed class AttemptMetricsTests
{
    [Theory]
    [InlineData(429, "rate_limited")]
    [InlineData(500, "server_error")]
    [InlineData(503, "server_error")]
    [InlineData(408, "timeout")]
    [InlineData(401, "client_error")]
    [InlineData(404, "client_error")]
    [InlineData(302, "redirect")]
    public void Fallback_reason_follows_the_status(int status, string reason)
    {
        Assert.Equal(reason, AttemptMetrics.FallbackReason(Responded(status)));
    }

    [Fact]
    public void Fallback_reason_without_a_status()
    {
        Assert.Equal("circuit_open", AttemptMetrics.FallbackReason(new AttemptResult(AttemptOutcome.Skipped, RequestSent: false)));
        Assert.Equal("timeout", AttemptMetrics.FallbackReason(new AttemptResult(AttemptOutcome.NoResponse, true, TimedOut: true)));
        Assert.Equal("connection_failed", AttemptMetrics.FallbackReason(new AttemptResult(AttemptOutcome.NoResponse, false)));
    }

    [Fact]
    public void Error_type_is_null_only_for_a_useful_answer()
    {
        var ok = Responded(200);
        Assert.Null(AttemptMetrics.ErrorType(ok, AttemptDecision.ForResponse(200, ResponseBody.JsonObject)));
        Assert.Equal(
            "invalid_response",
            AttemptMetrics.ErrorType(ok, AttemptDecision.ForResponse(200, ResponseBody.Other)));
        Assert.Equal("503", AttemptMetrics.ErrorType(Responded(503), AttemptDecision.ForResponse(503, ResponseBody.Other)));
        Assert.Equal("timeout", AttemptMetrics.ErrorType(new AttemptResult(AttemptOutcome.NoResponse, true, TimedOut: true), null));
        Assert.Equal("connection_failed", AttemptMetrics.ErrorType(new AttemptResult(AttemptOutcome.NoResponse, false), null));
        Assert.Equal("cancelled", AttemptMetrics.ErrorType(new AttemptResult(AttemptOutcome.Cancelled, true), null));
    }

    [Theory]
    [InlineData(600)]
    [InlineData(999)]
    [InlineData(42)]
    public void Error_type_of_a_status_outside_http_is_unknown(int status)
    {
        // A provider can send any three digits; each would otherwise be a new series of the histogram.
        Assert.Equal("unknown", AttemptMetrics.ErrorType(Responded(status), AttemptDecision.ForResponse(status, ResponseBody.Other)));
    }

    private static AttemptResult Responded(int status) =>
        new(AttemptOutcome.Responded, RequestSent: true, new UpstreamResponse(status, "application/json", null, "{}"u8.ToArray()));
}
