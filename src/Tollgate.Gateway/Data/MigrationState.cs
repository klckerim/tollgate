namespace Tollgate.Gateway.Data;

/// <summary>Whether startup migrations have been applied; read by the readiness check.</summary>
internal sealed class MigrationState
{
    private volatile bool _complete;

    public bool IsComplete => _complete;

    public void MarkComplete() => _complete = true;
}
