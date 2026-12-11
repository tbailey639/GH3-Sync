-- GH3-Sync Permanent Friend Directory, Accounts, Avatars, Offline Catalogs & Bilateral Friendships

CREATE TABLE IF NOT EXISTS users (
    friend_code TEXT PRIMARY KEY,
    username TEXT NOT NULL,
    username_lower TEXT NOT NULL,
    pubkey_spki TEXT DEFAULT '',
    pubkey_fp TEXT DEFAULT '',
    endpoints_json TEXT DEFAULT '[]',
    activity_status TEXT DEFAULT 'Online',
    song_count INTEGER DEFAULT 0,
    showcase_song TEXT DEFAULT '',
    app_version TEXT DEFAULT '1.0.0',
    recovery_salt TEXT DEFAULT '',
    recovery_hash TEXT DEFAULT '',
    backup_code_hash TEXT DEFAULT '[]',
    sec_q1 TEXT DEFAULT '',
    sec_a1_hash TEXT DEFAULT '',
    sec_q2 TEXT DEFAULT '',
    sec_a2_hash TEXT DEFAULT '',
    avatar_b64 TEXT DEFAULT '',
    catalog_json TEXT DEFAULT '[]',
    reset_code_hash TEXT DEFAULT '',
    reset_expires_at INTEGER DEFAULT 0,
    encrypted_friends_json TEXT DEFAULT '',
    last_seen_utc INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_users_username_lower ON users(username_lower);
CREATE INDEX IF NOT EXISTS idx_users_last_seen ON users(last_seen_utc DESC);

CREATE TABLE IF NOT EXISTS friend_requests (
    id TEXT PRIMARY KEY,
    from_code TEXT NOT NULL,
    to_code TEXT NOT NULL,
    request_type TEXT NOT NULL DEFAULT 'Friend',
    is_trusted INTEGER NOT NULL DEFAULT 1,
    payload_json TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'Pending',
    created_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_req_to_status ON friend_requests(to_code, status);
CREATE INDEX IF NOT EXISTS idx_req_pair ON friend_requests(from_code, to_code);

CREATE TABLE IF NOT EXISTS friendships (
    pair_key TEXT PRIMARY KEY,
    code_a TEXT NOT NULL,
    code_b TEXT NOT NULL,
    trusted_a INTEGER NOT NULL DEFAULT 1,
    trusted_b INTEGER NOT NULL DEFAULT 1,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_friend_a ON friendships(code_a);
CREATE INDEX IF NOT EXISTS idx_friend_b ON friendships(code_b);

CREATE TABLE IF NOT EXISTS inbox_events (
    id TEXT PRIMARY KEY,
    target_code TEXT NOT NULL,
    sender_code TEXT NOT NULL,
    event_type TEXT NOT NULL,
    payload_json TEXT NOT NULL,
    created_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_inbox_target ON inbox_events(target_code, created_at);
