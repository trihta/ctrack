# Data model
Summary: Ledger of entries per account, with an entry split into a row everyone on the account sees (amount, date, author) and a details row that row-level security can hide. Money is integer minor units.
Code: db/migrations/0001_core.sql, db/migrations/0003_ops.sql, db/migrations/0004_inventory.sql, 0005_receipt_scanning.sql, 0006_communities.sql, 0007_receipt_agents.sql, 0008_agent_status.sql, 0009_review_fixes.sql, 0010_planned_costs.sql, 0013_community_ownership.sql, 0014_defaults_currencies.sql, 0015_purchase_lists.sql, 0016_projects.sql, 0017_project_links.sql, 0011_user_defaults.sql, 0012_location_types.sql
Related: security-privacy.md, integrations.md
Last updated: 2026-12-22

## Tables (schema `app`)

- `users`, `user_identities`: a person, and their logins (provider + stable subject). One person can have Google and Entra identities.
- `accounts`: `kind` real or virtual (envelope inside a real account via `parent_id`), `type` checking/savings/cash/credit/investment/loan, `opening_minor`, `default_visibility` for new entries. `archived` is shown as *inactive*: the entries stay and can be corrected, a trigger (`keep_inactive`, 0048) refuses new ones, and `GET /api/accounts` leaves it out unless `?archived=true` asks for those. Its owner sets it; not while a plugin feeds the account or a loan is still owed. Only an account that was never used can be deleted.
- `account_members`: who shares an account and their role: owner, manager, contributor, viewer. The creator becomes owner by trigger.
- `cards`: debit or credit, linked to an account. A credit card posts to its own credit account; paying it off is a transfer.
- `categories`, `payees`: personal (`shared_account_id` null) or shared with one account's members. Payees carry a default category (first step of auto-classification).
- `entries`: kind expense/income/transfer, `occurred_on`, `amount_minor`, `currency`, `visibility`, `source` (manual/bank/receipt/import) and `source_ref` (unique per account and source, used to de-duplicate imports).
  - Held by triggers (0018): an entry has its account's currency, a transfer between currencies carries what arrived in `to_amount_minor` (0021; null within one currency), and an account with entries keeps its currency.
  - The app chooses the id of a new entry, so sending it again after a lost connection finds the first one (`POST /api/entries`).
- `currencies`: ISO 4217 codes in use plus cryptocurrencies (`type`), the anchor for exchange rates (`exchange_rates`, exchange-rates.md). Amounts are always stored in hundredths; cryptocurrencies are inactive because they need 8 decimals. Accounts and default settings refer to it.
- Projects (`projects`, `project_sections`, `project_lines`, `project_offers`, `project_entries`, views `project_line_figures`, `project_figures`): projects.md.
- Imports (`imports`, `import_rows`, `bank_refs`, `import_memory`): import-export.md.
- Documents (`documents`, `document_versions`, `document_links`, `file_settings`): documents.md.
- Loans (`loan_terms`, `loan_rates`, `loan_payments`): loans.md.
- Saved views of Analytics (`analytics_views`): analytics.md.
- Cost centres (`cost_centres`, `cost_centre_entries`): cost-centres.md. They hold no money.
- Forecasts (`forecasts`, `forecast_accounts`, `forecast_rows`): forecasts.md. `categories.monthly_budget_minor` is only read to start one.
- `system_settings`: one row of defaults for everyone, changed by the admin, readable by every user (so never a secret). `user_preferences` holds each user's own; null there follows the system.
- `entry_details`: card, category, payee, note, tags, `classified_by` (user/rule/model). Hidden by RLS when the viewer may not see details.
- `entry_viewers`: for `visibility = 'custom'`, who else sees details.
- `entry_splits`: each person's share of an entry, and when it was settled.
- `jobs`, `integration_connections`, `import_staging`, `audit_log`: see integrations.md and security-privacy.md.
- `owner_id` may be empty on accounts and shared records: then the community in `community_id` owns them (check `*_has_home`, 0013).
- Communities (`communities`, `community_members`, `community_invites`; `community_id` on accounts and shared records): see sharing.md.
- Receipt agents (`ocr_agents`, `ocr_agent_pairings`, `user_preferences`, which also holds the user's defaults and formats; `agent_id`, `lease_until`, `claimed_at` on `receipt_scans`; `settings`, `settings_version`, `status`, `last_heartbeat_at` on `ocr_agents`): see receipt-agent.md.
- Inventory (`items`, `entry_item_links`, `products`, `stock_batches`, `stock_movements`, `receipts`, `receipt_lines`, `product_aliases`, `recurring_costs`, `shopping_lists`, `shopping_items`, `locations`, `location_types`, `barcode_cache`, `receipt_scans`): see inventory.md. `payees.default_item_id` attaches a payee's entries to an item.

## Money

- Always `bigint` minor units (cents). Never floats. At most 1,000,000,000,000.00 (checks `*_minor_limit`, 0026; rows from before are not checked), so that sums always fit.
- Balances now, net worth, the current month's cash flow, what an asset costs and what a project has spent count entries up to today (`occurred_on <= current_date`). The ledger shows entries dated ahead, marked, and its month-end balance contains them; `/api/accounts` gives `laterMinor`, the balance after them, only when there are some.
- `entries.refund` (income only, 0026): money that came back. The account's balance treats it as income; cash flow and forecasts take it off the spending of its category. It is on the entry, not in its details, so that everyone on the account gets the same totals; who sees it already sees that it is income, and how much.
- A loan's opening balance is negative: what is owed. The form asks "Outstanding amount" and stores it so.
- Balance = `opening_minor` + income − expenses − transfers out + transfers in (`coalesce(to_amount_minor, amount_minor)`). Virtual envelopes are separate accounts, so the sum over all accounts is net worth with no double counting.
- Stock quantities are `numeric(12,3)` in the product's unit; price comparison converts g/ml to kg/l (`app.base_factor`).
- Each account has one currency. Totals across currencies are converted when they are shown, never stored: exchange-rates.md.

## Days

`current_date` is the person's day: the app sends its time zone (`X-Time-Zone`), `TimeZoneMiddleware` accepts it when PostgreSQL knows it, and `Db.AsUserAsync` sets it for the transaction. In C# use `Sql.TodayAsync`, never `UtcNow`, for "today". Without the header (agents, downloads) it is UTC.

## Encryption-ready columns

`enc_*` columns and `key_version` exist now and are unused. In phase 2 the plaintext columns become null and the encrypted ones carry the data; `amount_minor` may be null when `enc_amount` is set (a check constraint requires one of them). See security-privacy.md.

## Rules

- New schema = new numbered file in `db/migrations/`. Never edit a shipped one.
- Every new table needs RLS enabled and policies in the same migration, plus explicit grants per role.
