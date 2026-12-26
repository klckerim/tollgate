using System.Globalization;
using Weir.Gateway.Budget;
using Weir.Gateway.Endpoints;

namespace Weir.Tests.Unit;

public sealed class BudgetMessagesTests
{
    private static readonly TokenEstimate Estimate = new(PromptTokens: 110, CompletionTokens: 4096);
    private static readonly CompletionLimits Limits = new(MaxTokens: 4096, Choices: 1);

    private const string WithoutNumber =
        "This request needs up to 4,206 tokens (110 prompt + 4,096 completion), more than what was left of today's budget. "
        + "Send a smaller max_completion_tokens, or try again after 00:00 UTC.";

    [Fact]
    public void Exceeded_leaves_the_number_out_when_it_could_not_be_read()
    {
        Assert.Equal(WithoutNumber, BudgetMessages.Exceeded(Estimate, Limits, left: null));
    }

    [Theory]
    [InlineData(4_206)]
    [InlineData(50_000)]
    public void Exceeded_leaves_the_number_out_when_enough_was_freed_since(long left)
    {
        // "needs 4,206 and 50,000 are left" would contradict the refusal.
        Assert.Equal(WithoutNumber, BudgetMessages.Exceeded(Estimate, Limits, new BudgetLeft(left, 50_000)));
    }

    [Theory]
    [InlineData(4_205, true)]
    [InlineData(111, true)] // room for one token
    [InlineData(110, false)]
    public void Exceeded_suggests_a_smaller_limit_only_when_it_can_help(long left, bool suggested)
    {
        var message = BudgetMessages.Exceeded(Estimate, Limits, new BudgetLeft(left, 50_000));

        Assert.Equal(suggested, message.Contains("max_completion_tokens", StringComparison.Ordinal));
        Assert.EndsWith("ry again after 00:00 UTC.", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(113, true)] // one token for each of the three answers
    [InlineData(112, false)]
    public void Several_answers_need_at_least_a_token_each(long available, bool suggested)
    {
        var three = new CompletionLimits(MaxTokens: 1_000, Choices: 3);
        var estimate = new TokenEstimate(PromptTokens: 110, CompletionTokens: 3_000);

        Assert.Equal(
            suggested,
            BudgetMessages.Exceeded(estimate, three, new BudgetLeft(available, 50_000)).Contains("Send a smaller", StringComparison.Ordinal));
        Assert.Equal(
            suggested,
            BudgetMessages.OverDailyLimit(estimate, three, available).Contains("Send a smaller", StringComparison.Ordinal));
    }

    [Fact]
    public void Numbers_look_the_same_in_every_culture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR"); // would write 4.206

            Assert.Contains("4,206", BudgetMessages.Exceeded(Estimate, Limits, new BudgetLeft(1_042, 50_000)), StringComparison.Ordinal);
            Assert.Contains("1,500", BudgetMessages.OverDailyLimit(Estimate, Limits, 1_500), StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
