# ctrack

The app is called **Talerino** wherever a person sees it; `ctrack` stays the technical name (repository, commands, containers, database).

Self-hosted household management platform: .NET 10 services + PostgreSQL with row-level security.

- Read `docs/README.md` first, then only the topic files your task touches (use the `project-docs` skill in `.claude/skills/`).
- Always read `docs/security-privacy.md` for anything involving permissions, sharing, admin, encryption or user data.
- Build: `dotnet build ctrack.slnx`. Test: set `CTRACK_TEST_PG` to a Postgres superuser connection string, then `dotnet test ctrack.slnx`.
- Schema changes are new files in `db/migrations/`; never edit a shipped migration. Every new table needs RLS, policies, grants and a privacy test.
- Changing what the server and an agent say to each other, or how backups are made: follow the checklist in `docs/versions.md`. Never type a version number.
- Never give `ctrack_admin` a grant on financial tables. Never log notes, payees or amounts.
- Update the affected doc in the same commit as the code.
- Any change to a screen follows `docs/design.md`; `npm run build` in `web/` checks part of it.
