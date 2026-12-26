import { DurableObject } from "cloudflare:workers";

const enrollPattern = /^\/v1\/(enroll|revoke)\/([0-9a-f]{64})$/;
const routePattern = /^\/v1\/connect\/([0-9a-f]{64})\/(host|phone)$/;
const maxFrame = 65536;
const maxPerRoom = 12;
const maxWaitingHosts = 3;
const maxWaitingPhones = 3;
const maxBytesPerDirection = 550 * 1024 * 1024;
const open = ws => ws.readyState === 1;
const text = (body, status = 200) => new Response(body, {
  status, headers: {"Cache-Control": "no-store", "Content-Type": "text/plain"}
});
const secureEqual = (a, b) => {
  if (!a || !b || a.length !== b.length) return false;
  let v = 0; for (let i = 0; i < a.length; i++) v |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return v === 0;
};
const close = (ws, code, reason) => {
  try { if (open(ws)) ws.close(code, reason); } catch {}
};

export default {
  async fetch(req, env) {
    const path = new URL(req.url).pathname;
    if (path === "/healthz" && req.method === "GET") return text("LinkBridge relay v1");
    const enroll = enrollPattern.exec(path);
    const registry = env.REGISTRY.get(env.REGISTRY.idFromName("personal-v1"));
    if (path === "/v1/activated" && req.method === "GET") {
      if (!secureEqual(req.headers.get("Authorization"), env.ENROLLMENT ? "Bearer " + env.ENROLLMENT : null))
        return text("Unauthorized", 401);
      return registry.fetch("https://internal/activated");
    }
    if (enroll && req.method === "POST") {
      if (!secureEqual(req.headers.get("Authorization"), env.ENROLLMENT ? "Bearer " + env.ENROLLMENT : null))
        return text("Unauthorized", 401);
      return registry.fetch(new Request("https://internal/" + enroll[1] + "/" + enroll[2], {method:"POST"}));
    }
    const route = routePattern.exec(path);
    if (!route || req.method !== "GET") return text("Not found", 404);
    if (req.headers.get("Upgrade")?.toLowerCase() !== "websocket") return text("WebSocket required", 426);
    const check = await registry.fetch("https://internal/authorized/" + route[1]);
    if (!check.ok) return text("Room not activated", 403);
    return env.ROOMS.get(env.ROOMS.idFromName(route[1])).fetch(req);
  }
};

// A private installation code may activate up to three distinct PC identities.
export class RelayRegistry extends DurableObject {
  async fetch(req) {
    const path = new URL(req.url).pathname;
    if (path === "/activated" && req.method === "GET") {
      const rooms = await this.ctx.storage.list({prefix:"room:",limit:3});
      return Response.json([...rooms.keys()].map(k=>k.slice(5)),{headers:{"Cache-Control":"no-store"}});
    }
    const match = /^\/(enroll|authorized|revoke)\/([0-9a-f]{64})$/.exec(path);
    if (!match) return text("Not found", 404);
    const room = match[2];
    if (match[1] === "authorized" && req.method === "GET") {
      return (await this.ctx.storage.get("room:" + room)) === true ? text("OK") : text("Denied", 403);
    }
    if (match[1] === "revoke" && req.method === "POST") {
      return this.ctx.storage.transaction(async tx => {
        if (await tx.get("room:" + room)) {
          await tx.delete("room:" + room);
          await tx.put("count", Math.max(0, ((await tx.get("count")) || 0) - 1));
        }
        return text("OK");
      });
    }
    if (match[1] !== "enroll" || req.method !== "POST") return text("Not found", 404);
    return this.ctx.storage.transaction(async tx => {
      if (await tx.get("room:" + room)) return text("OK");
      const count = (await tx.get("count")) || 0;
      if (count >= 3) return text("Activation limit", 429);
      await tx.put("room:" + room, true); await tx.put("count", count + 1);
      return text("OK");
    });
  }
}

export class RelayRoom extends DurableObject {
  constructor(ctx, env) {
    super(ctx, env);
    this.ctx = ctx;
    this.ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair("ping", "pong"));
  }
  sockets() { return this.ctx.getWebSockets().filter(open); }
  get(ws) { return ws.deserializeAttachment(); }
  put(ws, data) { ws.serializeAttachment(data); }
  peer(data) { return this.sockets().find(s => this.get(s)?.id === data.peer); }

  async fetch(req) {
    const route = routePattern.exec(new URL(req.url).pathname);
    if (!route || req.headers.get("Upgrade")?.toLowerCase() !== "websocket")
      return text("WebSocket required", 426);
    const role = route[2];
    const all = this.sockets();
    const waiting = all.filter(s => this.get(s)?.role === role && !this.get(s)?.peer);
    if (all.length >= maxPerRoom || waiting.length >= (role === "host" ? maxWaitingHosts : maxWaitingPhones))
      return text("Room busy", 429);
    const pair = new WebSocketPair();
    const client = pair[0], server = pair[1];
    this.ctx.acceptWebSocket(server);
    const data = {id: crypto.randomUUID(), role, peer: null, pending: false, bytes: 0};
    this.put(server, data);
    const opposite = all.find(s => this.get(s)?.role !== role && !this.get(s)?.peer);
    if (opposite) {
      const other = this.get(opposite);
      data.peer = other.id;
      other.peer = data.id;
      this.put(server, data); this.put(opposite, other);
      try { opposite.send("ready"); server.send("ready"); }
      catch { close(opposite, 1011, "Unavailable"); close(server, 1011, "Unavailable"); }
    } else {
      // Waiting phones have a short application-side deadline. The hibernatable
      // PC wait sockets may stay open; no alarms or stored payload are needed.
      server.send("waiting");
    }
    return new Response(null, {status: 101, webSocket: client});
  }
  webSocketMessage(ws, message) {
    const data = this.get(ws);
    const peer = data?.peer ? this.peer(data) : null;
    if (!peer) { close(ws, 1008, "No peer"); return; }
    const other = this.get(peer);
    if (typeof message === "string") {
      if (message !== "ack" || !other.pending) {
        close(ws, 1008, "Invalid acknowledgement"); close(peer, 1008, "Invalid acknowledgement"); return;
      }
      other.pending = false; this.put(peer, other);
    } else {
      if (!(message instanceof ArrayBuffer) || !message.byteLength ||
          message.byteLength > maxFrame || data.pending ||
          data.bytes + message.byteLength > maxBytesPerDirection) {
        close(ws, 1008, "Frame limit"); close(peer, 1008, "Frame limit"); return;
      }
      data.bytes += message.byteLength; data.pending = true; this.put(ws, data);
    }
    try { peer.send(message); }
    catch { close(ws, 1011, "Peer unavailable"); close(peer, 1011, "Peer unavailable"); }
  }
  webSocketClose(ws, code, reason, wasClean) {
    const data = this.get(ws), peer = data?.peer ? this.peer(data) : null;
    if (peer) close(peer, 1000, "Peer closed");
    close(ws, 1000, "Closed");
  }
  webSocketError(ws, error) { this.webSocketClose(ws, 1011, "", false); }
}
