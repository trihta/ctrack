# 0004 Integrations in a separate worker with a Postgres job queue
Date: 2026-12-21 · Status: accepted

Context: Bank sync, OCR and classification are slow, can fail, and must not affect the API.
Decision: A worker service claims jobs from `app.jobs` with SKIP LOCKED; providers are plugins that only fetch; staging, de-duplication and posting are shared; posting runs as the user under RLS.
Consequences: No extra infrastructure (no Redis/RabbitMQ). Throughput is plenty for household scale; revisit if it grows.
