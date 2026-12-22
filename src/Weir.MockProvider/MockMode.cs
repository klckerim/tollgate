using System.Diagnostics.CodeAnalysis;

namespace Weir.MockProvider;

public enum MockMode
{
    Ok,
    RateLimited,
    ServerError,
    Slow,
    Hang,
}

public static class MockModes
{
    private static readonly Dictionary<string, MockMode> ByName = new(StringComparer.Ordinal)
    {
        ["ok"] = MockMode.Ok,
        ["rate_limited"] = MockMode.RateLimited,
        ["server_error"] = MockMode.ServerError,
        ["slow"] = MockMode.Slow,
        ["hang"] = MockMode.Hang,
    };

    public static IEnumerable<string> Names => ByName.Keys;

    public static bool TryParse(string? name, [NotNullWhen(true)] out MockMode? mode)
    {
        if (name is not null && ByName.TryGetValue(name, out var found))
        {
            mode = found;
            return true;
        }

        mode = null;
        return false;
    }

    public static string Name(MockMode mode) => ByName.First(pair => pair.Value == mode).Key;
}

/// <summary>The current mode, shared by every request. Starts in <see cref="MockMode.Ok"/>.</summary>
public sealed class MockState
{
    private int _mode = (int)MockMode.Ok;

    public MockMode Mode
    {
        get => (MockMode)Volatile.Read(ref _mode);
        set => Volatile.Write(ref _mode, (int)value);
    }
}
