# Integrations and background jobs
Summary: The worker runs a Postgres-backed job queue. Integrations are provider plugins that only fetch and normalise; staging, de-duplication and posting to the ledger are shared, and posting happens as the user under RLS.
Code: src/Ctrack.Worker/Jobs.cs, src/Ctrack.Worker/Integrations.cs, src/Ctrack.Worker/BarcodeLookupJob.cs, src/Ctrack.Worker/ReceiptScanning.cs, db/migrations/0003_ops.sql
Related: data-model.md, import-export.md, security-privacy.md
Last updated: 2026-12-23

## Job queue

- A job is a row in `app.jobs` (`kind`, `payload` jsonb, `run_at`). Anyone with insert rights enqueues by inserting.
- The worker claims with `FOR UPDATE SKIP LOCKED`, so several workers can run safely.
- Failure: retry with exponential backoff (2^attempts minutes) up to `max_attempts`, then `failed`. A running job is renewed every 5 minutes; one that wasn't for 15 minutes is taken over, or given up after `max_attempts`. Every claim counts `attempts` up, and only the newest one may renew or finish the job, so a worker that comes back late can't overwrite the result. A job can still run twice after a crash: handlers must be able to repeat their work.
- Handlers implement `IJobHandler` (`Kind`, `HandleAsync`) and are registered in `Program.cs`.

## Import pipeline (job `integration.sync`, payload `{"connectionId": …}`)

1. Load the connection; decrypt its credentials with `Worker:CredentialKey` (AES-256-GCM).
2. `IIntegrationProvider.FetchAsync` returns normalised `StagedTransaction`s (and refreshed credentials, if any).
3. Rows go into `app.import_staging`, unique per connection and external id.
4. Posting runs as the connection's user, with the same matching and saving as an imported file (`LedgerImport`, import-export.md): what `bank_refs` knows or what is clearly an entry already is `duplicate`, what was deleted here is `ignored`, the rest becomes entries with `source='bank'`. It stands under Past imports and can be undone. Payee default items attach the entry to an item (inventory.md).
5. Connection status and `last_sync_at` are updated; errors are stored on the connection and shown in the admin console (never credentials).

## Adding a provider

Implement `IIntegrationProvider` (`Id`, `FetchAsync`), register it in `Program.cs`, and add a way for users to create the connection (consent flow in the API). Planned providers:

- **Bank sync (PSD2):** via an open-banking aggregator; check which ones accept new sign-ups when building it. Consent expires (usually 90–180 days) → status `expired`, user is asked to renew.
- **Exchange rates:** daily ECB reference rates for multi-currency totals.

## Barcode lookup (job `barcode.lookup`)

`BarcodeLookupJob` fetches public product data from Open Food Facts into `app.barcode_cache` (found or not found). Only the barcode is sent. Server errors retry through the job queue; duplicates exit early when the cache already has the code.

## Receipt reading (job `receipt.scan`)

- `ReceiptScanJob` loads the uploaded image, calls the first registered `IReceiptReader`, and stores the result for the user to review. It never applies a scan; the user does (inventory.md).
- `AzureReceiptReader`: Azure AI Document Intelligence, `prebuilt-receipt` model, REST API `2024-11-30` (submit, then poll `Operation-Location`). Registered only when `Receipts:Azure:Endpoint` is set; key in `Receipts:Azure:Key`. Use an EU region.
- Without a reader the scan fails with "Receipt reading is not configured on this server".
- Privacy: the image goes to the OCR provider. Phase 2 encryption would need client-side OCR or explicit per-scan consent (security-privacy.md).
- Another server-side provider is one class implementing `IReceiptReader`.
- Users can instead run a local agent on their own computer; those scans never reach the worker (receipt-agent.md).

## Classification

Order: user's explicit choice → payee default category → rules → model. `entry_details.classified_by` records which. In phase 2 (encrypted details) classification moves to the client.

## Webhooks

Provider webhooks will hit an API endpoint that verifies the signature and only enqueues a job; all work happens in the worker.
