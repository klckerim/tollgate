using System.Diagnostics.Metrics;

namespace Weir.Gateway.Usage;

/// <summary>The <c>Weir</c> meter (SPEC §5.7). The other instruments arrive in step 8.</summary>
public sealed class WeirMetrics
{
    public const string MeterName = "Weir";

    private readonly Counter<long> _settleFailures;

    public WeirMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _settleFailures = meter.CreateCounter<long>(
            "weir.settle.failures",
            unit: "{failure}",
            description: "Settle or release statements that failed; their reservations stay in place (SPEC §5.4).");
    }

    public void SettleFailed() => _settleFailures.Add(1);
}
