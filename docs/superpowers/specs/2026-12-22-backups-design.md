# Backups
Status: approved by the owner on 2026-12-22 (chat)
Date: 2026-12-22

Two backups, one program. A user saves their own data to their own computer; the server's administrator saves the whole system.

## Decisions

- One command-line program, `ctrack-backup`, for Windows and Linux. It is paired with a one-time code like the receipt agent, can run as a service, and only makes outgoing connections.
- Folder, schedule and retention are set in cTrack: Settings › Backups for a user, the admin console for the system. The program reads them with every heartbeat.
- The target is a folder path. Shares work where the operating system offers them as a path the program's account can open.
- Always a full copy. No increments, no deduplication: the data is small, and a full file can be restored alone.
- Order: a user's own backup, the system's backup, then documents (#75, #25), then forecasts.

## What limits a server that was taken over

The folder comes from the server, so the program does not trust it blindly:
- It writes only into a folder of its own, `cTrack backups`, inside the chosen one, and only files with its own naming pattern.
- It deletes only files with that pattern in that folder, and always keeps the newest 3 good copies, whatever the settings say.
- A new copy counts, and older ones are deleted, only after its size and checksum were verified.

## A user's own backup

- Content: the export (tables, JSON, receipt photos) plus `restore/`: every row as stored, with its ids. A test fails when a new table is in neither the backup nor the list of exceptions.
- It is built as the user, so row-level security decides what is in it. Not encrypted: it is the user's own data on their own computer; the page says so.
- The token can fetch its owner's backup and report the result. It ends when the user disconnects the computer or the account is disabled.
- cTrack warns when the newest copy is older than the schedule plus two days.

## The system's backup

- Both databases, later the document files, encrypted on the server with a public key.
- The public key is set in the server's `.env`, not by the program or the console: otherwise whoever gets into the console could pair a program with a key of their own and read everyone's data.
- The download serves encrypted files only. `ctrack_admin` gets rights on the backup tables, none on financial ones.
- CI restores a made-up backup into an empty database.

## Restoring

- System: from the start, with the recovery key.
- User, everything: later, from `restore/`.
- User, single items (a project, an account with its entries, a document): to be decided. It needs matching the item's categories, contacts and accounts with those that exist now.
