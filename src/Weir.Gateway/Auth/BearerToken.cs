namespace Weir.Gateway.Auth;

/// <summary>Reads the token of an <c>Authorization: Bearer …</c> header (scheme case-insensitive, token trimmed).</summary>
public static class BearerToken
{
    public static bool TryGet(string header, out string token)
    {
        const string Prefix = "Bearer ";
        if (header.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            token = header[Prefix.Length..].Trim();
            return token.Length > 0;
        }

        token = string.Empty;
        return false;
    }
}
