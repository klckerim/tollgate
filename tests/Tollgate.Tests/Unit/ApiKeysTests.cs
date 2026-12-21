using System.Text.Json;
using System.Text.RegularExpressions;
using Tollgate.Gateway.Auth;

namespace Tollgate.Tests.Unit;

public sealed partial class ApiKeysTests
{
    [Fact]
    public void Generated_key_is_tg_prefix_and_32_url_safe_base64_characters()
    {
        var key = ApiKeys.Generate().Key;

        Assert.Matches(KeyFormat(), key);
    }

    [Fact]
    public void Generated_keys_are_unique()
    {
        var keys = Enumerable.Range(0, 10_000).Select(_ => ApiKeys.Generate().Key).ToHashSet();

        Assert.Equal(10_000, keys.Count);
    }

    [Fact]
    public void Generated_key_carries_its_hash_and_display_prefix()
    {
        var generated = ApiKeys.Generate();

        Assert.Equal(ApiKeys.Hash(generated.Key), generated.Hash);
        Assert.Equal(generated.Key[..8], generated.DisplayPrefix);
        Assert.StartsWith("tg_", generated.DisplayPrefix, StringComparison.Ordinal);
    }

    [Fact]
    public void Hash_is_sha256_of_the_whole_key()
    {
        // Expected value computed independently: python3 -c "import hashlib; print(hashlib.sha256(b'tg_' + b'A' * 32).hexdigest())"
        var hash = ApiKeys.Hash("tg_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

        Assert.Equal("a62d7340786a898672a0fc62f969a841a09021570af00edaa68d3303bdc32a14", Convert.ToHexStringLower(hash));
    }

    [Fact]
    public void New_key_does_not_print_the_key()
    {
        var generated = ApiKeys.Generate();

        var text = generated.ToString();

        Assert.DoesNotContain(generated.Key, text, StringComparison.Ordinal);
        Assert.Contains(generated.DisplayPrefix, text, StringComparison.Ordinal);
    }

    [Fact]
    public void New_key_does_not_serialize_the_key()
    {
        var generated = ApiKeys.Generate();

        var json = JsonSerializer.Serialize(generated);

        Assert.DoesNotContain(generated.Key, json, StringComparison.Ordinal);
        Assert.Contains(generated.DisplayPrefix, json, StringComparison.Ordinal);
    }

    [Fact]
    public void Generated_keys_have_a_valid_format() =>
        Assert.All(Enumerable.Range(0, 100), _ => Assert.True(ApiKeys.HasValidFormat(ApiKeys.Generate().Key)));

    [Theory]
    [InlineData("")]
    [InlineData("tg_")]
    [InlineData("tg_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("tg_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("xx_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("TG_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("tg_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]
    [InlineData("tg_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("tg_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA ")]
    public void Malformed_keys_are_rejected(string key) => Assert.False(ApiKeys.HasValidFormat(key));

    [GeneratedRegex("^tg_[A-Za-z0-9_-]{32}$")]
    private static partial Regex KeyFormat();
}
