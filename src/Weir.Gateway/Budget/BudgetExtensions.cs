using Microsoft.Extensions.Options;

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
        return builder;
    }
}
