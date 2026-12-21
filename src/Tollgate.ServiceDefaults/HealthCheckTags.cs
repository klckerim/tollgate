namespace Tollgate.ServiceDefaults;

public static class HealthCheckTags
{
    /// <summary>Checks that only say the process is up (liveness probe).</summary>
    public const string Live = "live";
}
