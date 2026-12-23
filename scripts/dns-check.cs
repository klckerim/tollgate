// Checks the machine's system resolver the way the gateway uses it: SocketsHttpHandler resolves through
// Dns.GetHostAddressesAsync (getaddrinfo, A and AAAA together). Each name is a fresh random subdomain, so no cache
// can answer it; a healthy resolver says "not found" (NXDOMAIN) within a few hundred milliseconds.
//
//   dotnet run scripts/dns-check.cs                       # the shipped providers' domains
//   dotnet run scripts/dns-check.cs -- example.com        # any domains
//
// Exit code 0: every lookup answered under the limit. 1: at least one was slow; upstream calls from this machine
// will hang on cold connects (docs/troubleshooting.md).
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

var limit = TimeSpan.FromSeconds(1);
string[] domains = args.Length > 0 ? args : ["groq.com", "googleapis.com"];
var slow = 0;
foreach (var domain in domains)
{
    var name = $"weir-dns-check-{Guid.NewGuid():N}.{domain}";
    var clock = Stopwatch.StartNew();
    string outcome;
    try
    {
        var addresses = await Dns.GetHostAddressesAsync(name, AddressFamily.Unspecified);
        outcome = $"{addresses.Length} address(es)";
    }
    catch (SocketException e)
    {
        outcome = e.SocketErrorCode.ToString();
    }

    var elapsed = clock.Elapsed;
    var ok = elapsed < limit;
    slow += ok ? 0 : 1;
    Console.WriteLine($"{(ok ? "ok  " : "SLOW")} {elapsed.TotalMilliseconds,8:F0} ms  {outcome,-16} {name}");
}

Console.WriteLine(slow == 0
    ? "System resolver answers uncached names promptly."
    : $"System resolver took over {limit.TotalSeconds:F0} s for {slow} uncached name(s): cold connects will hang (docs/troubleshooting.md).");
return slow == 0 ? 0 : 1;
