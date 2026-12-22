namespace Weir.MockProvider;

/// <summary>Configuration under <c>MockProvider</c>. There is no appsettings.json: defaults live here.</summary>
public sealed class MockProviderOptions
{
    public const string SectionName = "MockProvider";

    /// <summary>
    /// Bearer token for <c>/_control</c>. When it is empty the control endpoint is off (404): an unprotected
    /// switch must never be reachable by accident.
    /// </summary>
    public string? ControlToken { get; set; }

    /// <summary>How long <c>slow</c> mode waits before answering.</summary>
    public double SlowSeconds { get; set; } = 5;
}
