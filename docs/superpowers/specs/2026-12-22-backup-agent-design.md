# Backups and the backup agent
Status: proposed, waiting for the owner's approval
Date: 2026-12-22

## Why
The server makes no backups today. The owner wants copies at home (NAS, share, folder) without a further provider, managed from the admin console, next to the existing option of cloud storage (`deploy/backup.sh` with rclone). Documents (#75) can only be switched on when a working backup includes them.

Three things that are not the same:
- **Export** (done): one user's own data, readable, for that user.
- **Backup**: the whole system, encrypted, for restoring the server.
- **Snapshot** (Vultr): the whole machine, same provider.

## How it works

1. **The server makes the backup.** A new small service, `backup`, does on schedule what `backup.sh` does by cron: dumps both databases, adds document files later, compresses, and encrypts with a public key (`age`). The result and its checksum go into a folder on the server. Only the last few are kept there.
2. **The backup agent fetches it.** `ctrack-backup` runs on a computer or NAS at home. It asks the server for new backups over HTTPS, downloads them (continuing after an interruption), checks the checksum, stores them under a temporary name first, and then deletes its own old copies according to the retention.
3. **The admin console manages it.** A Backups page: schedule, how many to keep on the server and at the agents, a "Back up now" button, the paired agents with last success, size and free space, and the cloud target if used. A warning shows when the newest confirmed copy outside the server is older than the chosen number of days.

The agent only makes outgoing connections. Nothing at home needs an open port.

## Keys

- The agent creates the key pair when it is paired. The server gets only the public half, so neither a stolen server nor a stolen NAS can read a backup.
- The private half is shown once as a recovery key to print or keep in a password manager. **Without it no backup can be restored, by anyone.** Pairing finishes only after typing part of it back.
- The agent keeps no copy, unless "test restores" is switched on (below).

## Where copies can go

| Target | How |
|---|---|
| Folder or external disk | path on that computer |
| Windows share or NAS (SMB) | `\\nas\backup` with a user name and password, stored on that computer only, protected by the operating system |
| NAS itself | the Linux version, also as a container image for Synology and QNAP |

The target is chosen **on the computer, not in the admin console**; the console shows it. Otherwise someone who takes over the server could make the agent write anywhere on a home network. Schedule and retention come from the console, with a floor in the agent: it always keeps at least the last 3 good copies, whatever the server says, so a taken-over server can't empty the archive.

## Access and safety

- Pairing with a one-time code from the admin console, like the receipt agent. The token can list and download encrypted backups and report status; nothing else. It can be revoked.
- The download endpoints are on the public address, because home connections change their address. They serve only encrypted files, are rate limited and audited.
- The service that dumps the databases is not reachable from the internet and shares only the folder of encrypted files with the API.
- `ctrack_admin` gets rights on the new backup tables only (settings, agents, runs), no financial tables. Logs hold names, sizes and times of backups, no content.

## Restoring

- `ctrack-backup restore <file>` decrypts with the recovery key on the owner's computer and writes the dumps and the files; loading them follows operations.md.
- CI tests the whole way with made-up data: back up, download, decrypt, restore into an empty database, compare.
- Optional monthly test at the agent: decrypt and check that the archive is complete. It needs the private key on that computer, so it is off by default.

## Approaches

- **A. Agent fetches from the server (proposed).** No open port at home, no server credentials for the NAS, the archive can't be changed from the server.
- **B. Server pushes to the home share.** Needs a way into the home network and its password on the server.
- **C. Only cloud storage (exists).** Good and stays possible; another provider and account.

## Steps

1. Server: `backup` service, tables, admin page, and the restore test. Usable at once with the cloud target.
2. Agent: `ctrack-backup` for Windows and Linux with folder and share targets, installed as a service. It reuses the receipt agent's code for pairing, service, lock and status.
3. Container image for NAS devices.

The receipt agent's desktop app can show the backup agent later; the two stay separate programs, because the receipt agent reads untrusted photos and must not be near the backups.

## Open for the owner

- Defaults: nightly at 03:00; 7 on the server; at the agent 30 daily and 12 monthly; warning after 3 days.
- Which target comes first: a folder or share from a Windows PC, or a NAS (which model).
