import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

const src = await readFile(new URL("../cloudflare-worker/src/index.js", import.meta.url), "utf8");
const { default: worker } = await import("data:text/javascript;base64," + Buffer.from(src).toString("base64"));
let queries = 0, lookups = 0;
const code = "GH3-1234-5678";
const env = {
  DB: { prepare(sql) {
    queries++;
    assert.match(sql, /FROM users WHERE friend_code IN \(\?,\?\)/);
    return { bind(...ids) {
      assert.deepEqual(ids, [code, "GH3-AAAA-BBBB"]);
      return { all: async () => ({ results: [{ friend_code: code, username: "Test", endpoints_json: "[]" }] }) };
    }};
  }},
  PRESENCE_ROOM: {
    idFromName: name => name,
    get: () => ({ fetch: async () => {
      lookups++;
      return Response.json({ online: { [code]: { activityStatus: "In Lobby", lastSeen: Date.now() } } });
    } })
  }
};
const run = codes => worker.fetch(new Request("https://fixture.invalid/api/presence", {
  method: "POST", body: JSON.stringify({ codes })
}), env);
for (const invalid of [[], [null], [" "], Array(25).fill(code)])
  assert.equal((await run(invalid)).status, 400);
const result = await (await run([code, "12345678", "aaaa-bbbb"])).json();
assert.equal(result.friends.length, 1);
assert.equal(result.friends[0].isOnline, true);
assert.equal(result.friends[0].activityStatus, "In Lobby");
assert.equal(queries, 1);
assert.equal(lookups, 1);
console.log("PASS Worker presence limits, deduplication, directory query and live status");
