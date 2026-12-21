using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Weir.Gateway.Usage;

/// <summary>
/// The <c>Weir</c> meter (SPEC §5.7). Names follow ADR-0004: <c>weir.*</c> instruments and attributes, because the
/// OpenTelemetry GenAI conventions are still in development.
/// </summary>
public sealed class WeirMetrics
{
    public const string MeterName = "Weir";

    private readonly Counter<long> _requests;
    private readonly Counter<long> _settleFailures;

    public WeirMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _requests = meter.CreateCounter<long>(
            "weir.requests",
            unit: "{request}",
            description: "Requests to /v1/*, by tenant, alias and outcome; includes those without a log row.");
        _settleFailures = meter.CreateCounter<long>(
            "weir.settle.failures",
            unit: "{failure}",
            description: "Settle or release statements that failed; their reservations stay in place (SPEC §5.4).");
    }

    /// <summary>One <c>/v1/*</c> request ended; <paramref name="tenant"/> is null before authentication.</summary>
    public void RequestCompleted(string? tenant, string? alias, string outcome) =>
        _requests.Add(1, new TagList
        {
            { "weir.tenant", tenant },
            { "weir.alias", alias },
            { "weir.outcome", outcome },
        });

    public void SettleFailed() => _settleFailures.Add(1);
}
