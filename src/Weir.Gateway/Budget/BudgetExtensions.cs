using Microsoft.Extensions.Options;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Budget;

public static class BudgetExtensions
{
    public static TBuilder AddBudget<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddOptions<BudgetOptions>()
            .Bind(builder.Configuration.GetSection(BudgetOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<BudgetOptions>, BudgetOptionsValidator>();
        builder.Services.AddScoped<BudgetStore>();
        builder.Services.AddSingleton(services =>
        {
            var gateway = services.GetRequiredService<IOptions<GatewayOptions>>().Value;
            return new TokenEstimator(
                gateway.DefaultCompletionReserve, gateway.EstimatorExactCountMaxChars, gateway.PromptEstimate);
        });
        builder.Services.AddHostedService<TokenizerWarmup>();
        return builder;
    }
}
