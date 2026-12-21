using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Tollgate.Gateway.Auth;

/// <summary>Tollgate API keys (SPEC §5.2): generation and hashing.</summary>
public static class ApiKeys
{
    public const string Prefix = "tg_";

    /// <summary>Characters kept for display: <c>tg_</c> + 5 random characters.</summary>
    public const int DisplayPrefixLength = 8;

    /// <summary>24 random bytes encode to exactly 32 URL-safe base64 characters, without padding.</summary>
    private const int RandomByteCount = 24;

    public static NewApiKey Generate()
    {
        Span<byte> random = stackalloc byte[RandomByteCount];
        RandomNumberGenerator.Fill(random);
        var key = Prefix + Base64Url.EncodeToString(random);
        return new NewApiKey(key, Hash(key), key[..DisplayPrefixLength]);
    }

    /// <summary>
    /// SHA-256 of the whole key. A fast hash is enough: keys are 192-bit random strings, not passwords.
    /// </summary>
    public static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));
}

/// <summary>
/// A freshly generated key. <see cref="Key"/> is shown to the user once and never stored or logged:
/// <see cref="ToString"/> and JSON serialization leave it out, so the record can't leak it by accident.
/// </summary>
public sealed record NewApiKey([property: JsonIgnore] string Key, byte[] Hash, string DisplayPrefix)
{
    public override string ToString() => $"{nameof(NewApiKey)} {{ {nameof(DisplayPrefix)} = {DisplayPrefix} }}";
}
