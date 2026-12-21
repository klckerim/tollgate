namespace Tollgate.Tests.Infrastructure;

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
        ["Tollgate:Providers:primary:BaseUrl"] = PrimaryBaseUrl,
        ["Tollgate:Providers:primary:ApiKey"] = "primary-provider-key",
        ["Tollgate:Providers:secondary:BaseUrl"] = SecondaryBaseUrl,
        ["Tollgate:Providers:secondary:ApiKey"] = "secondary-provider-key",
        ["Tollgate:Aliases:fast:0:Provider"] = "primary",
        ["Tollgate:Aliases:fast:0:Model"] = "primary-fast-model",
        ["Tollgate:Aliases:fast:1:Provider"] = "secondary",
        ["Tollgate:Aliases:fast:1:Model"] = "secondary-fast-model",
        ["Tollgate:Aliases:writer:0:Provider"] = "primary",
        ["Tollgate:Aliases:writer:0:Model"] = "primary-writer-model",
        ["Tollgate:Aliases:smart:0:Provider"] = "secondary",
        ["Tollgate:Aliases:smart:0:Model"] = "secondary-smart-model",
    };
}
