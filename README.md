# ctrack

Self-hosted budget tracking for one person or a household: general ledger, real and virtual accounts, debit and credit cards, categories, budgets, cost splitting, and per-entry privacy when accounts are shared.

- **Backend:** .NET 10 (API, admin console, worker, migrator)
- **Database:** PostgreSQL with row-level security
- **Sign-in:** Google and Microsoft Entra for users; local accounts with an authenticator for admins
- **Hosting:** Docker Compose on a single small VM, Caddy for TLS

Start with [docs/README.md](docs/README.md).

## Develop

```
dotnet build ctrack.slnx
export CTRACK_TEST_PG="Host=localhost;Username=postgres;Password=postgres;Database=postgres"
dotnet test ctrack.slnx
```

## Licence

MIT, see [LICENSE](LICENSE). The receipt agent bundles also contain llama.cpp (MIT) and the Qwen3-VL model under its own licence (see `licenses/` in each bundle).
