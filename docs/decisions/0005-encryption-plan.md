# 0005 Encryption: plan for end-to-end now, add it later
Date: 2026-12-21 · Status: accepted

Context: Users want the admin to be technically unable to read their records. Server-side encryption cannot guarantee that.
Decision: Design the schema for client-side (end-to-end) encryption now (`enc_*` columns, wrapped keys, `key_version`) and ship it in phase 2. Until then: RLS, no admin grants, encrypted backups and encrypted integration credentials.
Consequences: Phase 2 moves totals, search and classification to the client for encrypted accounts, and needs a recovery-key flow. Details in security-privacy.md.
