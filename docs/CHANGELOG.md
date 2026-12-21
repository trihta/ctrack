# Changelog

## Unreleased
- Receipt scanning: upload a photo, the worker reads it (Azure AI Document Intelligence), review and correct, then apply to create the entry, receipt lines and stock. OCR-tolerant matching of store names and lines. Payee endpoints.
- HTTP-level tests for the API and the admin console login (including the authenticator step).
- Inventory: assets with attached and recurring costs, value and total cost of ownership; consumables and food with stock batches, expiry, opening, waste; receipts with learned line matching; shared shopping list with cheapest-store hints; barcode lookup; price, store, food-spending and personal inflation reports; net worth including assets.
- Initial skeleton: API with Google/Entra sign-in, admin console with local accounts and authenticator, worker with job queue and integration pipeline, migrator, PostgreSQL schema with row-level security and encryption-ready columns, Docker Compose stack, CI and release workflows, docs.
