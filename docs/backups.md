# Backups
Summary: A user's own backup: a program on their computer fetches a full copy of their data on a schedule set in Settings › Backups. The server's own backup is in operations.md.
Code: db/migrations/0018_user_backups.sql, src/Ctrack.Api/BackupEndpoints.cs, src/Ctrack.Api/ExportEndpoints.cs, web/src/pages/Backups.tsx
Related: security-privacy.md, operations.md, receipt-agent.md
Last updated: 2026-12-22

## Data

- `backup_agents`: one row per paired computer with folder, schedule (day, week, month; time in the computer's own time), retention (newest copies, at least 3, and one per month for some months) and the last heartbeat. The token is stored as a hash and can't be read by the app's role.
- `backup_agent_pairings`: one-time codes, valid 15 minutes.
- `backup_runs`: the last 200 results per computer: size and copies kept, or one of five fixed errors. No free text, so nothing private can end up there.

## The program's side

All under `/agent/backup`, with the token `ctrb_…`:

| Call | Does |
|---|---|
| `POST /pair` | code for a token |
| `POST /heartbeat` | status in, settings out, including the time of "Back up now" |
| `GET /download` | the owner's ZIP, SHA-256 in `X-Content-SHA256`; 10 per hour |
| `POST /runs` | the result |

Revoking the computer or disabling the account ends all of them at once.

## What a copy holds

The export (CSV per list, `data.json`, receipt photos) and `restore/<table>.jsonl`: the rows as stored, with their ids, taken in one repeatable-read transaction as the owner. `ExportEndpoints.Raw` lists the tables; a new table with users' data belongs there or on the test's list of exceptions. Left out: sign-in identities, bank connections, other people's memberships, paired programs.

Loading a copy back into cTrack is not possible yet.
