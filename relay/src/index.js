// The PDM relay: carries links from a paired phone to PDM on the user's PC.
//
// It cannot read the links. The phone encrypts each one with a key that only the PC and that phone
// have (see website/send/protocol.js and src/PDM.PhoneLinks), so what is stored here is unreadable.
// A link is deleted as soon as the PC has it, or when it expires.
//
// One Durable Object per PC (a "box"). The box id is a hash of the PC's secret token, so only the PC
// can open the receiving side, and nothing has to be registered first.
//
//   GET    /relay/v1/{box}/pc            the PC's live connection (WebSocket, Bearer: PC token)
//   POST   /relay/v1/{box}/pair/{id}     a phone answers the QR code
//   GET    /relay/v1/{box}/pair/{id}     the phone waits for the PC's answer
//   POST   /relay/v1/{box}/links         a phone sends a link (Bearer: phone token)
//   GET    /relay/v1/{box}/links?ids=    a phone asks what happened to its links
//
// Everything outside /relay/ is the static website and never runs this code (wrangler.json).

import { DurableObject } from "cloudflare:workers";

export const LIMITS = {
  pairingMs: 5 * 60_000,
  // What the phone page offers: 1 hour, 24 hours, 3 days, 7 days.
  minTtlSeconds: 1,
  maxTtlSeconds: 7 * 24 * 3600,
  // A 4,000 character link, encrypted and base64 encoded, with room to spare.
  maxBodyBytes: 16 * 1024,
  maxPhones: 20,
  maxOpenPairings: 3,
  maxWaitingLinks: 100,
  linksPerMinute: 30,
  maxStatusIds: 50
};

const BOX = /^[A-Za-z0-9_-]{22}$/;
const ID = /^[A-Za-z0-9_-]{16}$/;
const BASE64URL = /^[A-Za-z0-9_-]+$/;

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const [, root, version, box, ...rest] = url.pathname.split("/");
    if (root !== "relay" || version !== "v1" || !BOX.test(box ?? "")) {
      return problem(404, "not_found");
    }

    // Generous, because a whole mobile network can share one address. It only stops floods.
    const address = request.headers.get("CF-Connecting-IP") ?? "unknown";
    if (env.RELAY_LIMITER && !(await env.RELAY_LIMITER.limit({ key: address })).success) {
      return problem(429, "slow_down");
    }

    return env.BOXES.get(env.BOXES.idFromName(box)).fetch(request);
  }
};

export class Box extends DurableObject {
  constructor(ctx, env) {
    super(ctx, env);
    this.sql = ctx.storage.sql;

    // Answered without waking the object, so an idle PC costs next to nothing.
    ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair("ping", "pong"));
  }

  async fetch(request) {
    const url = new URL(request.url);
    const [, , , box, kind, id] = url.pathname.split("/");
    const route = `${request.method} ${kind}`;

    if (route === "GET pc" && !id) {
      return this.connectPc(request, box);
    }

    // Nothing is stored for a box until its own PC has connected, so guessing ids leaves no trace.
    if (!this.exists()) {
      return problem(404, "unknown_pc");
    }

    if (kind === "pair" && ID.test(id ?? "")) {
      if (request.method === "POST") return this.answerPairing(request, id);
      if (request.method === "GET") return this.pairingState(id);
    }

    if (kind === "links" && !id) {
      const phone = await this.authenticatePhone(request);
      if (!phone) return problem(401, "not_paired");
      if (request.method === "POST") return this.addLink(request, phone);
      if (request.method === "GET") return this.linkStates(url, phone);
    }

    return problem(404, "not_found");
  }

  // ---- The PC's side -------------------------------------------------------------------------

  async connectPc(request, box) {
    if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket") {
      return problem(426, "websocket_required");
    }

    const token = bearer(request);
    if (!token || !sameText((await sha256(token)).slice(0, box.length), box)) {
      return problem(401, "wrong_token");
    }

    // PDM runs once per user, so an older connection is a dead one that has not timed out yet.
    for (const old of this.ctx.getWebSockets()) {
      old.close(4000, "replaced");
    }

    const { 0: client, 1: server } = new WebSocketPair();
    this.ctx.acceptWebSocket(server);
    return new Response(null, { status: 101, webSocket: client });
  }

  async webSocketMessage(socket, raw) {
    if (typeof raw !== "string" || raw.length > 64 * 1024) {
      return socket.close(1009, "too_big");
    }

    let message;
    try {
      message = JSON.parse(raw);
    } catch {
      return socket.close(1007, "bad_message");
    }

    switch (message?.type) {
      case "phones":
        return this.syncPhones(socket, message.phones);
      case "pair-open":
        return this.openPairing(message.id);
      case "pair-close":
        return this.closePairing(message.id);
      case "pair-done":
        return this.finishPairing(message);
      case "ack":
        return this.markDelivered(message.ids);
    }
  }

  webSocketClose(socket, code) {
    // 1005 and 1006 mean "no code" and "dropped"; they cannot be sent back.
    socket.close(code >= 1000 && code < 5000 && code !== 1005 && code !== 1006 ? code : 1000);
  }

  /**
   * The PC's list of phones is the truth. It arrives on every connect and after every change, so a
   * phone removed while the PC was offline is locked out here the moment the PC is back.
   */
  async syncPhones(socket, phones) {
    if (!Array.isArray(phones) || phones.length > LIMITS.maxPhones) return;
    const valid = phones.filter(p => ID.test(p?.id ?? "") && BASE64URL.test(p?.tokenHash ?? ""));

    this.create();
    this.sql.exec("DELETE FROM phones");
    for (const phone of valid) {
      this.sql.exec("INSERT OR REPLACE INTO phones (id, token_hash) VALUES (?, ?)", phone.id, phone.tokenHash);
    }
    this.sql.exec("DELETE FROM links WHERE phone NOT IN (SELECT id FROM phones)");

    const waiting = this.sql
      .exec("SELECT id, phone, data FROM links WHERE data IS NOT NULL AND expires > ? ORDER BY sent", Date.now())
      .toArray();
    socket.send(JSON.stringify({ type: "links", waited: true, links: waiting }));
    await this.tidy();
  }

  async openPairing(id) {
    if (!ID.test(id ?? "")) return;
    this.create();
    const open = this.sql.exec("SELECT COUNT(*) AS n FROM pairings").one().n;
    if (open >= LIMITS.maxOpenPairings) {
      this.sql.exec("DELETE FROM pairings WHERE id IN (SELECT id FROM pairings ORDER BY expires LIMIT 1)");
    }
    this.sql.exec("INSERT OR IGNORE INTO pairings (id, state, expires) VALUES (?, 'open', ?)",
      id, Date.now() + LIMITS.pairingMs);
    await this.tidy();
  }

  closePairing(id) {
    if (this.exists()) this.sql.exec("DELETE FROM pairings WHERE id = ? AND state <> 'done'", String(id));
  }

  finishPairing({ id, tokenHash, reply }) {
    if (!this.exists() || !ID.test(id ?? "") || !BASE64URL.test(tokenHash ?? "") || !isData(reply)) return;
    const changed = this.sql
      .exec("UPDATE pairings SET state = 'done', reply = ? WHERE id = ? AND state = 'answered' RETURNING id", reply, id)
      .toArray();
    if (changed.length > 0) {
      this.sql.exec("INSERT OR REPLACE INTO phones (id, token_hash) VALUES (?, ?)", id, tokenHash);
    }
  }

  markDelivered(ids) {
    if (!this.exists() || !Array.isArray(ids)) return;
    for (const id of ids.slice(0, LIMITS.maxWaitingLinks)) {
      // The row stays, without its content, so the phone can still show "Delivered".
      this.sql.exec("UPDATE links SET data = NULL WHERE id = ?", String(id));
    }
  }

  // ---- The phone's side ----------------------------------------------------------------------

  async answerPairing(request, id) {
    const body = await readJson(request);
    if (!body || !isData(body.key) || !isData(body.data)) return problem(400, "bad_request");

    const pc = this.pcSocket();
    if (!pc) return problem(503, "pc_offline");

    // One answer per QR code: the state changes in the same step that checks it.
    const claimed = this.sql
      .exec("UPDATE pairings SET state = 'answered' WHERE id = ? AND state = 'open' AND expires > ? RETURNING id",
        id, Date.now())
      .toArray();
    if (claimed.length === 0) return problem(410, "code_expired");

    pc.send(JSON.stringify({ type: "pair", id, key: body.key, data: body.data }));
    return json(202, { state: "answered" });
  }

  pairingState(id) {
    const row = this.sql.exec("SELECT state, reply FROM pairings WHERE id = ? AND expires > ?", id, Date.now()).toArray()[0];
    return row ? json(200, { state: row.state, reply: row.reply ?? undefined }) : problem(410, "code_expired");
  }

  async authenticatePhone(request) {
    const id = request.headers.get("X-PDM-Phone") ?? "";
    const token = bearer(request);
    if (!token || !ID.test(id)) return null;
    const row = this.sql.exec("SELECT token_hash FROM phones WHERE id = ?", id).toArray()[0];
    return row && sameText(await sha256(token), row.token_hash) ? id : null;
  }

  async addLink(request, phone) {
    const body = await readJson(request);
    if (!body || !ID.test(body.id ?? "") || !isData(body.data) || !Number.isInteger(body.ttl) ||
        body.ttl < LIMITS.minTtlSeconds || body.ttl > LIMITS.maxTtlSeconds) {
      return problem(400, "bad_request");
    }

    const now = Date.now();
    const known = this.sql.exec("SELECT data IS NULL AS delivered, expires FROM links WHERE id = ? AND phone = ?", body.id, phone)
      .toArray()[0];
    if (known) {
      // The phone retries when it did not hear back; the link is already here.
      return json(200, { state: known.delivered ? "delivered" : "waiting", expires: known.expires });
    }

    const recent = this.sql.exec("SELECT COUNT(*) AS n FROM links WHERE phone = ? AND sent > ?", phone, now - 60_000).one().n;
    if (recent >= LIMITS.linksPerMinute) return problem(429, "slow_down");
    const waiting = this.sql.exec("SELECT COUNT(*) AS n FROM links WHERE data IS NOT NULL").one().n;
    if (waiting >= LIMITS.maxWaitingLinks) return problem(429, "too_many_waiting");

    const expires = now + body.ttl * 1000;
    this.sql.exec("INSERT OR IGNORE INTO links (id, phone, sent, expires, data) VALUES (?, ?, ?, ?, ?)",
      body.id, phone, now, expires, body.data);
    await this.tidy();

    this.pcSocket()?.send(JSON.stringify({ type: "links", links: [{ id: body.id, phone, data: body.data }] }));
    return json(201, { state: "waiting", expires });
  }

  linkStates(url, phone) {
    const states = {};
    for (const id of (url.searchParams.get("ids") ?? "").split(",").slice(0, LIMITS.maxStatusIds)) {
      if (!ID.test(id)) continue;
      const row = this.sql.exec("SELECT data IS NULL AS delivered FROM links WHERE id = ? AND phone = ? AND expires > ?",
        id, phone, Date.now()).toArray()[0];
      states[id] = row ? (row.delivered ? "delivered" : "waiting") : "gone";
    }
    return json(200, { states });
  }

  // ---- Storage -------------------------------------------------------------------------------

  exists() {
    return this.sql.exec("SELECT name FROM sqlite_master WHERE type = 'table' AND name = 'links'").toArray().length > 0;
  }

  create() {
    this.sql.exec(`
      CREATE TABLE IF NOT EXISTS phones (id TEXT PRIMARY KEY, token_hash TEXT NOT NULL);
      CREATE TABLE IF NOT EXISTS pairings (id TEXT PRIMARY KEY, state TEXT NOT NULL, expires INTEGER NOT NULL, reply TEXT);
      CREATE TABLE IF NOT EXISTS links (id TEXT PRIMARY KEY, phone TEXT NOT NULL, sent INTEGER NOT NULL,
                                        expires INTEGER NOT NULL, data TEXT);
    `);
  }

  /**
   * Deletes what has expired and wakes the object again when the next link or pairing does, so an
   * expired link is really gone. When the PC has no phones left, nothing about it is kept at all.
   */
  async tidy() {
    const now = Date.now();
    this.sql.exec("DELETE FROM links WHERE expires <= ?", now);
    this.sql.exec("DELETE FROM pairings WHERE expires <= ?", now);

    const { next, phones } = this.sql.exec(`
      SELECT (SELECT COUNT(*) FROM phones) AS phones,
             (SELECT MIN(expires) FROM (SELECT expires FROM links UNION ALL SELECT expires FROM pairings)) AS next`).one();
    if (next !== null) {
      await this.ctx.storage.setAlarm(next);
    } else if (phones === 0) {
      await this.ctx.storage.deleteAlarm();
      await this.ctx.storage.deleteAll();
    }
  }

  async alarm() {
    if (this.exists()) await this.tidy();
  }

  pcSocket() {
    return this.ctx.getWebSockets().find(s => s.readyState === WebSocket.OPEN);
  }
}

// ---- Helpers -----------------------------------------------------------------------------------

function bearer(request) {
  const match = /^Bearer ([A-Za-z0-9_-]{20,100})$/.exec(request.headers.get("Authorization") ?? "");
  return match?.[1] ?? null;
}

function isData(value) {
  return typeof value === "string" && value.length > 0 && value.length <= LIMITS.maxBodyBytes && BASE64URL.test(value);
}

async function readJson(request) {
  if (Number(request.headers.get("Content-Length") ?? 0) > LIMITS.maxBodyBytes) return null;
  try {
    const text = await request.text();
    return text.length <= LIMITS.maxBodyBytes ? JSON.parse(text) : null;
  } catch {
    return null;
  }
}

async function sha256(text) {
  const hash = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text));
  return btoa(String.fromCharCode(...new Uint8Array(hash))).replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
}

/** Compares without stopping at the first difference, so timing says nothing about a token. */
function sameText(a, b) {
  if (a.length !== b.length) return false;
  let difference = 0;
  for (let i = 0; i < a.length; i++) difference |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return difference === 0;
}

function json(status, body) {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "Content-Type": "application/json", "Cache-Control": "no-store", "X-Content-Type-Options": "nosniff" }
  });
}

function problem(status, error) {
  return json(status, { error });
}
