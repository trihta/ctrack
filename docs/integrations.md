# Integrations and background jobs
Summary: The worker runs a Postgres-backed job queue. Integrations are provider plugins that only fetch and normalise; staging, de-duplication and posting to the ledger are shared, and posting happens as the user under RLS.
Code: src/Ctrack.Worker/Jobs.cs, src/Ctrack.Worker/Integrations.cs, src/Ctrack.Worker/BarcodeLookupJob.cs, db/migrations/0003_ops.sql
Related: data-model.md, security-privacy.md
Last updated: 2026-12-21

## Job queue

- A job is a row in `app.jobs` (`kind`, `payload` jsonb, `run_at`). Anyone with insert rights enqueues by inserting.
- The worker claims with `FOR UPDATE SKIP LOCKED`, so several workers can run safely.
- Failure: retry with exponential backoff (2^attempts minutes) up to `max_attempts`, then `failed`. Jobs stuck in `running` for 15 minutes are reclaimed.
- Handlers implement `IJobHandler` (`Kind`, `HandleAsync`) and are registered in `Program.cs`.

## Import pipeline (job `integration.sync`, payload `{"connectionId": …}`)

1. Load the connection; decrypt its credentials with `Worker:CredentialKey` (AES-256-GCM).
2. `IIntegrationProvider.FetchAsync` returns normalised `StagedTransaction`s (and refreshed credentials, if any).
3. Rows go into `app.import_staging`, unique per connection and external id.
4. Posting runs as the connection's user: each staged row becomes an entry with `source='bank'` and `source_ref=external id`; the unique index makes repeats `duplicate`. Payee default items attach the entry to an item (inventory.md).
5. Connection status and `last_sync_at` are updated; errors are stored on the connection and shown in the admin console (never credentials).

## Adding a provider

Implement `IIntegrationProvider` (`Id`, `FetchAsync`), register it in `Program.cs`, and add a way for users to create the connection (consent flow in the API). Planned providers:

- **Bank sync (PSD2):** via an open-banking aggregator; check which ones accept new sign-ups when building it. Consent expires (usually 90–180 days) → status `expired`, user is asked to renew.
- **Receipt OCR:** upload in the API, a job runs OCR and calls `app.ingest_receipt` with the lines (see inventory.md); the matching, stock and shopping-list logic already exists.
- **Exchange rates:** daily ECB reference rates for multi-currency totals.

## Barcode lookup (job `barcode.lookup`)

`BarcodeLookupJob` fetches public product data from Open Food Facts into `app.barcode_cache` (found or not found). Only the barcode is sent. Server errors retry through the job queue; duplicates exit early when the cache already has the code.

## Classification

Order: user's explicit choice → payee default category → rules → model. `entry_details.classified_by` records which. In phase 2 (encrypted details) classification moves to the client.

## Webhooks

Provider webhooks will hit an API endpoint that verifies the signature and only enqueues a job; all work happens in the worker.
