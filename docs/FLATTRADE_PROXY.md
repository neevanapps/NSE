# FlatTrade static-IP proxy

Settings live in the existing `FlatTrade` section, under `Proxy`, in each service's own `appsettings.Local.json`.
**Host and Dashboard each need them** and each verifies the egress address for itself. Disabled by default.

Examples (merge `Proxy` into the existing `FlatTrade` object; do not replace the object):
[Host](examples/flattrade-proxy.host.appsettings.example.json),
[Dashboard](examples/flattrade-proxy.dashboard.appsettings.example.json). The two `Proxy` blocks must be identical.

The password is read from the `FLATTRADE_PROXY_PASSWORD` environment variable of the **service process** (it wins), or
from `FlatTrade:Proxy:Password`. A variable set in an interactive PowerShell session is not visible to a Windows
service. A machine-level or per-service variable is visible only after the service environment is rebuilt (for a
machine-level variable, normally a reboot).

## When a broker call is made (proxy enabled)

| Condition | New requests / connections | Open WebSocket |
|---|---|---|
| No successful check yet | blocked | none |
| Verified within `MaxVerificationAgeSeconds` | allowed, proxy only | kept |
| IP-check service fails, still within that age | allowed, proxy only | kept |
| Verification older than that age | blocked | kept |
| First wrong address | blocked | kept |
| Second wrong address in a row | blocked | closed |
| Invalid configuration, or `Replay:Enabled=true` | blocked | none |

Only a matching answer ends a mismatch. A failed check is retried after 5, 10, 20, 40 and 60 seconds, then on the
normal interval. There is never a direct fallback. Public scrip-master downloads and the browser login page are not
routed through the proxy.

Validated 28 November 2026 by the owner from the desktop: authenticated TrueIP proxy request to `ifconfig.co`
returned the expected static IPv6. This says nothing about the address Flattrade sees or about Flattrade connectivity.
Desktop provisioning: [NSE_DESKTOP_DEPLOYMENT_20261130.md](NSE_DESKTOP_DEPLOYMENT_20261130.md), section 6.

## Limitations

- With the default `Scheme` of `http` the proxy username and password are not encrypted between this machine and the
  proxy (finding F82). Broker traffic remains TLS end to end. `Scheme: https` makes the runtime open TLS to the proxy
  for both HTTP and WebSocket (tested up to the first handshake byte only), but whether the provider offers such an
  endpoint is unconfirmed: leave it at `http` unless the provider documents one.
- The check proves the address the IP-check service sees, not the address the broker sees.
- Startup: while the failure is transient (including unverified egress) the Host retries instrument resolution with
  backoff and then once a minute until the 15:35 IST close, alerting after the tenth attempt. It still stops on a
  non-transient failure; a clean stop does not trigger Windows service recovery actions.
- The spike tool reads `Proxy` from its own settings file. It verifies once and has no background re-verification, so
  it cannot open a new connection after `MaxVerificationAgeSeconds`.
