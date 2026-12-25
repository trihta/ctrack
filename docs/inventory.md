# Inventory
Summary: Assets (apartment, car, appliances) with attached costs, recurring costs and value over time; consumables and food as products with stock batches, expiry and waste; receipts with learned line matching; a shared shopping list; price and inflation reports.
Code: db/migrations/0004_inventory.sql, db/migrations/0005_receipt_scanning.sql, 0026_calculation_fixes.sql, 0028_assets_and_loans.sql, src/Ctrack.Api/InventoryEndpoints.cs, src/Ctrack.Api/ReceiptScanEndpoints.cs, src/Ctrack.Worker/BarcodeLookupJob.cs, src/Ctrack.Worker/ReceiptScanning.cs, src/Ctrack.Worker/ReceiptRetention.cs
Related: data-model.md, security-privacy.md, integrations.md
Last updated: 2026-12-23

## Scope (who sees it)

Every inventory record has an owner and, optionally, `shared_account_id` (that account's members) or `community_id` (a community, see sharing.md). Members with contributor/member rights or higher can edit shared records. Rules that go further are in security-privacy.md.

## Assets (`items`)

- Nest with `parent_id` (Apartment → Kitchen → Fridge). Costs roll up the tree.
- Purchase: `purchased_on`, `purchase_minor`, optional `purchase_entry_id`. Sale/disposal: `POST /api/items/{id}/sell` sets status, `sold_minor`, `sold_entry_id`; `/reactivate` takes it back. The page calls it *Retire* and shows retired assets only when asked. `DELETE /api/items/{id}` is for its owner or the admins of the community it belongs to: links to entries and its recurring costs go, the entries stay.
- Value (`app.asset_value`, the only function for it; `app.value_on` for a day), chosen by "Change in value":
  - `manual`: the value entered last (`current_value_minor` of `value_as_of`), else the price.
  - `linear`: evenly to `residual_minor` over `useful_life_months`. After an appraisal the end of use stays, and the rest is spread over the months left.
  - `yearly`: by `yearly_change` % a year from the price or the appraisal, by whole months.
  - `none`: no value (older assets). Sold/disposed = 0. Bought on a day still to come: its price, but not in net worth before that day.
- Cost per month = value lost per month + the other costs of the last 12 months divided by the months owned in them (a begun one counts). A gain is never set off; it is shown as gained since bought.
- Loans that paid for it: `loan_terms.item_id` (loans.md), or `loan_account_id` from before. The asset shows what is owed and what is one's own; net worth (`GET /api/networth`) = account balances (loans are negative) + asset values.
- Warranty end, serial number, location, notes.

## Attaching costs

- `entry_item_links (entry_id, item_id, share_minor)`: an expense attached to one or more items; `share_minor` null = the whole amount. Set with `PUT /api/entries/{id}/items`.
- Automatic: a payee's `default_item_id` attaches new entries from that payee (`app.auto_link_entry`, called by the API on entry creation and by the worker on import).
- An attached expense that is exactly the price typed on the asset, in its currency and within 31 days of the purchase, is taken for the purchase by itself (trigger, 0026). Its author can change that on the asset page (`PUT /api/items/{id}/purchase-entry`). It is kept on the link (`is_purchase`), so it is hidden together with the entry.
- What counts: the purchase entry doesn't count beside the typed price, nor the sale's entry beside the typed sale. Attached income lowers the costs. What is dated ahead counts from its day on, like in net worth. Within one asset and its parts an entry counts once, never with more than its amount. Of several contacts with the same name one is used.
- `app.item_costs(item)`: purchase, attached costs (all time and last 12 months), monthly average, sale, total cost of ownership, current value.
- `recurring_costs`: per item, product or on its own, every N days/weeks/months/years or once (`interval_unit` null), with expected amount. Also holds bills and loan instalments: see [planned.md](planned.md). `kind = 'replace'` is for things replaced on a schedule (water filter). `POST /api/recurring/{id}/done` attaches the paying entry to the item and moves `next_due`; with `dueOn`, the date the person saw, it is refused (409) when that instalment is done already.

## Products, stock and food

- `products`: name, brand, category, `is_food`, unit (`pcs`, `g`, `kg`, `ml`, `l`), `barcode`, default location, `keeps_opened_days`, `min_qty`, and `track_mode`:
  - `stock`: batches are counted at home;
  - `spending`: only prices and spending are tracked (from receipts), nothing is counted.
- `stock_batches`: one per purchase (quantity, price, store, best-before, opened date, location, link to entry and receipt line). Statuses: active, finished, discarded.
- Deleting an entry deletes the stock that came from it, with its movements (trigger, 0026): without the entry nothing would say who may see it.
- `stock_movements`: append-only history (purchase, use, discard with reason, adjust) with money value, used for usage rates and waste.
- Functions: `app.add_stock`, `app.consume(batch, qty, 'use'|'discard', reason)`, `app.open_batch` (moves best-before to today + keeps_opened_days), `app.product_on_hand`.
- Low stock: when `consume` leaves a `stock` product below `min_qty`, it adds a `low_stock` item to the shopping list (once).
- `POST /api/products/{id}/use` takes a quantity across packages, the open ones first, then what expires first, as used or thrown away; `toList` also puts the item on General unless it is on a list. The page shows one line for each tracked item, also at zero.
- `GET /api/stock/expiring?days=3` is the "use soon" list. `GET /api/reports/waste` totals discarded value and the top wasted products.

## Receipts

- `receipts` (one per entry; a second is refused) and `receipt_lines` (text, quantity, total, matched product).
- `app.ingest_receipt(entry, store, date, total, lines)`: matches each line through `product_aliases` (per store, case-insensitive), adds stock for `stock` products, ticks matching shopping items off, on shared lists also for a private purchase (sharing.md).
- Unmatched lines are matched once by the user (`POST /api/receipt-lines/{id}/match`), which learns the alias for that store: for everybody when all who see the item see the entry, otherwise for this person only (`learned_by`).
- **Packs**: a line counts pieces, an item can count grams. `pack_qty` on the line and the alias says how much of the item's unit one piece is; asked for when matching, starting from the size in the text (`app.pack_size`). Stock and prices use quantity times pack. Lines from before 0026 count as 1.
- **Discounts**: a line below zero right after an item is its discount (`discount_of`) and lowers its price, unless it is about a deposit or the whole receipt (words like "kavcija", "skupaj"). Lines of zero or less never become stock or a price. The receipt's total stays as it was.
- Lines can also be typed or sent as JSON (`POST /api/entries/{id}/receipt`).

## Receipt scanning

1. `POST /api/receipts/scans` (multipart `file`, optional `entryId`): JPEG, PNG, HEIF, TIFF or PDF up to 10 MB. The type is checked from the file's bytes. Stored in `app.receipt_scans`, private to the uploader; a `receipt.scan` job is queued.
2. `app.route_scan` sends it to the user's chosen reader: their local agent (receipt-agent.md) or the server worker's `IReceiptReader` (Azure AI Document Intelligence, see integrations.md). The reader stores `result`: store, date, total, currency, lines. Status `read` (or `failed` with the reason). The upload response says which (`reader`).
3. `GET /api/receipts/scans/{id}` (+ `/image`) shows it; `PUT /api/receipts/scans/{id}` corrects the result.
4. `POST /api/receipts/scans/{id}/apply` (`accountId`, optional `visibility`, `categoryId`, `cardId`) runs `app.apply_receipt_scan`: creates an expense with `source='receipt'` (or uses the scan's `entryId`), takes a known payee's name and default category when the store matches, attaches items by payee, then ingests the lines.

5. `POST /api/receipts/scans/{id}/retry`: a photo that could not be read goes to the reader the person has now.
6. `DELETE /api/receipts/scans/{id}`: the uploader deletes a scan (photo and read result); a receipt and entry already created from it stay.

Photo retention and limits (CODE_REVIEW.md F-04): the worker's `ReceiptRetention` service (every 6 hours, `app.purge_receipt_scans`) removes the photo of an applied scan after `Receipts:KeepAppliedPhotosDays` (default 30; the scan then has `imagePurgedAt`, `/image` answers 410) and deletes scans never applied after `Receipts:KeepUnappliedScansDays` (default 90). Uploads are limited per user to `Receipts:MaxStoredMegabytes` of kept photos (default 200, answer 413; the check holds a per-user advisory lock, so concurrent uploads can't overshoot it) and `Receipts:UploadsPerHour` (default 30, answer 429). Settings in `.env`: `RECEIPTS_*`.

Matching is tolerant of OCR: store names are normalised (`app.normalize_store`: "MERCATOR, D.D." = "Mercator") and lines match an alias exactly or by trigram similarity ≥ 0.5 with the same numbers in both (`app.match_alias`, pg_trgm: 1L is not 0,5L), so "MLEKO 3.5% 1L" finds the product learned as "MLEKO 3,5% 1L".

Purchase lists (`ShoppingEndpoints.cs`, 0015): `shopping_lists` are named lists, private, shared or owned by a community; a line (`shopping_items`) with a `list_id` always has its list's home, kept so by triggers. Lines without one are the built-in *General* list, where products below their minimum arrive. Ticked lines stay, crossed out, until deleted; on General they disappear after a week. `PUT /api/shopping/{id}` changes text, quantity, tick and list, and only what is sent, so two people with the list open don't undo each other's changes; `PUT /api/shopping/order` stores the order of the lines.

Payees: `GET/POST /api/payees`, `PUT /api/payees/{id}` set a payee's default category and default item.

## Barcodes

`POST /api/barcodes` (`{ code }`; not in the address, which ends up in logs) returns the user's products with that barcode and public data from `barcode_cache`. Unknown codes enqueue a `barcode.lookup` job; the worker queries Open Food Facts (only the barcode is sent). The first answer to a person is always `pending`, for 5 seconds; ask again.

## Shopping list

`shopping_items` with source `manual`, `low_stock` or `recurring`. `note` is free text that everyone who sees the line sees. After ticking a line of a tracked item the page offers to add it to stock; it never does so by itself, because a scanned receipt adds it too. `GET /api/shopping` adds the cheapest recent store and price per kg/l/piece for linked products.

## Reports

- `app.product_prices` (view): every observed price, from receipt lines and hand-added batches.
- `app.store_prices(since)`: latest price per base unit (kg, l, piece) per product and store. `GET /api/reports/stores`.
- `app.basket_index(base period, compare period)`: personal inflation, Laspeyres index weighted by base-period quantities. `GET /api/reports/basket?months=3` compares the last N months with the same months a year earlier.
- `GET /api/reports/food-spending?months=6`: receipt spending per food category per month.

## Not built yet

Notifications (expiry, low stock, recurring due), keeping a receipt photo with its entry beyond the retention period (documents, issue #25), consumption-rate forecasts ("coffee runs out in ~6 days"), unit conversion between products.
