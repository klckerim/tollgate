using System.Diagnostics;
using System.Diagnostics.Metrics;
using Weir.Gateway.Budget;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Usage;

/// <summary>
/// The <c>Weir</c> meter (SPEC §5.7). Names follow ADR-0004: <c>weir.*</c> instruments and attributes, because the
/// OpenTelemetry GenAI conventions are still in development.
/// </summary>
public sealed class WeirMetrics
{
    public const string MeterName = "Weir";

    /// <summary>
    /// The GenAI conventions' recommended buckets for an inference call's duration, in seconds (ADR-0004): the
    /// defaults stop at 10 s, and a completion often takes longer.
    /// </summary>
    public static readonly IReadOnlyList<double> UpstreamDurationBuckets =
        [0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60];

    private readonly Counter<long> _requests;
    private readonly Counter<long> _tokens;
    private readonly Counter<double> _costUsd;
    private readonly Counter<long> _fallbacks;
    private readonly Histogram<double> _upstreamDuration;
    private readonly Counter<long> _settleFailures;
    private readonly Counter<long> _pricingMissing;
    private readonly Counter<long> _finishReasons;
    private readonly Counter<long> _budgetOverruns;

    public WeirMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _requests = meter.CreateCounter<long>(
            "weir.requests",
            unit: "{request}",
            description: "Requests to /v1/*, by tenant, alias and outcome; includes those without a log row.");
        _tokens = meter.CreateCounter<long>(
            "weir.tokens",
            unit: "{token}",
            description: "Tokens billed per attempt: the provider's usage, or the estimate where it may have billed.");
        _costUsd = meter.CreateCounter<double>(
            "weir.cost.usd",
            unit: "USD",
            description: "Cost of the billed tokens at the configured prices; unpriced models are left out.");
        _fallbacks = meter.CreateCounter<long>(
            "weir.fallbacks",
            unit: "{fallback}",
            description: "Moves from one alias target to the next, by the provider left and why.");
        _upstreamDuration = meter.CreateHistogram(
            "weir.upstream.duration",
            unit: "s",
            description: "Duration of each upstream attempt that was made (skipped targets are not attempts).",
            tags: null,
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = UpstreamDurationBuckets });
        _pricingMissing = meter.CreateCounter<long>(
            "weir.pricing.missing",
            unit: "{attempt}",
            description: "Billed attempts on a model without a configured price; their cost_usd is null (SPEC §6).");
        _finishReasons = meter.CreateCounter<long>(
            "weir.finish_reasons",
            unit: "{completion}",
            description: "Answers by why they ended and whose completion limit applied; 'length' under 'alias_cap' means the cap cut them.");
        _budgetOverruns = meter.CreateCounter<long>(
            "weir.budget.overruns",
            unit: "{settlement}",
            description: "Settlements where the cost, or only the prompt, was above what was reserved for it (SPEC §12).");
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

    /// <summary>An attempt was billed: the provider's reported usage, or the estimate (ADR-0003).</summary>
    public void UsageBilled(string tenant, RouteTarget target, long inputTokens, long outputTokens, decimal? costUsd, bool priced)
    {
        ArgumentNullException.ThrowIfNull(target);
        _tokens.Add(inputTokens, TokenTags(tenant, target, "input"));
        _tokens.Add(outputTokens, TokenTags(tenant, target, "output"));
        if (costUsd is { } cost)
        {
            _costUsd.Add((double)cost, new TagList
            {
                { "weir.tenant", tenant },
                { "weir.provider", target.Provider },
                { "weir.model", target.Model },
            });
        }
        else if (!priced)
        {
            _pricingMissing.Add(1, new TagList { { "weir.provider", target.Provider }, { "weir.model", target.Model } });
        }
    }

    /// <summary>
    /// An answer ended; <paramref name="reason"/> is null when the provider gave none Weir knows.
    /// <paramref name="capApplied"/>: the completion limit was the alias's cap, not the client's (ADR-0008).
    /// </summary>
    public void AnswerFinished(string alias, RouteTarget target, string? reason, bool capApplied)
    {
        ArgumentNullException.ThrowIfNull(target);
        _finishReasons.Add(1, new TagList
        {
            { "weir.alias", alias },
            { "weir.provider", target.Provider },
            { "weir.model", target.Model },
            { "weir.finish_reason", reason ?? FinishReasons.Unknown },
            { "weir.completion_limit", capApplied ? "alias_cap" : "client" },
        });
    }

    /// <summary>
    /// Compares a bill with its reservation (SPEC §0, §12). <c>reservation</c>: the whole cost was higher, so the day may end
    /// over its limit. <c>prompt</c>: only the prompt was, and unused completion made up for it; the margin is too small, and
    /// a longer answer would have overrun.
    /// </summary>
    public void Settled(RouteTarget target, TokenEstimate reserved, BilledTokens billed)
    {
        ArgumentNullException.ThrowIfNull(target);
        var overrun = billed.Total > reserved.Total ? "reservation"
            : billed.Input > reserved.PromptTokens ? "prompt"
            : null;
        if (overrun is not null)
        {
            _budgetOverruns.Add(1, new TagList
            {
                { "weir.provider", target.Provider },
                { "weir.model", target.Model },
                { "weir.overrun", overrun },
            });
        }
    }

    public void FallbackTaken(string alias, string fromProvider, string reason) =>
        _fallbacks.Add(1, new TagList
        {
            { "weir.alias", alias },
            { "weir.from_provider", fromProvider },
            { "weir.fallback.reason", reason },
        });

    /// <summary>One upstream attempt ended; <paramref name="errorType"/> is null when it answered usefully.</summary>
    public void UpstreamAttempted(RouteTarget target, TimeSpan duration, string? errorType)
    {
        ArgumentNullException.ThrowIfNull(target);
        _upstreamDuration.Record(duration.TotalSeconds, new TagList
        {
            { "weir.provider", target.Provider },
            { "weir.model", target.Model },
            { "error.type", errorType },
        });
    }

    public void SettleFailed() => _settleFailures.Add(1);

    private static TagList TokenTags(string tenant, RouteTarget target, string type) => new()
    {
        { "weir.tenant", tenant },
        { "weir.provider", target.Provider },
        { "weir.model", target.Model },
        { "weir.token.type", type },
    };
}
