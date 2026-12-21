namespace Weir.Tests.Infrastructure;

public static class TestSettings
{
    public const string PrimaryBaseUrl = "https://primary.test/v1";
    public const string SecondaryBaseUrl = "https://secondary.test/openai/";

    /// <summary>
    /// Two fake providers and three aliases: <c>fast</c> (primary, then secondary), <c>writer</c> (primary) and
    /// <c>smart</c> (secondary). A new dictionary each time, so tests can add overrides.
    /// </summary>
    public static Dictionary<string, string?> Gateway() => new()
    {
        ["Weir:Providers:primary:BaseUrl"] = PrimaryBaseUrl,
        ["Weir:Providers:primary:ApiKey"] = "primary-provider-key",
        ["Weir:Providers:secondary:BaseUrl"] = SecondaryBaseUrl,
        ["Weir:Providers:secondary:ApiKey"] = "secondary-provider-key",
        ["Weir:Aliases:fast:0:Provider"] = "primary",
        ["Weir:Aliases:fast:0:Model"] = "primary-fast-model",
        ["Weir:Aliases:fast:1:Provider"] = "secondary",
        ["Weir:Aliases:fast:1:Model"] = "secondary-fast-model",
        ["Weir:Aliases:writer:0:Provider"] = "primary",
        ["Weir:Aliases:writer:0:Model"] = "primary-writer-model",
        ["Weir:Aliases:smart:0:Provider"] = "secondary",
        ["Weir:Aliases:smart:0:Model"] = "secondary-smart-model",
    };
}
