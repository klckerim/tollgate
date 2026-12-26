using System.Globalization;
using Weir.Gateway.Budget;

namespace Weir.Gateway.Endpoints;

/// <summary>
/// What a client reads when the budget refuses its request: what the request needs, what is left, and what would help
/// (SPEC §5.1, ADR-0008). English number format, whatever the machine's culture.
/// </summary>
public static class BudgetMessages
{
    /// <summary>
    /// For <c>429 budget_exceeded</c>. Without <paramref name="left"/>, or when enough has been freed since the refusal,
    /// the message leaves the number out: it would contradict the refusal.
    /// </summary>
    public static string Exceeded(TokenEstimate estimate, CompletionLimits limits, BudgetLeft? left)
    {
        if (left is not { } known || known.Tokens >= estimate.Total)
        {
            return $"{Needs(estimate)}, more than what was left of today's budget. Send a smaller {limits.Field}, or try again after 00:00 UTC.";
        }

        var advice = SmallerLimitHelps(estimate, limits, known.Tokens)
            ? $"Send a smaller {limits.Field}, or try again after 00:00 UTC."
            : "Try again after 00:00 UTC.";
        return $"{Needs(estimate)} and {Number(known.Tokens)} of today's {Number(known.DailyLimit)} are left. {advice}";
    }

    /// <summary>For the 400 of a request that doesn't fit into a whole day (SPEC §5.4 step 1).</summary>
    public static string OverDailyLimit(TokenEstimate estimate, CompletionLimits limits, long dailyLimit)
    {
        var advice = SmallerLimitHelps(estimate, limits, dailyLimit) ? $"Send a smaller {limits.Field}" : "Send a shorter prompt";
        return $"{Needs(estimate)}, more than the daily limit of {Number(dailyLimit)}. {advice}.";
    }

    /// <summary>The prompt must leave room for at least one token per answer.</summary>
    private static bool SmallerLimitHelps(TokenEstimate estimate, CompletionLimits limits, long available) =>
        Saturating.Add(estimate.PromptTokens, limits.Choices) <= available;

    private static string Needs(TokenEstimate estimate) =>
        $"This request needs up to {Number(estimate.Total)} tokens "
        + $"({Number(estimate.PromptTokens)} prompt + {Number(estimate.CompletionTokens)} completion)";

    private static string Number(long tokens) => tokens.ToString("N0", CultureInfo.InvariantCulture);
}
