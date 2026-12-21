using System.Net;
using Weir.Gateway.RateLimiting;

namespace Weir.Tests.Unit;

/// <summary>The per-IP partition key (SPEC §5.3).</summary>
public sealed class ClientIpPartitionTests
{
    [Fact]
    public void Ipv4_addresses_are_partitioned_per_address()
    {
        Assert.Equal("198.51.100.7", ClientIpPartition.KeyFor(IPAddress.Parse("198.51.100.7")));
        Assert.NotEqual(
            ClientIpPartition.KeyFor(IPAddress.Parse("198.51.100.7")),
            ClientIpPartition.KeyFor(IPAddress.Parse("198.51.100.8")));
    }

    [Fact]
    public void Ipv4_mapped_ipv6_addresses_count_as_ipv4()
    {
        Assert.Equal(
            ClientIpPartition.KeyFor(IPAddress.Parse("198.51.100.7")),
            ClientIpPartition.KeyFor(IPAddress.Parse("::ffff:198.51.100.7")));
    }

    [Fact]
    public void Ipv6_addresses_in_one_64_share_a_partition()
    {
        var key = ClientIpPartition.KeyFor(IPAddress.Parse("2001:db8:1:2:aaaa:bbbb:cccc:dddd"));

        Assert.Equal("2001:db8:1:2::/64", key);
        Assert.Equal(key, ClientIpPartition.KeyFor(IPAddress.Parse("2001:db8:1:2::1")));
        Assert.Equal(key, ClientIpPartition.KeyFor(IPAddress.Parse("2001:db8:1:2::1%3")));
    }

    [Fact]
    public void Ipv6_addresses_in_different_64s_get_different_partitions()
    {
        Assert.NotEqual(
            ClientIpPartition.KeyFor(IPAddress.Parse("2001:db8:1:2::1")),
            ClientIpPartition.KeyFor(IPAddress.Parse("2001:db8:1:3::1")));
    }

    [Fact]
    public void Requests_without_a_remote_address_share_one_partition()
    {
        Assert.Equal(ClientIpPartition.Unknown, ClientIpPartition.KeyFor(null));
    }
}
