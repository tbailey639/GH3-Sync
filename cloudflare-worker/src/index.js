/**
 * GH3-Sync Zero-Cost Global Signaling, Account Recovery, Persistent D1 Directory & Built-In WebSocket Relay Worker
 * Runs 100% inside Cloudflare's Free Tier (Workers + D1 SQLite + Hibernation Durable Objects).
 * Live online status runs primarily in Durable Object memory to minimize D1 writes (~800-1,000+ DAU capacity).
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

function randomHexSalt(byteLen = 16) {
  const saltBytes = new Uint8Array(byteLen);
  crypto.getRandomValues(saltBytes);
  return Array.from(saltBytes).map(b => b.toString(16).padStart(2, "0")).join("");
}

function timingSafeEq(a, b) {
  const sa = String(a || "");
  const sb = String(b || "");
  if (sa.length === 0 || sa.length !== sb.length) return false;
  let diff = 0;
  for (let i = 0; i < sa.length; i++) diff |= sa.charCodeAt(i) ^ sb.charCodeAt(i);
  return diff === 0;
}

function parseJsonArraySafe(raw) {
  try {
    const arr = JSON.parse(raw || "[]");
    return Array.isArray(arr) ? arr : [];
  } catch {
    return [];
  }
}

function parseBackupHashes(raw) {
  if (!raw) return [];
  const trimmed = String(raw).trim();
  if (!trimmed) return [];
  if (trimmed.startsWith("[")) return parseJsonArraySafe(trimmed).filter(x => typeof x === "string" && x.length > 0);
  return [trimmed];
}

let _schemaColsReady = false;
async function ensureSchemaColumns(db) {
  if (_schemaColsReady) return;
  for (const col of [
    "recovery_salt TEXT DEFAULT ''",
    "recovery_hash TEXT DEFAULT ''",
    "backup_code_hash TEXT DEFAULT '[]'",
    "sec_q1 TEXT DEFAULT ''",
    "sec_a1_hash TEXT DEFAULT ''",
    "sec_q2 TEXT DEFAULT ''",
    "sec_a2_hash TEXT DEFAULT ''",
    "avatar_b64 TEXT DEFAULT ''",
    "catalog_json TEXT DEFAULT '[]'",
    "reset_code_hash TEXT DEFAULT ''",
    "reset_expires_at INTEGER DEFAULT 0",
    "encrypted_friends_json TEXT DEFAULT ''",
    "email TEXT DEFAULT ''",
    "usage_json TEXT DEFAULT '{}'"
  ]) {
    try { await db.prepare(`ALTER TABLE users ADD COLUMN ${col}`).run(); } catch {}
  }
  for (const ddl of [
    `CREATE TABLE IF NOT EXISTS support_tickets (id TEXT PRIMARY KEY, ticket_token_hash TEXT NOT NULL, friend_code TEXT DEFAULT '', claimed_username TEXT DEFAULT '', email TEXT DEFAULT '', category TEXT DEFAULT 'Support', page TEXT DEFAULT 'General', subject TEXT DEFAULT '', status TEXT DEFAULT 'Open', self_recovered_via TEXT DEFAULT '', app_version TEXT DEFAULT '1.0.0', is_better_gh3 INTEGER DEFAULT 1, created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL)`,
    `CREATE TABLE IF NOT EXISTS support_messages (id TEXT PRIMARY KEY, ticket_id TEXT NOT NULL, sender_role TEXT NOT NULL, sender_name TEXT NOT NULL, message TEXT NOT NULL, rst_code TEXT DEFAULT '', created_at INTEGER NOT NULL)`,
    `CREATE TABLE IF NOT EXISTS reset_requests (id TEXT PRIMARY KEY, friend_code TEXT NOT NULL, username TEXT NOT NULL, email TEXT NOT NULL, status TEXT NOT NULL, delivery_method TEXT DEFAULT '', last_error TEXT DEFAULT '', self_recovered_via TEXT DEFAULT '', created_at INTEGER NOT NULL, sent_at INTEGER DEFAULT 0, expires_at INTEGER DEFAULT 0, updated_at INTEGER NOT NULL)`,
    `CREATE TABLE IF NOT EXISTS admin_state (key TEXT PRIMARY KEY, value TEXT DEFAULT '', updated_at INTEGER NOT NULL)`
  ]) {
    try { await db.prepare(ddl).run(); } catch {}
  }
  _schemaColsReady = true;
}

function verifyAdminSecret(request, env) {
  const secret = String(env.ADMIN_SECRET || "").trim();
  if (!secret) return { ok: false, status: 503, error: "admin_secret_not_configured" };
  const authHdr = request.headers.get("Authorization") || "";
  const presented = authHdr.startsWith("Bearer ") ? authHdr.slice(7).trim() : "";
  if (!timingSafeEq(presented, secret)) return { ok: false, status: 403, error: "forbidden" };
  return { ok: true };
}

async function notifyAdminWs(env, payload) {
  try {
    const id = env.PRESENCE_ROOM.idFromName("global-hub-v1");
    const stub = env.PRESENCE_ROOM.get(id);
    await stub.fetch("https://do-internal/broadcast", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ targetCodes: ["__ADMIN__"], payload })
    });
  } catch {}
}

async function broadcastToAllWs(env, payload) {
  try {
    const id = env.PRESENCE_ROOM.idFromName("global-hub-v1");
    const stub = env.PRESENCE_ROOM.get(id);
    await stub.fetch("https://do-internal/broadcast-all", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ payload })
    });
  } catch {}
}

async function issueOneTimeResetForUser(env, user) {
  const alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
  const rnd = new Uint8Array(8);
  crypto.getRandomValues(rnd);
  let raw = "";
  for (let i = 0; i < 8; i++) raw += alphabet[rnd[i] % alphabet.length];
  const resetCode = `RST-${raw.slice(0, 4)}-${raw.slice(4, 8)}`;
  const verifier = await sha256Hex(`gh3sync-auth-v1:${resetCode}`);
  const resetHash = await sha256Hex(`${user.friend_code}:${verifier}`);
  const now = Math.floor(Date.now() / 1000);
  const expiresAt = now + 900;
  await env.DB.prepare(
    "UPDATE users SET reset_code_hash = ?, reset_expires_at = ?, updated_at = ? WHERE friend_code = ?"
  ).bind(resetHash, expiresAt, now, user.friend_code).run();
  return { resetCode, expiresAt };
}

async function verifySignedCaller(request, env, claimedCode, bodyText) {
  const code = normCode(claimedCode);
  if (!code) return { ok: false, error: "missing_code" };

  const sig = request.headers.get("X-GH3-Sig") || "";
  const tsStr = request.headers.get("X-GH3-Timestamp") || "";
  const pubHeader = request.headers.get("X-GH3-PubKey") || "";

  const existing = await env.DB.prepare("SELECT pubkey_spki FROM users WHERE friend_code = ?").bind(code).first();
  const pinnedPub = existing?.pubkey_spki || pubHeader;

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

  if (!existing?.pubkey_spki) {
    return { ok: true, code, pubkeySpki: pubHeader || "" };
  }
  return { ok: false, error: "signature_required" };
}

async function getLivePresenceMap(env) {
  try {
    const id = env.PRESENCE_ROOM.idFromName("global-hub-v1");
    const stub = env.PRESENCE_ROOM.get(id);
    const resp = await stub.fetch("https://do-internal/online-map");
    if (resp.ok) {
      const data = await resp.json();
      return data?.online || {};
    }
  } catch {}
  return {};
}

async function pushPresenceToDo(env, code, activityStatus, showcaseSong) {
  try {
    const id = env.PRESENCE_ROOM.idFromName("global-hub-v1");
    const stub = env.PRESENCE_ROOM.get(id);
    await stub.fetch("https://do-internal/presence", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ code, activityStatus, showcaseSong })
    });
  } catch {}
}

async function broadcastToTargets(env, targetCodes, payload) {
  if (!Array.isArray(targetCodes) || targetCodes.length === 0) return;
  try {
    const id = env.PRESENCE_ROOM.idFromName("global-hub-v1");
    const stub = env.PRESENCE_ROOM.get(id);
    await stub.fetch("https://do-internal/broadcast", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ targetCodes: targetCodes.slice(0, 100), payload })
    });
  } catch {}
}

function sanitizeAvatarB64(raw) {
  const s = String(raw || "").trim();
  if (!s) return "";
  if (s.length > 60000) return ""; // ~45 KB binary cap
  return s;
}

function sanitizeCatalogJson(raw) {
  try {
    const arr = Array.isArray(raw) ? raw : JSON.parse(String(raw || "[]"));
    if (!Array.isArray(arr)) return "[]";
    const slim = arr.slice(0, 400).map(item => ({
      id: String(item.id || item.songId || "").slice(0, 64),
      t: String(item.t || item.title || "").slice(0, 96),
      a: String(item.a || item.artist || "").slice(0, 64),
      b: Number(item.b || item.bpm || 0)
    })).filter(x => x.id || x.t);
    const json = JSON.stringify(slim);
    return json.length <= 65000 ? json : "[]";
  } catch {
    return "[]";
  }
}

function peerSnapshot(r, onlineMap) {
  const endpoints = parseJsonArraySafe(r.endpoints_json);
  const now = Math.floor(Date.now() / 1000);
  const live = onlineMap[r.friend_code];
  const isOnline = Boolean(live) || (now - Number(r.last_seen_utc || 0)) <= 360;
  return {
    found: true,
    friendCode: r.friend_code,
    username: r.username,
    pubkeyFp: r.pubkey_fp || "",
    endpoints,
    address: endpoints[0] || "",
    isOnline,
    activityStatus: live?.activityStatus || (isOnline ? (r.activity_status || "Online") : "Offline"),
    songCount: r.song_count || 0,
    showcaseSong: live?.showcaseSong || r.showcase_song || "",
    avatarB64: r.avatar_b64 || "",
    lastSeenUtc: live?.lastSeen ? Math.floor(live.lastSeen / 1000) : r.last_seen_utc
  };
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const path = url.pathname;

    if (path === "/api/health" && request.method === "GET") {
      await ensureSchemaColumns(env.DB);
      const annRow = await env.DB.prepare("SELECT value, updated_at FROM admin_state WHERE key = 'global_broadcast'").first().catch(() => null);
      return jsonResp({
        ok: true,
        mode: "cloudflare-d1-do",
        ts: Date.now(),
        announcement: annRow?.value || "",
        announcementUpdatedAt: annRow?.updated_at || 0
      });
    }

    if (path === "/api/announcement" && request.method === "GET") {
      await ensureSchemaColumns(env.DB);
      const annRow = await env.DB.prepare("SELECT value, updated_at FROM admin_state WHERE key = 'global_broadcast'").first().catch(() => null);
      return jsonResp({ ok: true, announcement: annRow?.value || "", updatedAt: annRow?.updated_at || 0 });
    }

    // WebSocket upgrade -> route straight into Durable Object Hub
    if (path === "/ws") {
      const rawCode = String(url.searchParams.get("code") || "").trim();
      if (rawCode.toUpperCase() === "__ADMIN__") {
        const secret = String(env.ADMIN_SECRET || "").trim();
        const presented = String(url.searchParams.get("secret") || "").trim();
        if (!secret || !timingSafeEq(presented, secret)) {
          return jsonResp({ error: "forbidden" }, 403);
        }
      } else if (!normCode(rawCode)) {
        return jsonResp({ error: "code query required" }, 400);
      }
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

    // POST /api/register -> D1-coalesced directory registration + live DO WebSocket presence
    if (path === "/api/register" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const code = normCode(body.friendCode);
      const username = String(body.username || "").trim().slice(0, 48);
      if (!code || !username) return jsonResp({ error: "friendCode and username required" }, 400);
      if (/^(guest_\d+|player_\d+|player)$/i.test(username)) {
        return jsonResp({ ok: false, error: "signup_required" }, 403);
      }

      const auth = await verifySignedCaller(request, env, code, rawBody);
      if (!auth.ok) return jsonResp({ error: auth.error }, 403);

      const activity = String(body.activityStatus || "Online").slice(0, 64);
      const showcase = String(body.showcaseSong || "").slice(0, 128);
      const now = Math.floor(Date.now() / 1000);
      const forceWrite = Boolean(body.forceWrite);

      // Always refresh live presence in Durable Object memory (zero D1 write cost!)
      await pushPresenceToDo(env, code, activity, showcase);

      const unameLower = username.toLowerCase();
      const taken = await env.DB.prepare(
        "SELECT friend_code FROM users WHERE username_lower = ? AND friend_code != ?"
      ).bind(unameLower, code).first();
      if (taken) {
        return jsonResp({ ok: false, error: "username_taken", ownerCode: taken.friend_code }, 409);
      }

      const existingRow = await env.DB.prepare(
        "SELECT username_lower, song_count, showcase_song, endpoints_json, avatar_b64, catalog_json, last_seen_utc FROM users WHERE friend_code = ?"
      ).bind(code).first();

      const endpointsJson = JSON.stringify(Array.isArray(body.endpoints) ? body.endpoints.slice(0, 8) : []);
      const songCount = Number(body.songCount || 0);
      const avatarProvided = body.avatarB64 !== undefined;
      const catalogProvided = body.catalog !== undefined || body.catalogJson !== undefined;

      // Coalesce D1 writes: only write to D1 if new user, changed profile/endpoints/avatar/catalog, forceWrite, or >300s (5m) since last D1 write
      const ageSinceD1 = existingRow ? (now - Number(existingRow.last_seen_utc || 0)) : 999999;
      const profileChanged = !existingRow
        || existingRow.username_lower !== unameLower
        || Number(existingRow.song_count || 0) !== songCount
        || String(existingRow.showcase_song || "") !== showcase
        || String(existingRow.endpoints_json || "[]") !== endpointsJson
        || avatarProvided
        || catalogProvided
        || forceWrite;

      if (!profileChanged && ageSinceD1 < 300) {
        return jsonResp({ ok: true, coalesced: true, friendCode: code, username, lastSeenUtc: now });
      }

      const spki = body.pubkeySpki || auth.pubkeySpki || "";
      const fp = spki ? await computeFingerprint(spki) : "";
      const avatarVal = avatarProvided ? sanitizeAvatarB64(body.avatarB64) : (existingRow?.avatar_b64 || "");
      const catalogVal = catalogProvided ? sanitizeCatalogJson(body.catalog ?? body.catalogJson) : (existingRow?.catalog_json || "[]");
      const usageProvided = body.usage !== undefined;
      const usageJson = usageProvided ? JSON.stringify(body.usage).slice(0, 2000) : null;

      await env.DB.prepare(`
        INSERT INTO users (friend_code, username, username_lower, pubkey_spki, pubkey_fp, endpoints_json, activity_status, song_count, showcase_song, app_version, avatar_b64, catalog_json, usage_json, last_seen_utc, updated_at)
        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, COALESCE(?, '{}'), ?, ?)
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
          avatar_b64 = excluded.avatar_b64,
          catalog_json = excluded.catalog_json,
          usage_json = CASE WHEN excluded.usage_json != '{}' THEN excluded.usage_json ELSE users.usage_json END,
          last_seen_utc = excluded.last_seen_utc,
          updated_at = excluded.updated_at
      `).bind(
        code, username, unameLower, spki, fp, endpointsJson,
        activity, songCount, showcase,
        String(body.appVersion || "1.0.0").slice(0, 24),
        avatarVal, catalogVal, usageJson || "{}", now, now
      ).run();

      return jsonResp({ ok: true, friendCode: code, username, lastSeenUtc: now });
    }

    // GET /api/search?q=... -> Indexed live + offline search with avatars & live DO presence
    if (path === "/api/search" && request.method === "GET") {
      await ensureSchemaColumns(env.DB);
      const q = String(url.searchParams.get("q") || "").trim();
      const requester = normCode(url.searchParams.get("requester"));
      if (q.length < 2) return jsonResp({ ok: true, matches: [] });

      const qCode = normCode(q);
      const qLower = q.toLowerCase();
      const now = Math.floor(Date.now() / 1000);

      const [{ results }, onlineMap] = await Promise.all([
        env.DB.prepare(`
          SELECT friend_code, username, pubkey_fp, endpoints_json, activity_status, song_count, showcase_song, avatar_b64, last_seen_utc
          FROM users
          WHERE COALESCE(recovery_hash, '') != ''
            AND username_lower NOT LIKE 'guest\\_%' ESCAPE '\\'
            AND (friend_code = ? OR username_lower LIKE ?)
          ORDER BY last_seen_utc DESC
          LIMIT 15
        `).bind(qCode, `%${qLower}%`).all(),
        getLivePresenceMap(env)
      ]);

      const matches = (results || [])
        .filter(r => !requester || r.friend_code !== requester)
        .map(r => {
          const endpoints = parseJsonArraySafe(r.endpoints_json);
          const live = onlineMap[r.friend_code];
          const ageSec = now - Number(r.last_seen_utc || 0);
          const isOnline = Boolean(live) || ageSec <= 360;
          const act = live?.activityStatus || (isOnline ? (r.activity_status || "Online") : "Offline");
          const showcase = live?.showcaseSong || r.showcase_song || "";
          return {
            friendCode: r.friend_code,
            username: r.username,
            pubkeyFp: r.pubkey_fp || "",
            endpoints,
            address: endpoints[0] || "",
            activityStatus: act,
            isOnline,
            songCount: r.song_count || 0,
            showcaseSong: showcase,
            avatarB64: r.avatar_b64 || "",
            lastSeenUtc: live?.lastSeen ? Math.floor(live.lastSeen / 1000) : r.last_seen_utc
          };
        });

      return jsonResp({ ok: true, matches });
    }

    // Same public presence fields as /api/resolve, with a bounded list of directory keys.
    if (path === "/api/presence" && request.method === "POST") {
      const body = await request.json().catch(() => null);
      if (!Array.isArray(body?.codes) || !body.codes.length || body.codes.length > 24 ||
          body.codes.some(c => typeof c !== "string" || c.length > 32 || !normCode(c)))
        return jsonResp({ error: "invalid_codes" }, 400);
      const codes = [...new Set(body.codes.map(normCode))];
      const [rows, online] = await Promise.all([
        env.DB.prepare(`
          SELECT friend_code, username, endpoints_json, activity_status, song_count, showcase_song, last_seen_utc
          FROM users WHERE friend_code IN (${codes.map(() => "?").join(",")})
        `).bind(...codes).all(),
        getLivePresenceMap(env)
      ]);
      return jsonResp({ friends: rows.results.map(row => peerSnapshot(row, online)) });
    }

    // GET /api/resolve?code=...
    if (path === "/api/resolve" && request.method === "GET") {
      await ensureSchemaColumns(env.DB);
      const code = normCode(url.searchParams.get("code"));
      if (!code) return jsonResp({ found: false }, 400);
      const [r, onlineMap] = await Promise.all([
        env.DB.prepare(`
          SELECT friend_code, username, pubkey_fp, endpoints_json, activity_status, song_count, showcase_song, avatar_b64, last_seen_utc
          FROM users WHERE friend_code = ?
        `).bind(code).first(),
        getLivePresenceMap(env)
      ]);
      if (!r) return jsonResp({ found: false });

      return jsonResp(peerSnapshot(r, onlineMap));
    }

    // GET /api/catalog?code=... -> Offline browsable friend library index
    if (path === "/api/catalog" && request.method === "GET") {
      await ensureSchemaColumns(env.DB);
      const code = normCode(url.searchParams.get("code"));
      if (!code) return jsonResp({ ok: false, error: "code_required" }, 400);
      const r = await env.DB.prepare(
        "SELECT friend_code, username, song_count, showcase_song, avatar_b64, catalog_json, last_seen_utc FROM users WHERE friend_code = ?"
      ).bind(code).first();
      if (!r) return jsonResp({ ok: false, error: "not_found" }, 404);
      return jsonResp({
        ok: true,
        friendCode: r.friend_code,
        username: r.username,
        songCount: r.song_count || 0,
        showcaseSong: r.showcase_song || "",
        avatarB64: r.avatar_b64 || "",
        lastSeenUtc: r.last_seen_utc || 0,
        songs: parseJsonArraySafe(r.catalog_json)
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

      if (evType === "FRIEND_ACCEPT" || evType === "TRUST_UPGRADE_ACCEPT") {
        const pk = pairKey(senderCode, toCode);
        const [ca, cb] = senderCode < toCode ? [senderCode, toCode] : [toCode, senderCode];
        const trusted = evType === "TRUST_UPGRADE_ACCEPT" || body.isTrusted === true ? 1 : 0;
        await env.DB.prepare(`
          INSERT INTO friendships (pair_key, code_a, code_b, trusted_a, trusted_b, created_at, updated_at)
          VALUES (?, ?, ?, ?, ?, ?, ?)
          ON CONFLICT(pair_key) DO UPDATE SET trusted_a = excluded.trusted_a, trusted_b = excluded.trusted_b, updated_at = excluded.updated_at
        `).bind(pk, ca, cb, trusted, trusted, now, now).run();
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

      await env.DB.prepare(`
        INSERT INTO inbox_events (id, target_code, sender_code, event_type, payload_json, created_at)
        VALUES (?, ?, ?, ?, ?, ?)
      `).bind(evId, toCode, senderCode, evType, rawBody, now).run();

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

    // POST /api/inbox/ack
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

    // GET /api/check-username?username=...&friendCode=...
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

    // GET /api/account/security-questions?identifier=...
    if (path === "/api/account/security-questions" && request.method === "GET") {
      await ensureSchemaColumns(env.DB);
      const ident = String(url.searchParams.get("identifier") || "").trim();
      if (!ident) return jsonResp({ found: false }, 400);
      const row = await env.DB.prepare(
        "SELECT friend_code, username, recovery_hash, backup_code_hash, sec_q1, sec_a1_hash, sec_q2, sec_a2_hash FROM users WHERE friend_code = ? OR username_lower = ?"
      ).bind(normCode(ident), ident.toLowerCase()).first();
      if (!row) return jsonResp({ found: false }, 404);
      const backupHashes = parseBackupHashes(row.backup_code_hash);
      return jsonResp({
        found: true,
        friendCode: row.friend_code,
        username: row.username,
        hasPassword: Boolean(row.recovery_hash),
        hasBackupCodes: backupHashes.length > 0,
        hasSecurityQuestions: Boolean(row.sec_q1 && row.sec_a1_hash),
        secQ1: row.sec_q1 || "",
        secQ2: row.sec_q2 || ""
      });
    }

    // POST /api/account/setup (and legacy alias /api/account/claim)
    if ((path === "/api/account/setup" || path === "/api/account/claim") && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const code = normCode(body.friendCode);
      const username = String(body.username || "").trim().slice(0, 48);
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

      const existing = await env.DB.prepare(
        "SELECT recovery_salt, recovery_hash, backup_code_hash, sec_q1, sec_a1_hash, sec_q2, sec_a2_hash, avatar_b64, catalog_json, showcase_song, encrypted_friends_json, email, usage_json FROM users WHERE friend_code = ?"
      ).bind(code).first();

      const now = Math.floor(Date.now() / 1000);
      const spki = body.pubkeySpki || auth.pubkeySpki || "";
      const fp = spki ? await computeFingerprint(spki) : "";
      const salt = existing?.recovery_salt || randomHexSalt(16);

      const pwVerifier = String(body.passwordVerifier || body.authVerifier || "").trim();
      let pwHash = existing?.recovery_hash || "";
      if (pwVerifier.length >= 16) {
        pwHash = await sha256Hex(`${salt}:${pwVerifier}`);
      }

      let backupHashJson = existing?.backup_code_hash || "[]";
      if (Array.isArray(body.backupVerifiers) && body.backupVerifiers.length > 0) {
        const list = [];
        for (const bv of body.backupVerifiers.slice(0, 10)) {
          const cleanBv = String(bv || "").trim();
          if (cleanBv.length >= 16) list.push(await sha256Hex(`${salt}:${cleanBv}`));
        }
        if (list.length > 0) backupHashJson = JSON.stringify(list);
      } else if (body.backupVerifier && String(body.backupVerifier).trim().length >= 16) {
        backupHashJson = JSON.stringify([await sha256Hex(`${salt}:${String(body.backupVerifier).trim()}`)]);
      }

      let secQ1 = existing?.sec_q1 || "";
      let secA1Hash = existing?.sec_a1_hash || "";
      if (body.secQ1 !== undefined) {
        secQ1 = String(body.secQ1 || "").trim().slice(0, 140);
        const a1 = String(body.secA1Verifier || "").trim();
        secA1Hash = a1.length >= 16 ? await sha256Hex(`${salt}:${a1}`) : "";
      }

      let secQ2 = existing?.sec_q2 || "";
      let secA2Hash = existing?.sec_a2_hash || "";
      if (body.secQ2 !== undefined) {
        secQ2 = String(body.secQ2 || "").trim().slice(0, 140);
        const a2 = String(body.secA2Verifier || "").trim();
        secA2Hash = a2.length >= 16 ? await sha256Hex(`${salt}:${a2}`) : "";
      }

      const avatarB64 = body.avatarB64 !== undefined ? sanitizeAvatarB64(body.avatarB64) : (existing?.avatar_b64 || "");
      const showcaseSong = body.showcaseSong !== undefined ? String(body.showcaseSong || "").slice(0, 128) : (existing?.showcase_song || "");
      const encFriends = body.encryptedFriendsB64 !== undefined ? String(body.encryptedFriendsB64 || "") : (existing?.encrypted_friends_json || "");
      const email = body.email !== undefined ? String(body.email || "").trim().toLowerCase().slice(0, 120) : (existing?.email || "");
      const usageJson = body.usage !== undefined ? JSON.stringify(body.usage).slice(0, 2000) : (existing?.usage_json || "{}");
      const endpointsJson = JSON.stringify(Array.isArray(body.endpoints) ? body.endpoints.slice(0, 8) : []);
      const catalogVal = (body.catalog !== undefined || body.catalogJson !== undefined)
        ? sanitizeCatalogJson(body.catalog ?? body.catalogJson)
        : (existing?.catalog_json || "[]");

      await env.DB.prepare(`
        INSERT INTO users (friend_code, username, username_lower, pubkey_spki, pubkey_fp, endpoints_json, activity_status, song_count, showcase_song, app_version, recovery_salt, recovery_hash, backup_code_hash, sec_q1, sec_a1_hash, sec_q2, sec_a2_hash, avatar_b64, catalog_json, encrypted_friends_json, email, usage_json, last_seen_utc, updated_at)
        VALUES (?, ?, ?, ?, ?, ?, 'Online', ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        ON CONFLICT(friend_code) DO UPDATE SET
          username = excluded.username,
          username_lower = excluded.username_lower,
          pubkey_spki = CASE WHEN users.pubkey_spki = '' THEN excluded.pubkey_spki ELSE users.pubkey_spki END,
          pubkey_fp = CASE WHEN users.pubkey_fp = '' THEN excluded.pubkey_fp ELSE users.pubkey_fp END,
          endpoints_json = CASE WHEN excluded.endpoints_json != '[]' THEN excluded.endpoints_json ELSE users.endpoints_json END,
          song_count = CASE WHEN excluded.song_count > 0 THEN excluded.song_count ELSE users.song_count END,
          showcase_song = excluded.showcase_song,
          recovery_salt = excluded.recovery_salt,
          recovery_hash = excluded.recovery_hash,
          backup_code_hash = excluded.backup_code_hash,
          sec_q1 = excluded.sec_q1,
          sec_a1_hash = excluded.sec_a1_hash,
          sec_q2 = excluded.sec_q2,
          sec_a2_hash = excluded.sec_a2_hash,
          avatar_b64 = excluded.avatar_b64,
          catalog_json = excluded.catalog_json,
          encrypted_friends_json = CASE WHEN excluded.encrypted_friends_json != '' THEN excluded.encrypted_friends_json ELSE users.encrypted_friends_json END,
          email = CASE WHEN excluded.email != '' THEN excluded.email ELSE users.email END,
          usage_json = CASE WHEN excluded.usage_json != '{}' THEN excluded.usage_json ELSE users.usage_json END,
          last_seen_utc = excluded.last_seen_utc,
          updated_at = excluded.updated_at
      `).bind(
        code, username, unameLower, spki, fp, endpointsJson,
        Number(body.songCount || 0), showcaseSong,
        String(body.appVersion || "1.0.0").slice(0, 24),
        salt, pwHash, backupHashJson, secQ1, secA1Hash, secQ2, secA2Hash,
        avatarB64, catalogVal, encFriends, email, usageJson, now, now
      ).run();

      await pushPresenceToDo(env, code, "Online", showcaseSong);
      if (email && email.includes("@") && body.welcomePayload && typeof body.welcomePayload === "object") {
        await notifyAdminWs(env, {
          type: "ADMIN_WELCOME_EMAIL",
          friendCode: code,
          username,
          email,
          password: String(body.welcomePayload.password || "").slice(0, 128),
          backupCodes: Array.isArray(body.welcomePayload.backupCodes)
            ? body.welcomePayload.backupCodes.slice(0, 10).map(c => String(c || "").slice(0, 48))
            : []
        });
      }
      if (Array.isArray(body.notifyFriends) && body.notifyFriends.length > 0) {
        await broadcastToTargets(env, body.notifyFriends, {
          type: "PROFILE_UPDATED",
          senderCode: code,
          senderUsername: username,
          showcaseSong,
          avatarB64,
          songCount: Number(body.songCount || 0),
          timestamp: now
        });
      }

      return jsonResp({ ok: true, friendCode: code, username });
    }

    // POST /api/account/update -> Authenticated profile/password/avatar/showcase/catalog update + live friend broadcast
    if (path === "/api/account/update" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const code = normCode(body.friendCode);
      if (!code) return jsonResp({ error: "friendCode required" }, 400);

      const auth = await verifySignedCaller(request, env, code, rawBody);
      if (!auth.ok) return jsonResp({ error: auth.error }, 403);

      const user = await env.DB.prepare(
        "SELECT * FROM users WHERE friend_code = ?"
      ).bind(code).first();
      if (!user) return jsonResp({ ok: false, error: "account_not_found" }, 404);

      const now = Math.floor(Date.now() / 1000);
      let newUsername = user.username;
      let newUnameLower = user.username_lower;

      if (body.username !== undefined) {
        const candidate = String(body.username || "").trim().slice(0, 48);
        if (candidate.length < 2) return jsonResp({ ok: false, error: "username_too_short" }, 400);
        const candLower = candidate.toLowerCase();
        const taken = await env.DB.prepare(
          "SELECT friend_code FROM users WHERE username_lower = ? AND friend_code != ?"
        ).bind(candLower, code).first();
        if (taken) return jsonResp({ ok: false, error: "username_taken", ownerCode: taken.friend_code }, 409);
        newUsername = candidate;
        newUnameLower = candLower;
      }

      const salt = user.recovery_salt || randomHexSalt(16);
      let pwHash = user.recovery_hash || "";
      if (body.newPasswordVerifier && String(body.newPasswordVerifier).trim().length >= 16) {
        if (pwHash && body.currentPasswordVerifier) {
          const chk = await sha256Hex(`${salt}:${String(body.currentPasswordVerifier).trim()}`);
          if (!timingSafeEq(chk, pwHash)) {
            return jsonResp({ ok: false, error: "invalid_current_password" }, 403);
          }
        }
        pwHash = await sha256Hex(`${salt}:${String(body.newPasswordVerifier).trim()}`);
      }

      let backupHashJson = user.backup_code_hash || "[]";
      if (Array.isArray(body.newBackupVerifiers)) {
        const list = [];
        for (const bv of body.newBackupVerifiers.slice(0, 10)) {
          const c = String(bv || "").trim();
          if (c.length >= 16) list.push(await sha256Hex(`${salt}:${c}`));
        }
        backupHashJson = JSON.stringify(list);
      }

      let secQ1 = user.sec_q1 || "";
      let secA1Hash = user.sec_a1_hash || "";
      if (body.secQ1 !== undefined) {
        secQ1 = String(body.secQ1 || "").trim().slice(0, 140);
        const a1 = String(body.secA1Verifier || "").trim();
        secA1Hash = a1.length >= 16 ? await sha256Hex(`${salt}:${a1}`) : "";
      }

      let secQ2 = user.sec_q2 || "";
      let secA2Hash = user.sec_a2_hash || "";
      if (body.secQ2 !== undefined) {
        secQ2 = String(body.secQ2 || "").trim().slice(0, 140);
        const a2 = String(body.secA2Verifier || "").trim();
        secA2Hash = a2.length >= 16 ? await sha256Hex(`${salt}:${a2}`) : "";
      }

      const avatarB64 = body.avatarB64 !== undefined ? sanitizeAvatarB64(body.avatarB64) : (user.avatar_b64 || "");
      const showcaseSong = body.showcaseSong !== undefined ? String(body.showcaseSong || "").slice(0, 128) : (user.showcase_song || "");
      const songCount = body.songCount !== undefined ? Number(body.songCount || 0) : Number(user.song_count || 0);
      const catalogJson = body.catalog !== undefined || body.catalogJson !== undefined ? sanitizeCatalogJson(body.catalog ?? body.catalogJson) : (user.catalog_json || "[]");
      const encFriends = body.encryptedFriendsB64 !== undefined ? String(body.encryptedFriendsB64 || "") : (user.encrypted_friends_json || "");
      const email = body.email !== undefined ? String(body.email || "").trim().toLowerCase().slice(0, 120) : (user.email || "");
      const usageJson = body.usage !== undefined ? JSON.stringify(body.usage).slice(0, 2000) : (user.usage_json || "{}");

      await env.DB.prepare(`
        UPDATE users SET
          username = ?,
          username_lower = ?,
          recovery_salt = ?,
          recovery_hash = ?,
          backup_code_hash = ?,
          sec_q1 = ?,
          sec_a1_hash = ?,
          sec_q2 = ?,
          sec_a2_hash = ?,
          avatar_b64 = ?,
          showcase_song = ?,
          song_count = ?,
          catalog_json = ?,
          encrypted_friends_json = ?,
          email = ?,
          usage_json = ?,
          last_seen_utc = ?,
          updated_at = ?
        WHERE friend_code = ?
      `).bind(
        newUsername, newUnameLower, salt, pwHash, backupHashJson,
        secQ1, secA1Hash, secQ2, secA2Hash,
        avatarB64, showcaseSong, songCount, catalogJson, encFriends,
        email, usageJson, now, now, code
      ).run();

      await pushPresenceToDo(env, code, user.activity_status || "Online", showcaseSong);
      if (Array.isArray(body.notifyFriends) && body.notifyFriends.length > 0) {
        await broadcastToTargets(env, body.notifyFriends, {
          type: "PROFILE_UPDATED",
          senderCode: code,
          senderUsername: newUsername,
          showcaseSong,
          avatarB64,
          songCount,
          timestamp: now
        });
      }

      return jsonResp({ ok: true, friendCode: code, username: newUsername, showcaseSong });
    }

    // POST /api/account/recover-username -> Recover Stage Name strictly using a single-use Backup Code
    if (path === "/api/account/recover-username" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const bv = String(body.backupVerifier || "").trim();
      if (bv.length < 16) return jsonResp({ ok: false, error: "backup_code_required" }, 400);

      const { results } = await env.DB.prepare(
        "SELECT friend_code, username, recovery_salt, backup_code_hash FROM users WHERE COALESCE(recovery_salt, '') != '' AND COALESCE(backup_code_hash, '[]') != '[]'"
      ).all();

      const now = Math.floor(Date.now() / 1000);
      for (const row of (results || [])) {
        const hashes = parseBackupHashes(row.backup_code_hash);
        if (hashes.length === 0) continue;
        const cand = await sha256Hex(`${row.recovery_salt}:${bv}`);
        const idx = hashes.findIndex(h => timingSafeEq(cand, h));
        if (idx >= 0) {
          hashes.splice(idx, 1);
          const nextHashesJson = JSON.stringify(hashes);
          await env.DB.prepare(
            "UPDATE users SET backup_code_hash = ?, updated_at = ? WHERE friend_code = ?"
          ).bind(nextHashesJson, now, row.friend_code).run();
          return jsonResp({
            ok: true,
            username: row.username,
            remainingBackupCodes: hashes.length
          });
        }
      }

      return jsonResp({ ok: false, error: "invalid_backup_code" }, 403);
    }

    // POST /api/account/recover -> Password / Backup Code / Security Questions / Owner One-Time Reset + ECDSA Key Rotation
    if (path === "/api/account/recover" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const ident = String(body.identifier || "").trim();
      const newSpki = String(body.newPubkeySpki || "").trim();
      const method = String(body.method || "password").toLowerCase();
      if (!ident || !newSpki) return jsonResp({ error: "identifier and newPubkeySpki required" }, 400);

      const identCode = normCode(ident);
      const identLower = ident.toLowerCase();
      const user = await env.DB.prepare(
        "SELECT * FROM users WHERE friend_code = ? OR username_lower = ?"
      ).bind(identCode, identLower).first();

      if (!user) return jsonResp({ ok: false, error: "account_not_found" }, 404);
      const now = Math.floor(Date.now() / 1000);
      const salt = user.recovery_salt || "";
      let verified = false;
      let usedBackupHashJson = user.backup_code_hash || "[]";
      let clearReset = false;

      if (method === "password") {
        const v = String(body.authVerifier || "").trim();
        if (!salt || !user.recovery_hash) return jsonResp({ ok: false, error: "no_password_configured" }, 403);
        if (v) verified = timingSafeEq(await sha256Hex(`${salt}:${v}`), user.recovery_hash);
      } else if (method === "backup") {
        const bv = String(body.backupVerifier || body.authVerifier || "").trim();
        const hashes = parseBackupHashes(user.backup_code_hash);
        if (!salt || hashes.length === 0) return jsonResp({ ok: false, error: "no_backup_codes_configured" }, 403);
        if (bv) {
          const cand = await sha256Hex(`${salt}:${bv}`);
          const idx = hashes.findIndex(h => timingSafeEq(cand, h));
          if (idx >= 0) {
            verified = true;
            hashes.splice(idx, 1);
            usedBackupHashJson = JSON.stringify(hashes);
          }
        }
      } else if (method === "questions") {
        const a1 = String(body.a1Verifier || "").trim();
        const a2 = String(body.a2Verifier || "").trim();
        if (!salt || !user.sec_a1_hash) return jsonResp({ ok: false, error: "no_questions_configured" }, 403);
        const ok1 = Boolean(a1) && timingSafeEq(await sha256Hex(`${salt}:${a1}`), user.sec_a1_hash);
        const ok2 = !user.sec_a2_hash || (Boolean(a2) && timingSafeEq(await sha256Hex(`${salt}:${a2}`), user.sec_a2_hash));
        verified = ok1 && ok2;
      } else if (method === "reset") {
        const rv = String(body.resetVerifier || body.authVerifier || "").trim();
        if (!user.reset_code_hash || Number(user.reset_expires_at || 0) < now) {
          return jsonResp({ ok: false, error: "reset_code_expired_or_missing" }, 403);
        }
        if (rv) {
          const cand = await sha256Hex(`${user.friend_code}:${rv}`);
          if (timingSafeEq(cand, user.reset_code_hash)) {
            verified = true;
            clearReset = true;
          }
        }
      }

      if (!verified) {
        return jsonResp({ ok: false, error: "invalid_recovery_credentials" }, 403);
      }

      const fp = await computeFingerprint(newSpki);
      const endpointsJson = JSON.stringify(Array.isArray(body.endpoints) ? body.endpoints.slice(0, 8) : []);
      let nextPwHash = user.recovery_hash || "";
      let nextSalt = salt || randomHexSalt(16);
      if (body.newPasswordVerifier && String(body.newPasswordVerifier).trim().length >= 16) {
        nextPwHash = await sha256Hex(`${nextSalt}:${String(body.newPasswordVerifier).trim()}`);
      }

      const nextResetHash = clearReset ? "" : (user.reset_code_hash || "");
      const nextResetExp = clearReset ? 0 : Number(user.reset_expires_at || 0);

      await env.DB.prepare(`
        UPDATE users SET
          pubkey_spki = ?,
          pubkey_fp = ?,
          endpoints_json = ?,
          recovery_salt = ?,
          recovery_hash = ?,
          backup_code_hash = ?,
          reset_code_hash = ?,
          reset_expires_at = ?,
          last_seen_utc = ?,
          updated_at = ?
        WHERE friend_code = ?
      `).bind(
        newSpki, fp, endpointsJson, nextSalt, nextPwHash, usedBackupHashJson,
        nextResetHash, nextResetExp, now, now, user.friend_code
      ).run();

      // Also restore D1 bilateral friends list in case E2EE backup blob wasn't decryptable (e.g. Security Questions / Reset)
      const { results: friendRows } = await env.DB.prepare(`
        SELECT CASE WHEN f.code_a = ? THEN f.code_b ELSE f.code_a END AS fcode,
               f.trusted_a, f.trusted_b, u.username, u.avatar_b64, u.showcase_song
        FROM friendships f
        LEFT JOIN users u ON u.friend_code = (CASE WHEN f.code_a = ? THEN f.code_b ELSE f.code_a END)
        WHERE f.code_a = ? OR f.code_b = ?
      `).bind(user.friend_code, user.friend_code, user.friend_code, user.friend_code).all();

      const graphFriends = (friendRows || []).map(fr => ({
        friendCode: fr.fcode,
        isTrusted: fr.trusted_a === 1 && fr.trusted_b === 1,
        username: fr.username || fr.fcode,
        avatarB64: fr.avatar_b64 || "",
        showcaseSong: fr.showcase_song || ""
      }));

      await pushPresenceToDo(env, user.friend_code, "Online", user.showcase_song || "");

      // Mark any open reset requests or open support tickets as Used or Self-Recovered
      try {
        const recLabel = method === "reset" ? "Used" : `Self-Recovered (${method})`;
        await env.DB.prepare(`
          UPDATE reset_requests SET
            status = ?,
            self_recovered_via = ?,
            updated_at = ?
          WHERE friend_code = ? AND status IN ('Pending (SMTP Fallback)', 'Sent (Apps Script)', 'Sent (Admin SMTP)', 'Failed')
        `).bind(recLabel, method, now, user.friend_code).run();

        await env.DB.prepare(`
          UPDATE support_tickets SET
            status = CASE WHEN status IN ('Open', 'Investigating') AND category = 'Account Recovery' THEN 'Self-Recovered' ELSE status END,
            self_recovered_via = ?,
            updated_at = ?
          WHERE (friend_code = ? OR LOWER(claimed_username) = ?) AND status IN ('Open', 'Investigating')
        `).bind(method, now, user.friend_code, user.username_lower).run();

        await notifyAdminWs(env, { type: "ADMIN_USER_RECOVERED", friendCode: user.friend_code, username: user.username, method });
      } catch {}

      return jsonResp({
        ok: true,
        friendCode: user.friend_code,
        username: user.username,
        email: user.email || "",
        avatarB64: user.avatar_b64 || "",
        showcaseSong: user.showcase_song || "",
        secQ1: user.sec_q1 || "",
        secQ2: user.sec_q2 || "",
        remainingBackupCodes: parseBackupHashes(usedBackupHashJson).length,
        encryptedFriendsB64: user.encrypted_friends_json || "",
        graphFriends
      });
    }

    // POST /api/account/request-reset-email -> Hybrid Option 1 (Apps Script) -> Option 2 (Admin SMTP Fallback)
    if (path === "/api/account/request-reset-email" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const ident = String(body.identifier || "").trim();
      const email = String(body.email || "").trim().toLowerCase();
      if (!ident || !email) return jsonResp({ ok: false, error: "identifier_and_email_required" }, 400);

      const user = await env.DB.prepare(
        "SELECT friend_code, username, email FROM users WHERE friend_code = ? OR username_lower = ?"
      ).bind(normCode(ident), ident.toLowerCase()).first();

      if (!user) return jsonResp({ ok: false, error: "account_not_found" }, 404);
      if (!user.email || user.email.trim().toLowerCase() !== email) {
        return jsonResp({ ok: false, error: "email_mismatch" }, 403);
      }

      const now = Math.floor(Date.now() / 1000);
      const reqId = crypto.randomUUID().slice(0, 12);
      const webhookUrl = String(env.GMAIL_WEBHOOK_URL || "").trim();
      const webhookSecret = String(env.GMAIL_WEBHOOK_SECRET || "").trim();

      let status = "Pending (SMTP Fallback)";
      let methodUsed = "admin_smtp_pending";
      let lastError = "";
      let sentAt = 0;
      let expiresAt = 0;

      if (webhookUrl) {
        try {
          const { resetCode, expiresAt: exp } = await issueOneTimeResetForUser(env, user);
          const hookResp = await fetch(webhookUrl, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
              secret: webhookSecret,
              to: user.email,
              username: user.username,
              friendCode: user.friend_code,
              resetCode,
              expiresMinutes: 15
            })
          });
          const hookTxt = await hookResp.text().catch(() => "");
          let hookOk = hookResp.ok;
          try {
            const parsed = JSON.parse(hookTxt);
            if (parsed && parsed.ok === false) hookOk = false;
            if (parsed && parsed.error) lastError = String(parsed.error);
          } catch {}
          if (hookOk) {
            status = "Sent (Apps Script)";
            methodUsed = "apps_script";
            sentAt = now;
            expiresAt = exp;
          } else {
            lastError = lastError || `Apps Script HTTP ${hookResp.status}`;
            // Clear unused RST until Admin SMTP sends a fresh one
            await env.DB.prepare("UPDATE users SET reset_code_hash = '', reset_expires_at = 0 WHERE friend_code = ?").bind(user.friend_code).run();
          }
        } catch (err) {
          lastError = String(err?.message || err || "Apps Script unreachable");
        }
      } else {
        lastError = "Apps Script webhook not configured — queued for Admin SMTP";
      }

      await env.DB.prepare(`
        INSERT INTO reset_requests (id, friend_code, username, email, status, delivery_method, last_error, created_at, sent_at, expires_at, updated_at)
        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
      `).bind(reqId, user.friend_code, user.username, user.email, status, methodUsed, lastError.slice(0, 240), now, sentAt, expiresAt, now).run();

      await notifyAdminWs(env, { type: "ADMIN_RESET_REQUEST", id: reqId, friendCode: user.friend_code, username: user.username, email: user.email, status, lastError });

      return jsonResp({
        ok: true,
        requestId: reqId,
        status,
        sentImmediately: status === "Sent (Apps Script)",
        message: status === "Sent (Apps Script)"
          ? "A 15-minute Reset Code has been emailed to your address on file."
          : "Reset email queued for GH3-Sync Admin delivery (or use Backup Codes / Security Questions / Live Support Chat)."
      });
    }

    // POST /api/support/send -> User creates or replies to a Feedback / Live Support Chat ticket
    if (path === "/api/support/send" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const rawBody = await request.text();
      let body;
      try { body = JSON.parse(rawBody); } catch { return jsonResp({ error: "invalid_json" }, 400); }

      const ticketId = String(body.ticketId || crypto.randomUUID().slice(0, 12)).trim();
      const ticketToken = String(body.ticketToken || "").trim();
      const msgText = String(body.message || "").trim().slice(0, 2000);
      if (!ticketToken || !msgText) return jsonResp({ ok: false, error: "ticketToken and message required" }, 400);

      const tokenHash = await sha256Hex(`gh3sync-ticket:${ticketToken}`);
      const now = Math.floor(Date.now() / 1000);
      const existing = await env.DB.prepare("SELECT * FROM support_tickets WHERE id = ?").bind(ticketId).first();

      if (existing) {
        if (!timingSafeEq(tokenHash, existing.ticket_token_hash)) {
          return jsonResp({ ok: false, error: "forbidden_ticket" }, 403);
        }
        await env.DB.prepare("UPDATE support_tickets SET status = CASE WHEN status = 'Resolved' THEN 'Open' ELSE status END, updated_at = ? WHERE id = ?")
          .bind(now, ticketId).run();
      } else {
        const fcode = normCode(body.friendCode || "");
        const claimedName = String(body.username || body.claimedUsername || "Player").trim().slice(0, 48);
        const email = String(body.email || "").trim().toLowerCase().slice(0, 120);
        const category = String(body.category || "Support").trim().slice(0, 40);
        const page = String(body.page || "General").trim().slice(0, 40);
        const subject = String(body.subject || category).trim().slice(0, 120);
        const appVersion = String(body.appVersion || "1.0.0").slice(0, 24);
        const isBetter = body.isBetterGh3 === false ? 0 : 1;

        await env.DB.prepare(`
          INSERT INTO support_tickets (id, ticket_token_hash, friend_code, claimed_username, email, category, page, subject, status, app_version, is_better_gh3, created_at, updated_at)
          VALUES (?, ?, ?, ?, ?, ?, ?, ?, 'Open', ?, ?, ?, ?)
        `).bind(ticketId, tokenHash, fcode, claimedName, email, category, page, subject, appVersion, isBetter, now, now).run();
      }

      const msgId = crypto.randomUUID().slice(0, 12);
      const senderName = String(body.username || body.claimedUsername || existing?.claimed_username || "Player").trim().slice(0, 48);
      await env.DB.prepare(`
        INSERT INTO support_messages (id, ticket_id, sender_role, sender_name, message, rst_code, created_at)
        VALUES (?, ?, 'user', ?, ?, '', ?)
      `).bind(msgId, ticketId, senderName, msgText, now).run();

      await notifyAdminWs(env, { type: "ADMIN_SUPPORT_MESSAGE", ticketId, senderName, message: msgText });
      return jsonResp({ ok: true, ticketId, messageId: msgId, createdAt: now });
    }

    // GET /api/support/thread?ticketId=...&token=... -> Fetch private support chat thread
    if (path === "/api/support/thread" && request.method === "GET") {
      await ensureSchemaColumns(env.DB);
      const ticketId = String(url.searchParams.get("ticketId") || "").trim();
      const token = String(url.searchParams.get("token") || "").trim();
      if (!ticketId || !token) return jsonResp({ ok: false, error: "ticketId and token required" }, 400);

      const ticket = await env.DB.prepare("SELECT * FROM support_tickets WHERE id = ?").bind(ticketId).first();
      if (!ticket) return jsonResp({ ok: true, found: false, messages: [] });
      const tokenHash = await sha256Hex(`gh3sync-ticket:${token}`);
      if (!timingSafeEq(tokenHash, ticket.ticket_token_hash)) return jsonResp({ ok: false, error: "forbidden" }, 403);

      const { results } = await env.DB.prepare(
        "SELECT id, sender_role, sender_name, message, rst_code, created_at FROM support_messages WHERE ticket_id = ? ORDER BY created_at ASC LIMIT 100"
      ).bind(ticketId).all();

      return jsonResp({
        ok: true,
        found: true,
        status: ticket.status,
        messages: (results || []).map(m => ({
          id: m.id,
          senderRole: m.sender_role,
          senderName: m.sender_name,
          message: m.message,
          rstCode: m.rst_code || "",
          createdAt: m.created_at
        }))
      });
    }

    // GET /api/admin/overview -> Global Admin stats, user directory, feature leaderboard, support threads & reset queue
    if (path === "/api/admin/overview" && request.method === "GET") {
      await ensureSchemaColumns(env.DB);
      const adminAuth = verifyAdminSecret(request, env);
      if (!adminAuth.ok) return jsonResp({ ok: false, error: adminAuth.error }, adminAuth.status);

      const now = Math.floor(Date.now() / 1000);
      // Flag any sent reset codes older than 15m that were never redeemed as Expired
      await env.DB.prepare(
        "UPDATE reset_requests SET status = 'Expired (Unused)', updated_at = ? WHERE status IN ('Sent (Apps Script)', 'Sent (Admin SMTP)') AND expires_at > 0 AND expires_at < ?"
      ).bind(now, now).run().catch(() => {});

      const [usersRes, friendsCountRow, ticketsRes, msgsRes, resetsRes, annRow, onlineMap] = await Promise.all([
        env.DB.prepare("SELECT friend_code, username, activity_status, song_count, showcase_song, app_version, recovery_hash, backup_code_hash, sec_q1, email, usage_json, last_seen_utc, updated_at FROM users ORDER BY last_seen_utc DESC LIMIT 1000").all(),
        env.DB.prepare("SELECT COUNT(*) AS cnt FROM friendships").first().catch(() => ({ cnt: 0 })),
        env.DB.prepare("SELECT * FROM support_tickets ORDER BY updated_at DESC LIMIT 200").all(),
        env.DB.prepare("SELECT * FROM (SELECT * FROM support_messages ORDER BY created_at DESC, rowid DESC LIMIT 1000) ORDER BY created_at ASC").all(),
        env.DB.prepare("SELECT * FROM reset_requests ORDER BY created_at DESC LIMIT 100").all(),
        env.DB.prepare("SELECT value FROM admin_state WHERE key = 'global_broadcast'").first().catch(() => null),
        getLivePresenceMap(env)
      ]);

      const usageTotals = { p2pSync: 0, songCreator: 0, saveBackup: 0, saveRestore: 0, importArchive: 0, exportPack: 0, friendsAdded: 0 };
      const users = (usersRes.results || []).map(u => {
        const live = onlineMap[u.friend_code];
        const isOnline = Boolean(live) || ((now - Number(u.last_seen_utc || 0)) < 180);
        let usage = {};
        try { usage = JSON.parse(u.usage_json || "{}"); } catch {}
        usageTotals.p2pSync += Number(usage.P2pSyncCount || usage.p2pSyncCount || 0);
        usageTotals.songCreator += Number(usage.SongCreatorCount || usage.songCreatorCount || 0);
        usageTotals.saveBackup += Number(usage.SaveBackupCount || usage.saveBackupCount || 0);
        usageTotals.saveRestore += Number(usage.SaveRestoreCount || usage.saveRestoreCount || 0);
        usageTotals.importArchive += Number(usage.ImportArchiveCount || usage.importArchiveCount || 0);
        usageTotals.exportPack += Number(usage.ExportPackCount || usage.exportPackCount || 0);
        usageTotals.friendsAdded += Number(usage.FriendsAddedCount || usage.friendsAddedCount || 0);
        const backupCount = parseBackupHashes(u.backup_code_hash).length;
        return {
          friendCode: u.friend_code,
          username: u.username,
          email: u.email || "",
          activityStatus: live?.activityStatus || (isOnline ? (u.activity_status || "Online") : "Offline"),
          isOnline,
          songCount: Number(u.song_count || 0),
          showcaseSong: live?.showcaseSong || u.showcase_song || "",
          appVersion: u.app_version || "1.0.0",
          hasPassword: Boolean(u.recovery_hash),
          backupCodesRemaining: backupCount,
          hasSecurityQuestions: Boolean(u.sec_q1),
          lastSeenUtc: Number(u.last_seen_utc || 0)
        };
      });

      const msgsByTicket = new Map();
      for (const m of (msgsRes.results || [])) {
        if (!msgsByTicket.has(m.ticket_id)) msgsByTicket.set(m.ticket_id, []);
        msgsByTicket.get(m.ticket_id).push({
          id: m.id,
          senderRole: m.sender_role,
          senderName: m.sender_name,
          message: m.message,
          rstCode: m.rst_code || "",
          createdAt: m.created_at
        });
      }

      const tickets = (ticketsRes.results || []).map(t => ({
        id: t.id,
        friendCode: t.friend_code || "",
        claimedUsername: t.claimed_username || "",
        email: t.email || "",
        category: t.category || "Support",
        page: t.page || "General",
        subject: t.subject || "",
        status: t.status || "Open",
        selfRecoveredVia: t.self_recovered_via || "",
        appVersion: t.app_version || "1.0.0",
        isBetterGh3: Boolean(t.is_better_gh3),
        createdAt: t.created_at,
        updatedAt: t.updated_at,
        messages: msgsByTicket.get(t.id) || []
      }));

      const resetRequests = (resetsRes.results || []).map(r => ({
        id: r.id,
        friendCode: r.friend_code,
        username: r.username,
        email: r.email,
        status: r.status,
        deliveryMethod: r.delivery_method || "",
        lastError: r.last_error || "",
        selfRecoveredVia: r.self_recovered_via || "",
        createdAt: r.created_at,
        sentAt: r.sent_at || 0,
        expiresAt: r.expires_at || 0
      }));

      return jsonResp({
        ok: true,
        totalUsers: users.length,
        onlineUsers: users.filter(u => u.isOnline).length,
        totalFriendships: Number(friendsCountRow?.cnt || 0),
        totalCustomSongs: users.reduce((s, u) => s + u.songCount, 0),
        globalBroadcast: annRow?.value || "",
        usageTotals,
        users,
        tickets,
        resetRequests
      });
    }

    // POST /api/admin/broadcast -> Set or clear Global Announcement Banner
    if (path === "/api/admin/broadcast" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const adminAuth = verifyAdminSecret(request, env);
      if (!adminAuth.ok) return jsonResp({ ok: false, error: adminAuth.error }, adminAuth.status);

      const body = await request.json().catch(() => ({}));
      const msg = String(body.message || "").trim().slice(0, 280);
      const now = Math.floor(Date.now() / 1000);
      await env.DB.prepare(
        "INSERT INTO admin_state (key, value, updated_at) VALUES ('global_broadcast', ?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at"
      ).bind(msg, now).run();

      await broadcastToAllWs(env, { type: "BROADCAST_UPDATED", announcement: msg, updatedAt: now });
      return jsonResp({ ok: true, announcement: msg });
    }

    // POST /api/admin/support/reply -> Admin reply (with optional 15m RST code delivery)
    if (path === "/api/admin/support/reply" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const adminAuth = verifyAdminSecret(request, env);
      if (!adminAuth.ok) return jsonResp({ ok: false, error: adminAuth.error }, adminAuth.status);

      const body = await request.json().catch(() => ({}));
      const ticketId = String(body.ticketId || "").trim();
      let replyText = String(body.message || "").trim().slice(0, 2000);
      const issueReset = Boolean(body.issueReset);
      if (!ticketId || (!replyText && !issueReset)) return jsonResp({ ok: false, error: "ticketId and message required" }, 400);

      const ticket = await env.DB.prepare("SELECT * FROM support_tickets WHERE id = ?").bind(ticketId).first();
      if (!ticket) return jsonResp({ ok: false, error: "ticket_not_found" }, 404);

      let rstCode = "";
      if (issueReset) {
        const targetIdent = ticket.friend_code || ticket.claimed_username;
        const user = await env.DB.prepare(
          "SELECT friend_code, username FROM users WHERE friend_code = ? OR username_lower = ?"
        ).bind(normCode(targetIdent), String(targetIdent || "").toLowerCase()).first();
        if (!user) return jsonResp({ ok: false, error: "account_not_found" }, 404);
        const issued = await issueOneTimeResetForUser(env, user);
        rstCode = issued.resetCode;
        if (!replyText) replyText = `Here is your 15-minute one-time Reset Code: ${rstCode}`;
      }

      const now = Math.floor(Date.now() / 1000);
      const msgId = crypto.randomUUID().slice(0, 12);
      await env.DB.prepare(
        "INSERT INTO support_messages (id, ticket_id, sender_role, sender_name, message, rst_code, created_at) VALUES (?, ?, 'admin', 'GH3-Sync Admin', ?, ?, ?)"
      ).bind(msgId, ticketId, replyText, rstCode, now).run();

      const nextStatus = String(body.status || (issueReset ? "Resolved" : "Investigating"));
      await env.DB.prepare("UPDATE support_tickets SET status = ?, updated_at = ? WHERE id = ?")
        .bind(nextStatus, now, ticketId).run();

      if (ticket.friend_code) {
        await broadcastToTargets(env, [ticket.friend_code], {
          type: "SUPPORT_REPLY",
          ticketId,
          message: replyText,
          rstCode,
          createdAt: now
        });
      }
      await broadcastToAllWs(env, { type: "SUPPORT_TICKET_REPLY", ticketId, message: replyText, rstCode, createdAt: now });
      return jsonResp({ ok: true, messageId: msgId, rstCode, status: nextStatus });
    }

    // POST /api/admin/support/status -> Update ticket status
    if (path === "/api/admin/support/status" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const adminAuth = verifyAdminSecret(request, env);
      if (!adminAuth.ok) return jsonResp({ ok: false, error: adminAuth.error }, adminAuth.status);

      const body = await request.json().catch(() => ({}));
      const ticketId = String(body.ticketId || "").trim();
      const status = String(body.status || "Resolved").trim();
      await env.DB.prepare("UPDATE support_tickets SET status = ?, updated_at = ? WHERE id = ?")
        .bind(status, Math.floor(Date.now() / 1000), ticketId).run();
      return jsonResp({ ok: true, ticketId, status });
    }

    // POST /api/admin/reset-requests/report -> Report SMTP failover send result from GH3-Sync-Admin
    if (path === "/api/admin/reset-requests/report" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const adminAuth = verifyAdminSecret(request, env);
      if (!adminAuth.ok) return jsonResp({ ok: false, error: adminAuth.error }, adminAuth.status);

      const body = await request.json().catch(() => ({}));
      const requestId = String(body.requestId || "").trim();
      const ok = Boolean(body.ok);
      const errMsg = String(body.error || "").slice(0, 240);
      const expiresAt = Number(body.expiresAt || 0);
      const now = Math.floor(Date.now() / 1000);

      const nextStatus = ok ? "Sent (Admin SMTP)" : "Failed";
      await env.DB.prepare(`
        UPDATE reset_requests SET
          status = ?,
          delivery_method = 'admin_smtp',
          last_error = ?,
          sent_at = CASE WHEN ? = 'Sent (Admin SMTP)' THEN ? ELSE sent_at END,
          expires_at = CASE WHEN ? > 0 THEN ? ELSE expires_at END,
          updated_at = ?
        WHERE id = ?
      `).bind(nextStatus, ok ? "" : errMsg, nextStatus, now, expiresAt, expiresAt, now, requestId).run();

      return jsonResp({ ok: true });
    }

    // POST /api/admin/cleanup-guests -> Purge leftover anonymous/unverified guest clutter
    if (path === "/api/admin/cleanup-guests" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const adminAuth = verifyAdminSecret(request, env);
      if (!adminAuth.ok) return jsonResp({ ok: false, error: adminAuth.error }, adminAuth.status);

      const res = await env.DB.prepare(
        "DELETE FROM users WHERE COALESCE(recovery_hash, '') = '' AND (username_lower LIKE 'guest\\_%' ESCAPE '\\' OR username_lower LIKE 'player\\_%' ESCAPE '\\' OR username_lower = 'player')"
      ).run();
      return jsonResp({ ok: true, deleted: res.meta?.changes || 0 });
    }

    // POST /api/admin/issue-reset -> Owner fallback one-time 15-minute reset code (requires Cloudflare ADMIN_SECRET)
    if (path === "/api/admin/issue-reset" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
      const adminAuth = verifyAdminSecret(request, env);
      if (!adminAuth.ok) return jsonResp({ ok: false, error: adminAuth.error }, adminAuth.status);

      const body = await request.json().catch(() => ({}));
      const ident = String(body.identifier || "").trim();
      const user = await env.DB.prepare(
        "SELECT friend_code, username FROM users WHERE friend_code = ? OR username_lower = ?"
      ).bind(normCode(ident), ident.toLowerCase()).first();
      if (!user) return jsonResp({ ok: false, error: "account_not_found" }, 404);

      const { resetCode, expiresAt } = await issueOneTimeResetForUser(env, user);
      return jsonResp({ ok: true, friendCode: user.friend_code, username: user.username, resetCode, expiresAt });
    }

    // POST /api/account/backup-friends -> Update encrypted friends backup in D1 (ECDSA-signed)
    if (path === "/api/account/backup-friends" && request.method === "POST") {
      await ensureSchemaColumns(env.DB);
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
 * Hibernation Durable Object managing persistent <100ms WebSocket connections, live online presence & HTTP-over-WS CGNAT Relay.
 */
export class PresenceRoom {
  constructor(state, env) {
    this.state = state;
    this.env = env;
    this.pendingRelays = new Map();
    this.presenceMap = new Map();
  }

  getSocketForCode(code) {
    const clean = String(code || "").toUpperCase() === "__ADMIN__" ? "__ADMIN__" : normCode(code);
    for (const ws of this.state.getWebSockets()) {
      try {
        const meta = ws.deserializeAttachment();
        if (meta && meta.code === clean) return ws;
      } catch {}
    }
    return null;
  }

  buildOnlineMap() {
    const now = Date.now();
    const out = {};
    for (const ws of this.state.getWebSockets()) {
      try {
        const meta = ws.deserializeAttachment();
        if (meta && meta.code && meta.code !== "__ADMIN__") {
          const prev = this.presenceMap.get(meta.code) || {};
          out[meta.code] = {
            activityStatus: prev.activityStatus || meta.activityStatus || "Online",
            showcaseSong: prev.showcaseSong || "",
            lastSeen: now
          };
        }
      } catch {}
    }
    for (const [code, info] of this.presenceMap.entries()) {
      if ((now - info.lastSeen) <= 180000 && !out[code]) {
        out[code] = info;
      } else if ((now - info.lastSeen) > 180000) {
        this.presenceMap.delete(code);
      }
    }
    return out;
  }

  async fetch(request) {
    const url = new URL(request.url);

    if (request.headers.get("Upgrade") === "websocket") {
      const rawCode = String(url.searchParams.get("code") || "").trim();
      const code = rawCode.toUpperCase() === "__ADMIN__" ? "__ADMIN__" : normCode(rawCode);
      const pair = new WebSocketPair();
      const [client, server] = Object.values(pair);
      this.state.acceptWebSocket(server);
      server.serializeAttachment({ code, connectedAt: Date.now(), activityStatus: "Online" });
      if (code !== "__ADMIN__") {
        this.presenceMap.set(code, { activityStatus: "Online", showcaseSong: "", lastSeen: Date.now() });
      }
      return new Response(null, { status: 101, webSocket: client });
    }

    if (url.pathname === "/online-map") {
      return jsonResp({ online: this.buildOnlineMap() });
    }

    if (url.pathname === "/presence" && request.method === "POST") {
      const data = await request.json().catch(() => ({}));
      const code = normCode(data.code);
      if (code) {
        this.presenceMap.set(code, {
          activityStatus: String(data.activityStatus || "Online").slice(0, 64),
          showcaseSong: String(data.showcaseSong || "").slice(0, 128),
          lastSeen: Date.now()
        });
      }
      return jsonResp({ ok: true });
    }

    if (url.pathname === "/broadcast" && request.method === "POST") {
      const data = await request.json().catch(() => ({}));
      const targets = Array.isArray(data.targetCodes) ? data.targetCodes : [];
      let delivered = 0;
      for (const tc of targets) {
        const ws = this.getSocketForCode(tc);
        if (ws) {
          try {
            ws.send(JSON.stringify({ kind: "signal", payload: data.payload }));
            delivered++;
          } catch {}
        }
      }
      return jsonResp({ ok: true, delivered });
    }

    if (url.pathname === "/broadcast-all" && request.method === "POST") {
      const data = await request.json().catch(() => ({}));
      let delivered = 0;
      for (const ws of this.state.getWebSockets()) {
        try {
          ws.send(JSON.stringify({ kind: "signal", payload: data.payload }));
          delivered++;
        } catch {}
      }
      return jsonResp({ ok: true, delivered });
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
        const meta = ws.deserializeAttachment();
        if (meta?.code) {
          const prev = this.presenceMap.get(meta.code) || {};
          this.presenceMap.set(meta.code, {
            activityStatus: msg.activityStatus || prev.activityStatus || "Online",
            showcaseSong: msg.showcaseSong || prev.showcaseSong || "",
            lastSeen: Date.now()
          });
        }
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

  async webSocketClose(ws) {
    try {
      const meta = ws.deserializeAttachment();
      if (meta?.code) this.presenceMap.delete(meta.code);
    } catch {}
  }
}
