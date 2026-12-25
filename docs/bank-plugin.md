# Bank connection (plugin)
Summary: Reads people's bank accounts through Enable Banking (PSD2) and enters what the bank has booked. The keys are in a container of their own that cTrack asks and that can't ask cTrack. Each real account is bound to one account here.
Code: src/Ctrack.BankPlugin/, src/Ctrack.Core/BankPlugin.cs, src/Ctrack.Api/BankEndpoints.cs, src/Ctrack.Worker/BankConnection.cs, db/migrations/0041_bank_connection.sql, web/src/pages/BankConnection.tsx, web/src/bank.tsx, deploy/bank-plugin.test.sh
Related: integrations.md, security-privacy.md, planned.md, decisions/0010-plugins-as-containers.md
Last updated: 2026-12-25

## What a person does

Settings › Bank connection: *Set it up* makes a key; download the certificate; at enablebanking.com add a Production application with that certificate and the redirect address shown; *Activate by linking accounts* there; paste the application ID. Then *Bank* › choose the bank, approve it there, and choose which account here each one belongs to.

Everybody has a key and an Enable Banking account of their own. Its free mode ("restricted production") is for one's own accounts only, so a hosted, paid cTrack would need a contract with them.

## Where the key is, and what opens it

- The RSA key (4096 bits) is made inside the plugin. **No address of the plugin gives it out**, only the certificate. It signs a token of five minutes per request.
- One file per person ("box") in the volume `bankkeys`, readable for the plugin's user only: key, application ID, sessions, account fingerprints. AES-256-GCM, a new key per write (HKDF-SHA256, 32 random bytes of salt), bound to the file's name.
- **Two parts open it:** the server's bank key, a file (`/opt/ctrack/secrets/bank.key`) mounted into this container alone; and the person's part, 32 random bytes in `app.bank_boxes`.

| Somebody has | Gets |
|---|---|
| the database, or a backup of it | nothing: no key and no box is in it |
| the volume, or `bank.key`, or both | nothing: the person's part is missing |
| the API or the worker taken over | can have accounts read while they are in it, but not take a key away |
| the plugin taken over | the keys of those whose accounts are read meanwhile |
| root on the server, or a snapshot of the whole disk | everything. A provider's snapshot holds all three parts: treat it like the server |

- What a stolen key could do: read. The program has no code for payments and asks for balances and transactions only.
- The container: no database password, no network shared with Postgres, console or Caddy, a way to the internet of its own, read-only file system, no capabilities, no swap, no memory dumps. It talks to `api.enablebanking.com` only, without redirects.
- Neither the key nor the boxes are in any backup, on purpose. After a restore people set the connection up again; entries aren't doubled, because their references are in the database.
- Removing the connection, *Reset my data* and *Delete account* take the person's part away first, so the box is noise at once, then end the approvals at the bank and delete the file.
- Logs hold a status and Enable Banking's error code, never their text, which can name people.

After a break-in: `rm /opt/ctrack/secrets/bank.key && bash ensure-settings.sh && docker compose up -d --force-recreate bank-plugin`. All boxes are noise then; everybody deletes their application at Enable Banking and sets it up again.

## The approval

`POST /auth` returns the address of the approval; only Enable Banking's own hosts are accepted. The `state` is random, kept in the box for 30 minutes and works once: nobody can make somebody else take a foreign bank account. The page takes the code out of the address at once.

## The binding

- `integration_connections` with `bank_ref`, the service's fingerprint of the account (`identification_hash`), which stays the same when access is renewed. One real account per account here and the other way round (unique indexes): with a joint account at the bank only one of two people binds it, the other sees the entries through sharing. `app.bank_bound()` tells everybody on the account that a bank feeds it, not which.
- Same currency; not loans; only where the person may add entries.
- The bank's booked balance is kept beside the account. A difference is shown, never repaired silently: *Take the bank's balance* moves the opening balance (`app.match_bank_balance`, owner only). When binding, the person can ask for that once, after the first payments are in.
- One can still enter by hand in a bound account, such as a receipt before the bank has booked it. The import recognises it by day and amount (import-export.md).

## Reading

- Twice a day (`BankSchedule`), because many banks answer about four times a day when nobody is there; *Read now* at most every two hours. Right after binding, because the whole history is open for about an hour only.
- From two weeks before the last time; known lines are left out by their reference. Only booked lines. Without a reference of the bank's, a hash of what the line says is its name.
- `expired`, `gone`, `application`: waits for the person. `busy`: six hours. Anything else: three hours. The day the approval ends is in the calendar.
- `import_staging` keeps references only; the contents are removed once entered.

## The plugin's interface

`GET /health` (`contract: 1`), `POST /v1/boxes`, and under `/v1/boxes/{id}/`: `status`, `application`, `banks`, `start`, `finish`, `read`, `forget`, `delete`. Everything is a POST with the person's part in the body. Refusals are `{"error": "<fixed word>"}`. Another bank service would be another container with the same interface.

To do without it, delete the service `bank-plugin` from `docker-compose.yml`. Everything else works.
