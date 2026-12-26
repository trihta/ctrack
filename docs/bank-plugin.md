# Bank (plugin)
Summary: Reads people's bank accounts through Enable Banking (PSD2) and enters what the bank has booked. Each person chooses where their key is: on their own computer (`ctrack-bank`), or in a container of its own on the server. Either way Talerino only asks. Everything that isn't about banks (sources, storage, the computer) is the same for every plugin: plugins.md.
Code: plugins/bank/, src/Ctrack.Banking/ (the plugin: keys, reading, its page; used by both), src/Ctrack.Plugin.Bank/ (on the server), src/Ctrack.BankAgent/ (on a computer), bank-agent/, deploy/bank-plugin.test.sh
Related: plugins.md, integrations.md, security-privacy.md
Last updated: 2026-12-25

## What a person does

Settings › Plugins: switch on *Bank* and choose where it runs. Then Finance › Bank: make the key (or pair the computer, which makes it there); download the certificate; at enablebanking.com add a Production application with that certificate and the redirect address shown; *Activate by linking accounts* there; enter the application ID. Then *Choose a bank*, approve it there, and choose which account here each one belongs to.

Everybody has a key and an Enable Banking account of their own. Its free mode ("restricted production") is for one's own accounts only, so a hosted, paid Talerino would need a contract with them.

## On the server: where the key is, and what opens it

- The RSA key (4096 bits) is made inside the plugin. **No answer of the plugin gives it out**, only the certificate. It signs a token of five minutes per request.
- One file per person ("box") in the volume `plugin-bank`, readable for the plugin's user only: key, application ID, sessions, account fingerprints. AES-256-GCM, a new key per write (HKDF-SHA256, 32 random bytes of salt), bound to the file's name.
- **Two parts open it:** the plugin's key, a file (`/opt/ctrack/secrets/plugin-bank.key`) mounted into this container alone; and the person's part, 32 random bytes in `app.plugin_boxes`.

| Somebody has | Gets |
|---|---|
| the database, or a backup of it | nothing: no key and no box is in it |
| the volume, or `plugin-bank.key`, or both | nothing: the person's part is missing |
| the API or the worker taken over | can have accounts read while they are in it, but not take a key away |
| the plugin taken over | the keys of those whose accounts are read meanwhile |
| root on the server, or a snapshot of the whole disk | everything. A provider's snapshot holds all three parts: treat it like the server |

- What a stolen key could do: read. The program has no code for payments and asks for balances and transactions only.
- The container: as every plugin (plugins.md), with a way to the internet of its own and no memory dumps. It talks to `api.enablebanking.com` only, without redirects.
- Neither the key nor the boxes are in any backup, on purpose. The person's part of the key is in the server's own (encrypted) backup and opens nothing alone. Payments that were entered are in backups like everything in the ledger, and so are those that wait for a decision. After a restore people set the bank up again; entries aren't doubled, because their references are in the database.
- *Remove my data*, *Reset my data* and *Delete account* take the person's part away first, so the box is noise at once, then end the approvals at the bank and delete the file. When the end of an approval can't be confirmed, *Remove my data* says so: it runs out by itself, or ends with the application at Enable Banking.
- Logs hold a status and Enable Banking's error code, never their text, which can name people.

After a break-in: `docker compose --profile plugins rm -sf plugin-bank && docker volume rm ctrack_plugin-bank && rm secrets/plugin-bank.key`, then `bash ensure-settings.sh && docker compose --profile plugins up -d plugin-bank`. All boxes are gone then; everybody deletes their application at Enable Banking, removes their data of the plugin and sets it up again.

## On one's own computer

For whoever wants that nobody else can get at the key, whoever runs the server included.

- `ctrack-bank pair <server> <code>` makes the key on that computer and pairs. **The server never has it**, nor a part of it. The program runs as the person, not as a service (a service is another account), and starts when they sign in.
- The key is in the person's profile, in the same sealed box as above. What opens it is encrypted for their Windows account (DPAPI); on Linux it is readable for their user only, so encrypt the disk. Whoever controls that computer as this person has the key: that is the limit.
- It is the same plugin as on the server, with its own box whatever a question says. It doesn't delete its key because it is asked to, and it sends people back only to `<its server>/p/bank/main`, so a server that was taken over can't have the code of an approval sent elsewhere.
- What a server that was taken over can do: have the accounts read while the computer is on, which gives it what Talerino shows anyway. Not take the key, not read by itself later, not pay.
- **Only the person deletes the key, on that computer** (`ctrack-bank forget`, which also ends the approvals). When the server says `disconnected`, because of *Remove my data* or because it was restored from an older backup, the program stops and keeps it; `ctrack-bank pair` with a new code goes on with the same key.
- Pairing that is interrupted leaves a key without a token; pairing again finishes it.

## The approval

`POST /auth` returns the address of the approval; only Enable Banking's own hosts are accepted. The `state` is random, kept in the box for 30 minutes and works once: nobody can make somebody else take a foreign bank account. The page takes the code out of the address at once.

A source's `ref` is the service's fingerprint of the account (`identification_hash`), which stays the same when access is renewed. The day the approval ends is in the calendar.

## Reading

- Right after binding, because the whole history is open for about an hour only; many banks then go back 90 days.
- Only booked lines. A line's name is the bank's reference with its direction and amount, because some banks give a payment and its fee one reference; without a reference, a hash of what the line says. A second equal line gets a number.
- Balances: `ITBD`, else `CLBD` with its `reference_date`. No other kind.
- `expired`: the approval ended. `gone`: the key or the application can't be used any more. `busy`: the bank's limit, usually four times a day.
