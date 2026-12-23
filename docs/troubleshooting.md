# Troubleshooting

## Upstream calls hang ~30 s on a cold connect, then 502

**Symptom.** The first request to a provider after startup, or after a few idle minutes, waits the whole attempt
(`Weir:Timeouts:AttemptSeconds`, 30 s) and falls back or ends in 502. The gateway log says `timed out: True, request
sent: False`. Once a request has gone through, later ones are fast for a while.

**Cause found on 2026-12-23: the machine's DNS, not the gateway.** On the Wi-Fi in use (router DNS `192.168.0.1`), the
router drops one of two queries that arrive together from the same socket for a name it hasn't cached. macOS'
resolver (`mDNSResponder`, behind `getaddrinfo`) always asks A and AAAA together, so the lookup waits ~30 s and ends in
"nodename nor servname provided". Sequential queries (`dig`) and cached names answer in milliseconds, which is why the
problem comes back when the records' TTL runs out, and why a probe run right after a working request looks healthy.

`Weir:Timeouts:ConnectSeconds` doesn't cut it: a system DNS lookup that is already running can't be cancelled (seen on
macOS), so only the attempt timeout ends it. Requests that queue behind the same lookup are cut at `ConnectSeconds`.

**Check a machine.**

```sh
dotnet run scripts/dns-check.cs            # random, uncached subdomains of the providers' domains
```

It resolves fresh names the way `SocketsHttpHandler` does and exits 1 if any lookup takes over 1 s. A healthy
resolver answers NXDOMAIN (`HostNotFound`) in well under a second.

**Fix.** Use a resolver that answers parallel queries, for that network only: System Settings → Network → Wi-Fi →
Details → DNS (e.g. `1.1.1.1`, `8.8.8.8`), or another network. Then run the check again.

### Seeing where the time goes (Aspire dashboard)

In Development the gateway also traces .NET's connection setup (`Experimental.System.Net.*` sources,
`ServiceDefaultsExtensions.ConnectionSetupSources`).

1. `dotnet run --project src/Weir.AppHost`, open the dashboard link it prints.
2. **Traces** → resource `gateway` → open a slow `POST /v1/chat/completions`.
3. Under the outgoing `POST` (to the provider's host) look at `HTTP wait_for_connection`: the request waiting for a
   connection. The connection itself is a separate trace, `HTTP connection_setup <host>:443` (search **Traces** for
   `connection_setup`, it isn't a child of the request), with these children:
   - `DNS lookup <host>`: name resolution. Long, or `error.type = host_not_found` → the DNS case above.
   - `socket connect <ip>:443`: TCP. Long → routing, firewall, or an unreachable address family.
   - `TLS client handshake <host>`: TLS. Long → TLS inspection or a slow server.
4. A long `wait_for_connection` with **no** `connection_setup` running at the time means the request is waiting for a
   busy or dead pooled connection instead.

The CLI shows the same data: `aspire otel spans gateway --format Json` (with the `aspire.cli` version from CLAUDE.md).

The gateway logs each provider client's real handler settings once at startup (`ProviderHandlerReport`:
`ConnectTimeout`, pool lifetimes, proxy, factory handler lifetime), so a setting that doesn't reach the handler shows
up there.
