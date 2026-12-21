using System.Net;
using System.Net.Sockets;

namespace Weir.Gateway.RateLimiting;

/// <summary>The per-IP limiter's partition key (SPEC §5.3).</summary>
public static class ClientIpPartition
{
    /// <summary>Requests without a remote address (in-process hosting) share one partition.</summary>
    public const string Unknown = "unknown";

    /// <summary>
    /// IPv4 per address (IPv4-mapped IPv6 counts as IPv4); IPv6 per <c>/64</c>, because one client usually controls a
    /// whole <c>/64</c> and could otherwise rotate addresses for free.
    /// </summary>
    public static string KeyFor(IPAddress? address)
    {
        if (address is null)
        {
            return Unknown;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        bytes[8..].Clear();
        return $"{new IPAddress(bytes)}/64";
    }
}
