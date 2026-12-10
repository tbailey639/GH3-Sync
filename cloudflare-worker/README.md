# GH3-Sync Cloudflare Worker + D1 + Durable Object WebSocket Relay

This free-tier ($0/mo) backend powers permanent Stage Name & Friend Code search (online & offline), ECDSA P-256 identity protection, symmetric unfriend propagation, `<100ms` Durable Object WebSocket lobby presence/SFX/invites, and built-in CGNAT chunked HTTP-over-WebSocket relay fallback.

## One-Time Activation on Your Cloudflare Account ($0 Free Tier)
1. Install Node.js & Wrangler, or create a free D1 database named `gh3sync-directory` in the Cloudflare Dashboard:
   ```bash
   cd cloudflare-worker
   npm install
   npx wrangler login
   npx wrangler d1 create gh3sync-directory
   ```
2. Copy your D1 `database_id` into `cloudflare-worker/wrangler.toml`, then apply the schema & deploy:
   ```bash
   npx wrangler d1 execute gh3sync-directory --remote --file=./schema.sql
   npx wrangler deploy
   ```
3. *(Optional Auto-Deploy)* In GitHub repo **Settings -> Secrets and variables -> Actions**, add `CLOUDFLARE_API_TOKEN` and `CLOUDFLARE_ACCOUNT_ID` so pushes to `cloudflare-worker/` auto-deploy.
4. Enter your deployed `https://<your-worker>.workers.dev` URL in **GH3-Sync -> Settings -> General & Network -> Relay Server URL** (or set it as default before releasing). When left unset or unreachable, GH3-Sync automatically races direct LAN/Mesh/UPnP endpoints and falls back cleanly without errors.
