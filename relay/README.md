# LinkBridge embedded remote route
The application preserves its LAN and optional mesh routes. It falls back to an
outbound WebSocket rendezvous on TCP 443, with no VPN, device account, inbound
firewall rule, or per-use setup. A room ID is HMAC-SHA256 of the pairing key and
the PC certificate pin, using a dedicated protocol domain. The original key
and pin never leave the endpoints except inside the existing pinned TLS
connection. A room capability is unguessable, but the relay is not a trusted
identity provider: even a malicious relay cannot impersonate the pinned PC or
read the TLS-protected transfer. QR sharing still authorizes access to that PC.

A PC maintains two idle, hibernatable outgoing WebSocket connections. A phone
opens a local loopback-only TCP listener for its existing HTTPS client, so the
file and message API and TLS security checks stay unchanged. The relay pairs
a phone socket with an idle PC socket; a new connection replaces the consumed
waiting socket. The PC bridges only to its own loopback LinkBridge TLS port,
never arbitrary hosts. A mobile socket with no PC fails in a bounded period.
No file or message persists in Cloudflare. A 64 KiB limit and per-direction
one-frame credit control limit buffering; the endpoints acknowledge only after
writing data. Closing either socket closes its peer. Do not log room IDs,
pairing links, authorization headers, or payloads. Only WSS in production.
The relay endpoint is a public, non-secret constant supplied at build time.
Free-tier quotas are hard limits; do not enable paid services.

Before its first remote session a PC is activated with a private code, never
compiled into public packages. Registry accepts at most three PC room IDs;
unknown rooms are rejected before opening WebSockets. The app keeps only a
local activation marker, not the code. The phone never needs the code.
