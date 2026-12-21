# 0006 Inventory: assets and products as separate models, stock as purchase batches
Date: 2026-12-21 · Status: accepted

Context: Users want assets with attached costs (apartment: electricity, insurance, cleaning) and consumables/food with stock, expiry and price tracking, without turning data entry into a chore.
Options: one generic "item" table for everything; or separate models for things you keep (assets) and things you use up (products with stock).
Decision: `items` for assets (value, nesting, attached costs) and `products` + `stock_batches` + `stock_movements` for consumables. One batch per purchase gives expiry, first-in-first-out and real prices. Stock tracking is optional per product (`track_mode`); receipts feed prices and stock automatically through learned aliases. Inventory logic lives in SQL functions under row-level security.
Consequences: Private purchases stay out of shared stock by construction (batch visibility follows its entry). Reports are SQL functions the tests can call directly. Phase 2 encryption must move these reports to the client.
