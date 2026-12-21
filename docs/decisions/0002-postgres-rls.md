# 0002 PostgreSQL with row-level security as the authorization layer
Date: 2026-12-21 · Status: accepted

Context: Shared accounts with per-entry privacy; a bug in an endpoint must not leak data.
Decision: Each service has its own role; user context is set per transaction (`app.user_id`); RLS policies decide row access; entry details live in a separate table so they can be hidden while amounts stay visible.
Consequences: Plain SQL via Npgsql rather than an ORM for app data, so policies and queries stay visible. Every new table needs policies, grants and a privacy test.
