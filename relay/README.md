# LinkBridge embedded remote route
The application preserves its LAN and optional mesh routes. It falls back to an
outbound WebSocket rendezvous on TCP 443, with no VPN, device account, inbound
firewall rule, or per-use setup. A room ID is HMAC-SHA256 of the pairing key and
the PC certificate pin, using a dedicated protocol domain. The original key
and pin never leave the endpoints except inside the existing pinned TLS
connection. A room capability is unguessable, but the relay is not a trusted
identity provider: even a malicious relay cannot impersonate the pinned PC or
read the TLS-protected transfer. QR sharing still authorizes access to that PC.

A PC maintains up to three idle, hibernatable outgoing WebSocket connections. A phone
opens a local loopback-only TCP listener for its existing HTTPS client, so the
file and message API and TLS security checks stay unchanged. The relay pairs
a phone socket with an idle PC socket; a new connection replaces the consumed
waiting socket. The PC bridges only to its own loopback LinkBridge TLS port,
never arbitrary hosts. A mobile socket with no PC fails in a bounded period.
No file or message persists in Cloudflare. A 64 KiB limit and per-direction
one-frame credit control limit buffering; the endpoints acknowledge only after
writing data. Closing either socket closes its peer. Do not log room IDs,
pairing links, authorization headers, or payloads. Only WSS in production.
The free relay endpoint is a public, non-secret constant. A self-hosted relay can also be configured independently.
Free-tier quotas are hard limits; do not enable paid services.

Before its first remote session a PC is activated with a private code, never
compiled into public packages. Registry accepts at most three PC room IDs;
unknown rooms are rejected before opening WebSockets. The app keeps only a
local activation marker, not the code. The phone never needs the code.


## Self-hosted relay

The optional Node.js 22+ server in `selfhost/` implements the same room/ACK
protocol with bounded connections and persistent room enrollment. It only
listens on loopback (default 17781). Run `npm ci --omit=dev --ignore-scripts`
then set `LINKBRIDGE_ENROLLMENT` to a locally generated random 64-character
hex code, `LINKBRIDGE_STATE` to a writable private registry path, and
`PORT=17781`; run `node server.mjs` under a dedicated non-root account.
Use a trusted HTTPS reverse proxy; do not expose the loopback service directly.
For an existing nginx HTTPS site:

```nginx
location ^~ /linkbridge/ {
    proxy_pass http://127.0.0.1:17781/;
    proxy_http_version 1.1;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
    proxy_set_header Host $host;
    proxy_read_timeout 100s;
    proxy_send_timeout 100s;
    proxy_buffering off;
    access_log off;
    error_log /var/log/nginx/linkbridge-error.log crit;
}
```

Verify HTTPS against the original certificate and keep a backup of the site
configuration before reloading. Configure the same `wss://your-domain/linkbridge`
on Windows and mobile, activate Windows once with the private generated code;
the phone needs only its existing pairing. Free and self-hosted connections
can run concurrently. Automatic mode tries direct LAN first, then the configured
self-hosted server, then the free relay. Explicit modes do not fall back to
the other remote server. Never publish enrollment codes or room IDs.
