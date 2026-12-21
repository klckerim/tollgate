using Weir.Gateway.Routing;

namespace Weir.Tests.Unit;

/// <summary>The decision table of SPEC §5.5 with the Budget column of ADR-0003.</summary>
public sealed class AttemptDecisionTests
{
    private const AttemptAction Return = AttemptAction.Return;
    private const AttemptAction Invalid = AttemptAction.ReturnInvalidResponse;
    private const AttemptAction Fallback = AttemptAction.Fallback;
    private const AttemptBudget Usage = AttemptBudget.SettleUsage;
    private const AttemptBudget Estimate = AttemptBudget.SettleEstimate;
    private const AttemptBudget Release = AttemptBudget.Release;

    [Theory]
    // 2xx: an answer settles usage; anything else settles the estimate without a fallback (it could bill twice).
    [InlineData(200, ResponseBody.JsonObject, Return, Usage, false, false)]
    [InlineData(201, ResponseBody.JsonObject, Return, Usage, false, false)]
    [InlineData(200, ResponseBody.Other, Invalid, Estimate, false, false)]
    [InlineData(200, ResponseBody.TooLarge, Invalid, Estimate, false, false)]
    // ...and a body that stalled or broke off after the 2xx status is also a breaker failure.
    [InlineData(200, ResponseBody.ReadFailed, Invalid, Estimate, true, false)]
    [InlineData(299, ResponseBody.Other, Invalid, Estimate, false, false)]
    // 429, 408, 5xx: next target, released, a breaker failure.
    [InlineData(429, ResponseBody.JsonObject, Fallback, Release, true, false)]
    [InlineData(408, ResponseBody.Other, Fallback, Release, true, false)]
    [InlineData(500, ResponseBody.JsonObject, Fallback, Release, true, false)]
    [InlineData(503, ResponseBody.TooLarge, Fallback, Release, true, false)]
    [InlineData(500, ResponseBody.ReadFailed, Fallback, Release, true, false)]
    [InlineData(599, ResponseBody.Other, Fallback, Release, true, false)]
    // 401, 402, 403, 407: our key, account or proxy; counted by the breaker, never passed through.
    // 404 and 3xx: our model id or BaseUrl; not counted.
    [InlineData(401, ResponseBody.JsonObject, Fallback, Release, true, true)]
    [InlineData(402, ResponseBody.JsonObject, Fallback, Release, true, true)]
    [InlineData(403, ResponseBody.Other, Fallback, Release, true, true)]
    [InlineData(407, ResponseBody.Other, Fallback, Release, true, true)]
    [InlineData(404, ResponseBody.JsonObject, Fallback, Release, false, true)]
    [InlineData(301, ResponseBody.Other, Fallback, Release, false, true)]
    [InlineData(302, ResponseBody.TooLarge, Fallback, Release, false, true)]
    [InlineData(307, ResponseBody.JsonObject, Fallback, Release, false, true)]
    // Any other 4xx blames the request: passed through, released, no fallback, not a breaker failure.
    [InlineData(400, ResponseBody.JsonObject, Return, Release, false, false)]
    [InlineData(413, ResponseBody.Other, Return, Release, false, false)]
    [InlineData(422, ResponseBody.JsonObject, Return, Release, false, false)]
    // ...unless there is nothing to pass on (SPEC §5.1: an oversized non-2xx is an attempt failure).
    [InlineData(400, ResponseBody.TooLarge, Fallback, Release, false, false)]
    [InlineData(422, ResponseBody.ReadFailed, Fallback, Release, false, false)]
    // Statuses HTTP doesn't define count as the provider failing.
    [InlineData(100, ResponseBody.Other, Fallback, Release, true, false)]
    [InlineData(600, ResponseBody.Other, Fallback, Release, true, false)]
    public void Response_is_decided_by_its_status(
        int status, ResponseBody body, AttemptAction action, AttemptBudget budget, bool breakerFailure, bool configError)
    {
        Assert.Equal(new AttemptDecision(action, budget, breakerFailure, configError), AttemptDecision.ForResponse(status, body));
    }

    [Theory]
    [InlineData(true, AttemptBudget.SettleEstimate)]
    [InlineData(false, AttemptBudget.Release)]
    public void No_response_falls_back_and_bills_the_estimate_only_once_the_body_was_sent(bool sent, AttemptBudget budget)
    {
        var decision = AttemptDecision.ForNoResponse(sent);

        Assert.Equal(AttemptAction.Fallback, decision.Action);
        Assert.Equal(budget, decision.Budget);
        Assert.True(decision.BreakerFailure);
        Assert.False(decision.ProviderConfigError);
    }

    [Theory]
    [InlineData(true, AttemptBudget.SettleEstimate)]
    [InlineData(false, AttemptBudget.Release)]
    public void Abandoned_attempt_stops_and_bills_the_estimate_only_once_the_body_was_sent(bool sent, AttemptBudget budget)
    {
        var decision = AttemptDecision.ForAbandoned(sent);

        Assert.Equal(AttemptAction.Stop, decision.Action);
        Assert.Equal(budget, decision.Budget);
        Assert.False(decision.BreakerFailure); // the client or Weir gave up, not the provider
        Assert.False(decision.ProviderConfigError);
    }

    [Fact]
    public void Only_a_sent_attempt_without_a_usable_answer_or_a_2xx_is_billed_at_the_estimate()
    {
        // ADR-0003's principle over every status: a response other than 2xx always says the provider didn't do the work.
        for (var status = 100; status < 700; status++)
        {
            foreach (var body in Enum.GetValues<ResponseBody>())
            {
                var decision = AttemptDecision.ForResponse(status, body);
                var expected = status is >= 200 and < 300
                    ? body == ResponseBody.JsonObject ? AttemptBudget.SettleUsage : AttemptBudget.SettleEstimate
                    : AttemptBudget.Release;
                Assert.Equal(expected, decision.Budget);
            }
        }
    }
}
