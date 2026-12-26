# Backups
Summary: One program on someone's computer fetches full copies on a schedule: a user's own data (Settings › Agent - Backup) or the whole server, encrypted (admin console › Backups). The older cron script backup.sh is in operations.md.
Code: db/migrations/0019_backups.sql, src/Ctrack.BackupAgent, src/Ctrack.AgentBase, src/Ctrack.Api/BackupEndpoints.cs, src/Ctrack.Migrator/SystemBackup.cs, src/Ctrack.Admin/Pages/Backups.cshtml, deploy/system-backup.test.sh, src/Ctrack.Api/ExportEndpoints.cs, web/src/pages/Backups.tsx
Related: security-privacy.md, operations.md, receipt-agent.md
Last updated: 2026-12-23

## Data

- `backup_agents`: one row per paired computer with folder, schedule (day, week, month; time in the computer's own time), retention (newest copies, at least 3, and one per month for some months) and the last heartbeat. The token is stored as a hash and can't be read by the app's role.
- `backup_agent_pairings`: one-time codes, valid 15 minutes.
- `backup_runs`: the last 200 results per computer: size and copies kept, or one of six fixed errors. No free text, so nothing private can end up there.

## The program (`ctrack-backup`)

`src/Ctrack.BackupAgent`, one file for Windows and Linux, with `src/Ctrack.AgentBase` in common with the receipt agent (service, one running copy per folder, log). Setup for people: `backup-agent/README.txt`. It has no window: folder and schedule are set in Talerino.

- It asks for the settings every minute. A copy is due when none was made since the latest planned time, so one that was missed while the computer was off is made up for, or when someone pressed "Back up now". After a failure it tries again in 15 minutes, then less and less often, at least every 6 hours.
- A copy is written under another name, its size and SHA-256 are checked, and only then it gets its own: `ctrack-data-<mark>-<time>.zip` or `ctrack-server-…tar`. The mark is this program's, so several can share a folder.
- **Not trusting the server blindly:** it writes only into "Talerino backups" (or "cTrack backups", if that is there from before the app was renamed) inside the chosen folder, never makes the chosen folder itself (a missing one is usually a drive that isn't connected), refuses a link in its place, deletes only files with its own mark, and decides itself what is always kept: the newest three, one for each of the past seven days and for each of the past three months. So a flood of worthless copies can't push out the good ones. A copy must also look like one: a ZIP with the data, or a tar with encrypted parts.
- **Folders on other computers** (`\\nas\backup`) are opened only after `ctrack-backup allow-share` on this computer, because opening one signs the computer in there.
- Pairing again starts a new mark: copies of the earlier pairing stay until someone deletes them.
- When the server refuses the token it asks again every hour, so a disabled account that is enabled again gets its backups back.
- **As a service** it may write only to the folder it was installed with, held by the operating system. After choosing another one in Talerino, `service allow <folder>` is needed once on the computer. On Windows the service's account can't reach network shares.
- The log and `state.json` never hold anything from a copy.

Tested by `BackupAgentTests` (also on Windows) and by `tests/backup-service/service-test.sh`, which installs the published program as a real service on Windows and Linux.

## The program's API

All under `/agent/backup`, with the token `ctrb_…`:

| Call | Does |
|---|---|
| `POST /pair` | code for a token |
| `POST /heartbeat` | status in, settings out, including the time of "Back up now" |
| `POST /prepare` | `ready`, `waiting` or `failed`; the server's copy takes a while, a user's is always ready |
| `GET /download` | the owner's ZIP or the server's encrypted copy, SHA-256 in `X-Content-SHA256`; 10 per hour |
| `POST /runs` | the result |

A program that is too old gets 426 from all but `/runs`, with a text that says which build to get (versions.md). Its heartbeat is written down first, so the page can say it.

Revoking the computer or disabling the account ends all of them at once. A revoked one stays in the list until its owner deletes it (`DELETE /api/backups/{id}`, 0030), which removes its history but no copy on the computer.

## What a copy holds

The export (CSV per list, `data.json`, receipt photos, every version of the documents in `documents/`, also of those in the bin) and `restore/<table>.jsonl`: the rows as stored, with their ids, taken in one repeatable-read transaction as the owner. "Own" includes what one's communities own, because such records have no other owner; details that a member keeps private stay hidden, and so does the bank's reference of other people's entries. `ExportEndpoints.Raw` lists the tables; a new table with users' data belongs there or on the test's list of exceptions. Left out: sign-in identities, bank connections, other people's memberships, paired programs.

A document the server can't read is listed in `documents/MISSING.txt`, told on the page and in `X-Missing-Files`; the program then keeps its older copies. The server's copy says it the same way (from 0027; the first published program, 0.1.0-rc1, doesn't know the header yet and tidies as usual).

`manifest.json` says which server made the copy and which one it needs (versions.md).

Loading a copy back into Talerino is not possible yet.

## The server's backup

1. Make a recovery key on your own computer: `age-keygen -o ctrack-backup-key.txt` (package `age`). Keep the file in a password manager; without it no backup can be opened, by anyone.
2. Put its public half (`age1…`) into `BACKUP_AGE_RECIPIENT` in `/opt/ctrack/.env`, then `docker compose up -d`. Skip this if the first-boot script asked for it already.
3. In the admin console, open Backups, get a pairing code, pair the program, then set folder and schedule.

**How it is made.** The program asks (`/prepare`), which adds a row to `system_backups`. The `backup` service, the migrator's image with the argument `backup`, dumps `ctrack` and `ctrack_admin` and encrypts each in the same pipe, puts both into `<id>.tar` on a volume of its own, and keeps the newest only. The API reads that volume and serves the finished file.

**Who can do what.** The backup service is the only one with the superuser's password (a role that may only read would do; it can't be made by a migration); it has no port and no internet. The API can't make or open a copy. The admin console can pair a program and start a backup, but gets encrypted data only: the key is in `.env`, not in the database, so nobody can swap it from the console. `ctrack_admin` sees the rows without an owner, never users' own backups.

**Documents** are a third part, `files.tar.age`. Inside they are encrypted once more, as they lie on the disk: their keys are in the dump, and the key to those, the server's `CTRACK_FILES_KEY`, is the fourth part, `files.key.age`. The keys for signing in are the fifth, `signin.keys.age`. So whoever has a copy and the recovery key can open everything; without the recovery key nobody can open anything. A copy that lacks files the database knows says so in the console (`system_backups.missing_files`) and doesn't switch on uploads.

**The manifest** is the last part, `manifest.json.age`: format, the server's build, the state of the database (versions.md).

**Restore.** `tar -xf <copy>.tar`, then for each part `age -d -i ctrack-backup-key.txt ctrack.dump.age > ctrack.dump`, and on as in operations.md, Real restore. CI does this with made-up data for every pull request (`deploy/system-backup.test.sh`).
