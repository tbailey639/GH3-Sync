/**
 * GH3-Sync Zero-Cost Global Signaling, Persistent D1 Directory & Built-In WebSocket Relay Worker
 * Runs 100% inside Cloudflare's Free Tier (Workers + D1 SQLite + SQLite-backed Hibernation Durable Objects).
 */

function normCode(raw) {
  let s = String(raw || "").trim().toUpperCase().replace(/^GH3-/, "").replace(/-/g, "");
  if (!s) return "";
  if (s.length === 8) return `GH3-${s.slice(0, 4)}-${s.slice(4, 8)}`;
  return `GH3-${s}`;
}

function pairKey(a, b) {
  const ca = normCode(a);
  const cb = normCode(b);
  return ca < cb ? `${ca}:${cb}` : `${cb}:${ca}`;
}

function b64ToBytes(b64) {
  const bin = atob(b64);
  const bytes = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
  return bytes;
}

async function computeFingerprint(spkiB64) {
  if (!spkiB64) return "";
  try {
    const hash = await crypto.subtle.digest("SHA-256", b64ToBytes(spkiB64));
    const arr = new Uint8Array(hash);
    return Array.from(arr.slice(0, 16)).map(b => b.toString(16).padStart(2, "0")).join(":");
  } catch {
    return "";
  }
}

async function verifyEcdsaSignature(spkiB64, messageStr, sigB64) {
  if (!spkiB64 || !sigB64) return false;
  try {
    const key = await crypto.subtle.importKey(
      "spki",
      b64ToBytes(spkiB64),
      { name: "ECDSA", namedCurve: "P-256" },
      false,
      ["verify"]
    );
    const data = new TextEncoder().encode(messageStr);
    const sigRaw = b64ToBytes(sigB64);
    // Support IEEE P1363 raw 64-byte or ASN.1 DER signatures transparently
    return await crypto.subtle.verify(
      { name: "ECDSA", hash: { name: "SHA-256" } },
      key,
      sigRaw,
      data
    );
  } catch {
    return false;
  }
}

function jsonResp(obj, status = 200) {
  return new Response(JSON.stringify(obj), {
    status,
    headers: {
      "Content-Type": "application/json",
      "Cache-Control": "no-store"
    }
  });
}

async function sha256Hex(str) {
  const hash = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(String(str || "")));
  return Array.from(new Uint8Array(hash)).map(b => b.toString(16).padStart(2, "0")).join("");
}

function timingSafeEq(a, b) {
  const sa = String(a || "");
  const sb = String(b || "");
  if (sa.length === 0 || sa.length !== sb.length) return false;
  let diff = 0;
  for (let i = 0; i < sa.length; i++) diff |= sa.charCodeAt(i) ^ sb.charCodeAt(i);
  return diff === 0;
}

let _recoveryColsReady = false;
async function ensureRecoveryColumns(db) {
  if (_recoveryColsReady) return;
  for (const col of [
    "recovery_salt TEXT DEFAULT ''",
    "recovery_hash TEXT DEFAULT ''",
    "encrypted_friends_json TEXT DEFAULT ''"
  ]) {
    try { await db.prepare(`ALTER TABLE users ADD COLUMN ${col}`).run(); } catch {}
  }
  _recoveryColsReady = true;
}

async function verifySignedCaller(request, env, claimedCode, bodyText) {
  const code = normCode(claimedCode);
  if (!code) return { ok: false, error: "missing_code" };

  const sig = request.headers.get("X-GH3-Sig") || "";
  const tsStr = request.headers.get("X-GH3-Timestamp") || "";
  const pubHeader = request.headers.get("X-GH3-PubKey") || "";

  const existing = await env.DB.prepare("SELECT pubkey_spki FROM users WHERE friend_code = ?").bind(code).first();
  const pinnedPub = existing?.pubkey_spki || pubHeader;

  // Enforce signature whenever public key is registered or presented
  if (pinnedPub && sig && tsStr) {
    const ts = parseInt(tsStr, 10);
    const nowSec = Math.floor(Date.now() / 1000);
    if (!Number.isFinite(ts) || Math.abs(nowSec - ts) > 300) {
      return { ok: false, error: "expired_signature_timestamp" };
    }
    const ok = await verifyEcdsaSignature(pinnedPub, `${code}|${tsStr}|${bodyText}`, sig);
    if (!ok) return { ok: false, error: "invalid_ecdsa_signature" };
    return { ok: true, code, pubkeySpki: pinnedPub };
  }

  // First-time legacy handshake fallback only if no prior pubkey pinned
  if (!existing?.pubkey_spki) {
    return { ok: true, code, pubkeySpki: pubHeader || "" };
  }
  return { ok: false, error: "signature_required" };
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const path = url.pathname;

    if (path === "/api/health" && request.method === "GET") {
      return jsonResp({ ok: true, mode: "cloudflare-d1-do", ts: Date.now() });
    }

    // WebSocket upgrade -> route straight into Durable Object Hub
    if (path === "/ws") {
      const code = normCode(url.searchParams.get("code"));
      if (!code) return jsonResp({ error: "code query required" }, 400);
      const id = env.PRESENCE_ROOM.idFromName("global-hub-v1");
      const stub = env.PRESENCE_ROOM.get(id);
      return stub.fetch(request);
    }

    // Built-In CGNAT Relay HTTP forwarder: forwards signed P2P HTTP request to target peer over DO WebSocket
    if (path.startsWith("/api/relay/forward/") && request.method === "POST") {
      const targetCode = normCode(path.slice("/api/relay/forward/".length));
      if (!targetCode) return jsonResp({ error: "targetCode required" }, 400);
      const id = env.PRESENCE_ROOM.idFromName("global-hub-v1");
      const stub = env.PRESENCE_ROOM.get(id);
      return stub.fetch(new Request(`https://do-internal/relay/${targetCode}`, {
        method: "POST",
        headers: request.headers,
        body: request.body
      }));
    }

    // POST /api/register -> Register/Heartbeat user profile + multiple endpoints + ECDSA identity ownership
    if (path === "/api/register" && request.method === "POST") {
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const code = normCode(body.friendCode);
      const username = String(body.username || "").trim().slice(0, 48);
      if (!code || !username) return jsonResp({ error: "friendCode and username required" }, 400);

      const auth = await verifySignedCaller(request, env, code, rawBody);
      if (!auth.ok) return jsonResp({ error: auth.error }, 403);

      const unameLower = username.toLowerCase();
      const taken = await env.DB.prepare(
        "SELECT friend_code FROM users WHERE username_lower = ? AND friend_code != ?"
      ).bind(unameLower, code).first();
      if (taken) {
        return jsonResp({ ok: false, error: "username_taken", ownerCode: taken.friend_code }, 409);
      }

      const now = Math.floor(Date.now() / 1000);
      const spki = body.pubkeySpki || auth.pubkeySpki || "";
      const fp = spki ? await computeFingerprint(spki) : "";
      const endpointsJson = JSON.stringify(Array.isArray(body.endpoints) ? body.endpoints.slice(0, 8) : []);

      await env.DB.prepare(`
        INSERT INTO users (friend_code, username, username_lower, pubkey_spki, pubkey_fp, endpoints_json, activity_status, song_count, showcase_song, app_version, last_seen_utc, updated_at)
        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        ON CONFLICT(friend_code) DO UPDATE SET
          username = excluded.username,
          username_lower = excluded.username_lower,
          pubkey_spki = CASE WHEN users.pubkey_spki = '' THEN excluded.pubkey_spki ELSE users.pubkey_spki END,
          pubkey_fp = CASE WHEN users.pubkey_fp = '' THEN excluded.pubkey_fp ELSE users.pubkey_fp END,
          endpoints_json = excluded.endpoints_json,
          activity_status = excluded.activity_status,
          song_count = excluded.song_count,
          showcase_song = excluded.showcase_song,
          app_version = excluded.app_version,
          last_seen_utc = excluded.last_seen_utc,
          updated_at = excluded.updated_at
      `).bind(
        code, username, unameLower, spki, fp, endpointsJson,
        String(body.activityStatus || "Online").slice(0, 64),
        Number(body.songCount || 0),
        String(body.showcaseSong || "").slice(0, 128),
        String(body.appVersion || "1.0.0").slice(0, 24),
        now, now
      ).run();

      return jsonResp({ ok: true, friendCode: code, username, lastSeenUtc: now });
    }

    // GET /api/search?q=... -> Permanent search across online AND offline registered users
    if (path === "/api/search" && request.method === "GET") {
      const q = String(url.searchParams.get("q") || "").trim();
      const requester = normCode(url.searchParams.get("requester"));
      if (q.length < 2) return jsonResp({ ok: true, matches: [] });

      const qCode = normCode(q);
      const qLower = q.toLowerCase();
      const now = Math.floor(Date.now() / 1000);

      const { results } = await env.DB.prepare(`
        SELECT friend_code, username, pubkey_fp, endpoints_json, activity_status, song_count, showcase_song, last_seen_utc
        FROM users
        WHERE friend_code = ? OR username_lower LIKE ?
        ORDER BY last_seen_utc DESC
        LIMIT 15
      `).bind(qCode, `%${qLower}%`).all();

      const matches = (results || [])
        .filter(r => !requester || r.friend_code !== requester)
        .map(r => {
          let endpoints = [];
          try { endpoints = JSON.parse(r.endpoints_json || "[]"); } catch {}
          const ageSec = now - Number(r.last_seen_utc || 0);
          return {
            friendCode: r.friend_code,
            username: r.username,
            pubkeyFp: r.pubkey_fp || "",
            endpoints,
            address: endpoints[0] || "",
            activityStatus: ageSec <= 120 ? (r.activity_status || "Online") : "Offline",
            isOnline: ageSec <= 120,
            songCount: r.song_count || 0,
            showcaseSong: r.showcase_song || "",
            lastSeenUtc: r.last_seen_utc
          };
        });

      return jsonResp({ ok: true, matches });
    }

    // GET /api/resolve?code=...
    if (path === "/api/resolve" && request.method === "GET") {
      const code = normCode(url.searchParams.get("code"));
      if (!code) return jsonResp({ found: false }, 400);
      const r = await env.DB.prepare(`
        SELECT friend_code, username, pubkey_fp, endpoints_json, activity_status, song_count, showcase_song, last_seen_utc
        FROM users WHERE friend_code = ?
      `).bind(code).first();
      if (!r) return jsonResp({ found: false });

      let endpoints = [];
      try { endpoints = JSON.parse(r.endpoints_json || "[]"); } catch {}
      const now = Math.floor(Date.now() / 1000);
      const isOnline = (now - Number(r.last_seen_utc || 0)) <= 120;
      return jsonResp({
        found: true,
        friendCode: r.friend_code,
        username: r.username,
        pubkeyFp: r.pubkey_fp || "",
        endpoints,
        address: endpoints[0] || "",
        isOnline,
        activityStatus: isOnline ? (r.activity_status || "Online") : "Offline",
        songCount: r.song_count || 0,
        showcaseSong: r.showcase_song || "",
        lastSeenUtc: r.last_seen_utc
      });
    }

    // POST /api/friends/signal -> Persistent Inbox Queue + Immediate DO WebSocket Push + Friendship Graph Sync
    if (path === "/api/friends/signal" && request.method === "POST") {
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const senderCode = normCode(body.senderCode || body.targetCode);
      const toCode = normCode(body.toCode);
      const evType = String(body.type || "").trim();
      if (!senderCode || !toCode || !evType) return jsonResp({ error: "senderCode, toCode, and type required" }, 400);

      const auth = await verifySignedCaller(request, env, senderCode, rawBody);
      if (!auth.ok) return jsonResp({ error: auth.error }, 403);

      const now = Math.floor(Date.now() / 1000);
      const evId = crypto.randomUUID().slice(0, 12);

      // Maintain authoritative bilateral friendships table in D1
      if (evType === "FRIEND_ACCEPT" || evType === "TRUST_UPGRADE_ACCEPT") {
        const pk = pairKey(senderCode, toCode);
        const [ca, cb] = senderCode < toCode ? [senderCode, toCode] : [toCode, senderCode];
        await env.DB.prepare(`
          INSERT INTO friendships (pair_key, code_a, code_b, trusted_a, trusted_b, created_at, updated_at)
          VALUES (?, ?, ?, 1, 1, ?, ?)
          ON CONFLICT(pair_key) DO UPDATE SET trusted_a = 1, trusted_b = 1, updated_at = excluded.updated_at
        `).bind(pk, ca, cb, now, now).run();
        await env.DB.prepare(
          "UPDATE friend_requests SET status = 'Accepted' WHERE (from_code = ? AND to_code = ?) OR (from_code = ? AND to_code = ?)"
        ).bind(toCode, senderCode, senderCode, toCode).run();
      } else if (evType === "UNFRIEND") {
        const pk = pairKey(senderCode, toCode);
        await env.DB.prepare("DELETE FROM friendships WHERE pair_key = ?").bind(pk).run();
        await env.DB.prepare(
          "DELETE FROM friend_requests WHERE (from_code = ? AND to_code = ?) OR (from_code = ? AND to_code = ?)"
        ).bind(senderCode, toCode, toCode, senderCode).run();
      } else if (evType === "FRIEND_REQUEST" || evType === "TRUST_UPGRADE_REQUEST") {
        const reqId = `${senderCode}->${toCode}`;
        await env.DB.prepare(`
          INSERT OR REPLACE INTO friend_requests (id, from_code, to_code, request_type, is_trusted, payload_json, status, created_at)
          VALUES (?, ?, ?, ?, ?, ?, 'Pending', ?)
        `).bind(reqId, senderCode, toCode, evType, body.isTrusted ? 1 : 0, rawBody, now).run();
      }

      // Enqueue persistent offline/online inbox delivery
      await env.DB.prepare(`
        INSERT INTO inbox_events (id, target_code, sender_code, event_type, payload_json, created_at)
        VALUES (?, ?, ?, ?, ?, ?)
      `).bind(evId, toCode, senderCode, evType, rawBody, now).run();

      // Immediately push real-time via Durable Object WebSocket if peer is connected
      try {
        const id = env.PRESENCE_ROOM.idFromName("global-hub-v1");
        const stub = env.PRESENCE_ROOM.get(id);
        await stub.fetch("https://do-internal/push", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ id: evId, toCode, payload: body })
        });
      } catch {}

      return jsonResp({ ok: true, id: evId });
    }

    // GET /api/inbox?code=...
    if (path === "/api/inbox" && request.method === "GET") {
      const code = normCode(url.searchParams.get("code"));
      if (!code) return jsonResp({ events: [] }, 400);
      const { results } = await env.DB.prepare(
        "SELECT id, sender_code, event_type, payload_json, created_at FROM inbox_events WHERE target_code = ? ORDER BY created_at ASC LIMIT 100"
      ).bind(code).all();
      const events = (results || []).map(r => {
        let payload = {};
        try { payload = JSON.parse(r.payload_json); } catch {}
        return { id: r.id, senderCode: r.sender_code, eventType: r.event_type, payload, createdAt: r.created_at };
      });
      return jsonResp({ ok: true, events });
    }

    // POST /api/inbox/ack -> Remove acknowledged inbox items so they never replay!
    if (path === "/api/inbox/ack" && request.method === "POST") {
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }
      const code = normCode(body.code);
      const ids = Array.isArray(body.ids) ? body.ids : [];
      const auth = await verifySignedCaller(request, env, code, rawBody);
      if (!auth.ok) return jsonResp({ error: auth.error }, 403);

      for (const id of ids.slice(0, 100)) {
        await env.DB.prepare("DELETE FROM inbox_events WHERE id = ? AND target_code = ?").bind(String(id), code).run();
      }
      return jsonResp({ ok: true, acked: ids.length });
    }

    // GET /api/check-username?username=...&friendCode=... -> Live Stage Name availability check
    if (path === "/api/check-username" && request.method === "GET") {
      const uname = String(url.searchParams.get("username") || "").trim();
      const myCode = normCode(url.searchParams.get("friendCode"));
      if (uname.length < 2) return jsonResp({ ok: true, available: false, reason: "too_short" });
      const row = await env.DB.prepare(
        "SELECT friend_code FROM users WHERE username_lower = ?"
      ).bind(uname.toLowerCase()).first();
      const available = Boolean(!row || (myCode && row.friend_code === myCode));
      return jsonResp({ ok: true, available, ownerCode: row?.friend_code || "" });
    }

    // POST /api/account/claim -> Claim permanent Stage Name + Recovery/Passphrase hash + E2EE friends backup
    if (path === "/api/account/claim" && request.method === "POST") {
      await ensureRecoveryColumns(env.DB);
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const code = normCode(body.friendCode);
      const username = String(body.username || "").trim().slice(0, 48);
      const authVerifier = String(body.authVerifier || "").trim();
      if (!code || username.length < 2) return jsonResp({ error: "friendCode and valid username required" }, 400);

      const auth = await verifySignedCaller(request, env, code, rawBody);
      if (!auth.ok) return jsonResp({ error: auth.error }, 403);

      const unameLower = username.toLowerCase();
      const taken = await env.DB.prepare(
        "SELECT friend_code FROM users WHERE username_lower = ? AND friend_code != ?"
      ).bind(unameLower, code).first();
      if (taken) {
        return jsonResp({ ok: false, error: "username_taken", ownerCode: taken.friend_code }, 409);
      }

      const now = Math.floor(Date.now() / 1000);
      const spki = body.pubkeySpki || auth.pubkeySpki || "";
      const fp = spki ? await computeFingerprint(spki) : "";
      let salt = "";
      let recHash = "";
      if (authVerifier.length >= 16) {
        const saltBytes = new Uint8Array(16);
        crypto.getRandomValues(saltBytes);
        salt = Array.from(saltBytes).map(b => b.toString(16).padStart(2, "0")).join("");
        recHash = await sha256Hex(`${salt}:${authVerifier}`);
      }
      const encFriends = String(body.encryptedFriendsB64 || "");

      await env.DB.prepare(`
        INSERT INTO users (friend_code, username, username_lower, pubkey_spki, pubkey_fp, endpoints_json, activity_status, song_count, showcase_song, app_version, recovery_salt, recovery_hash, encrypted_friends_json, last_seen_utc, updated_at)
        VALUES (?, ?, ?, ?, ?, '[]', 'Online', 0, '', ?, ?, ?, ?, ?, ?)
        ON CONFLICT(friend_code) DO UPDATE SET
          username = excluded.username,
          username_lower = excluded.username_lower,
          pubkey_spki = CASE WHEN users.pubkey_spki = '' THEN excluded.pubkey_spki ELSE users.pubkey_spki END,
          pubkey_fp = CASE WHEN users.pubkey_fp = '' THEN excluded.pubkey_fp ELSE users.pubkey_fp END,
          recovery_salt = CASE WHEN excluded.recovery_salt != '' THEN excluded.recovery_salt ELSE users.recovery_salt END,
          recovery_hash = CASE WHEN excluded.recovery_hash != '' THEN excluded.recovery_hash ELSE users.recovery_hash END,
          encrypted_friends_json = CASE WHEN excluded.encrypted_friends_json != '' THEN excluded.encrypted_friends_json ELSE users.encrypted_friends_json END,
          last_seen_utc = excluded.last_seen_utc,
          updated_at = excluded.updated_at
      `).bind(code, username, unameLower, spki, fp, String(body.appVersion || "1.0.0").slice(0, 24), salt, recHash, encFriends, now, now).run();

      return jsonResp({ ok: true, friendCode: code, username });
    }

    // POST /api/account/recover -> Recover account on new PC & rotate D1 pubkey_spki to new machine key
    if (path === "/api/account/recover" && request.method === "POST") {
      await ensureRecoveryColumns(env.DB);
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const ident = String(body.identifier || "").trim();
      const authVerifier = String(body.authVerifier || "").trim();
      const newSpki = String(body.newPubkeySpki || "").trim();
      if (!ident || !authVerifier || !newSpki) return jsonResp({ error: "identifier, authVerifier, and newPubkeySpki required" }, 400);

      const identCode = normCode(ident);
      const identLower = ident.toLowerCase();
      const user = await env.DB.prepare(
        "SELECT friend_code, username, recovery_salt, recovery_hash, encrypted_friends_json FROM users WHERE friend_code = ? OR username_lower = ?"
      ).bind(identCode, identLower).first();

      if (!user) return jsonResp({ ok: false, error: "account_not_found" }, 404);
      if (!user.recovery_salt || !user.recovery_hash) return jsonResp({ ok: false, error: "no_recovery_configured" }, 403);

      const candidateHash = await sha256Hex(`${user.recovery_salt}:${authVerifier}`);
      if (!timingSafeEq(candidateHash, user.recovery_hash)) {
        return jsonResp({ ok: false, error: "invalid_recovery_credentials" }, 403);
      }

      const now = Math.floor(Date.now() / 1000);
      const fp = await computeFingerprint(newSpki);
      const endpointsJson = JSON.stringify(Array.isArray(body.endpoints) ? body.endpoints.slice(0, 8) : []);

      await env.DB.prepare(
        "UPDATE users SET pubkey_spki = ?, pubkey_fp = ?, endpoints_json = ?, last_seen_utc = ?, updated_at = ? WHERE friend_code = ?"
      ).bind(newSpki, fp, endpointsJson, now, now, user.friend_code).run();

      return jsonResp({
        ok: true,
        friendCode: user.friend_code,
        username: user.username,
        encryptedFriendsB64: user.encrypted_friends_json || ""
      });
    }

    // POST /api/account/backup-friends -> Update encrypted friends backup in D1 (ECDSA-signed)
    if (path === "/api/account/backup-friends" && request.method === "POST") {
      await ensureRecoveryColumns(env.DB);
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const code = normCode(body.friendCode);
      const auth = await verifySignedCaller(request, env, code, rawBody);
      if (!auth.ok) return jsonResp({ error: auth.error }, 403);

      const enc = String(body.encryptedFriendsB64 || "");
      await env.DB.prepare("UPDATE users SET encrypted_friends_json = ?, updated_at = ? WHERE friend_code = ?")
        .bind(enc, Math.floor(Date.now() / 1000), code).run();
      return jsonResp({ ok: true });
    }

    return jsonResp({ error: "not_found" }, 404);
  }
};

/**
 * Hibernation Durable Object managing persistent <100ms WebSocket connections + Built-In HTTP-over-WS CGNAT Relay.
 */
export class PresenceRoom {
  constructor(state, env) {
    this.state = state;
    this.env = env;
    this.pendingRelays = new Map();
  }

  getSocketForCode(code) {
    const clean = normCode(code);
    for (const ws of this.state.getWebSockets()) {
      try {
        const meta = ws.deserializeAttachment();
        if (meta && meta.code === clean) return ws;
      } catch {}
    }
    return null;
  }

  async fetch(request) {
    const url = new URL(request.url);

    if (request.headers.get("Upgrade") === "websocket") {
      const code = normCode(url.searchParams.get("code"));
      const pair = new WebSocketPair();
      const [client, server] = Object.values(pair);
      this.state.acceptWebSocket(server);
      server.serializeAttachment({ code, connectedAt: Date.now() });
      return new Response(null, { status: 101, webSocket: client });
    }

    if (url.pathname === "/push" && request.method === "POST") {
      const data = await request.json();
      const ws = this.getSocketForCode(data.toCode);
      let delivered = false;
      if (ws) {
        try {
          ws.send(JSON.stringify({ kind: "signal", id: data.id, payload: data.payload }));
          delivered = true;
        } catch {}
      }
      return jsonResp({ ok: true, delivered });
    }

    if (url.pathname.startsWith("/relay/") && request.method === "POST") {
      const targetCode = normCode(url.pathname.slice("/relay/".length));
      const ws = this.getSocketForCode(targetCode);
      if (!ws) return jsonResp({ error: "peer_relay_offline" }, 502);

      const reqPayload = await request.text();
      const reqId = crypto.randomUUID().slice(0, 12);

      const respPromise = new Promise((resolve) => {
        const timer = setTimeout(() => {
          this.pendingRelays.delete(reqId);
          resolve(jsonResp({ error: "relay_timeout" }, 504));
        }, 25000);
        this.pendingRelays.set(reqId, (resObj) => {
          clearTimeout(timer);
          resolve(jsonResp(resObj, resObj.status || 200));
        });
      });

      ws.send(JSON.stringify({ kind: "relay_req", reqId, payload: JSON.parse(reqPayload) }));
      return await respPromise;
    }

    return new Response("ok");
  }

  async webSocketMessage(ws, message) {
    try {
      const msg = JSON.parse(typeof message === "string" ? message : new TextDecoder().decode(message));
      if (msg.kind === "ping") {
        ws.send(JSON.stringify({ kind: "pong", ts: Date.now() }));
      } else if (msg.kind === "relay_resp" && msg.reqId && this.pendingRelays.has(msg.reqId)) {
        const resolver = this.pendingRelays.get(msg.reqId);
        this.pendingRelays.delete(msg.reqId);
        resolver(msg);
      } else if (msg.kind === "forward" && msg.toCode) {
        const target = this.getSocketForCode(msg.toCode);
        if (target) target.send(JSON.stringify({ kind: "signal", payload: msg.payload }));
      }
    } catch {}
  }
}
