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
    email TEXT DEFAULT '',
    usage_json TEXT DEFAULT '{}',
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

CREATE TABLE IF NOT EXISTS support_tickets (
    id TEXT PRIMARY KEY,
    ticket_token_hash TEXT NOT NULL,
    friend_code TEXT DEFAULT '',
    claimed_username TEXT DEFAULT '',
    email TEXT DEFAULT '',
    category TEXT DEFAULT 'Support',
    page TEXT DEFAULT 'General',
    subject TEXT DEFAULT '',
    status TEXT DEFAULT 'Open',
    self_recovered_via TEXT DEFAULT '',
    app_version TEXT DEFAULT '1.0.0',
    is_better_gh3 INTEGER DEFAULT 1,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_tickets_status ON support_tickets(status, updated_at DESC);

CREATE TABLE IF NOT EXISTS support_messages (
    id TEXT PRIMARY KEY,
    ticket_id TEXT NOT NULL,
    sender_role TEXT NOT NULL,
    sender_name TEXT NOT NULL,
    message TEXT NOT NULL,
    rst_code TEXT DEFAULT '',
    created_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_support_msgs_ticket ON support_messages(ticket_id, created_at ASC);

CREATE TABLE IF NOT EXISTS reset_requests (
    id TEXT PRIMARY KEY,
    friend_code TEXT NOT NULL,
    username TEXT NOT NULL,
    email TEXT NOT NULL,
    status TEXT NOT NULL,
    delivery_method TEXT DEFAULT '',
    last_error TEXT DEFAULT '',
    self_recovered_via TEXT DEFAULT '',
    created_at INTEGER NOT NULL,
    sent_at INTEGER DEFAULT 0,
    expires_at INTEGER DEFAULT 0,
    updated_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_reset_req_status ON reset_requests(status, updated_at DESC);

CREATE TABLE IF NOT EXISTS admin_state (
    key TEXT PRIMARY KEY,
    value TEXT DEFAULT '',
    updated_at INTEGER NOT NULL
);
