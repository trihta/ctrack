# Testing
Summary: xUnit tests; the important ones run against a real PostgreSQL to prove the privacy rules. CI provides the database; locally set CTRACK_TEST_PG.
Code: tests/Ctrack.Tests/
Related: security-privacy.md
Last updated: 2026-12-21

## Running

```
export CTRACK_TEST_PG="Host=localhost;Username=postgres;Password=postgres;Database=postgres"
dotnet test ctrack.slnx
```
Each test creates a fresh database with the production roles and all migrations. Without `CTRACK_TEST_PG` the database tests return early (they always run in CI).

## What must be tested

- Every RLS rule that protects user data, from the side of the person who must *not* see it.
- That `ctrack_admin` cannot read any financial table (extend the list when adding tables).
- Ledger maths (balances, transfers, splits) as they are added.
- Inventory: private purchases out of shared stock, cost links hidden with entry details, shopping list and receipt matching, report functions (`InventoryTests.cs`).
- Import de-duplication when providers are added.
