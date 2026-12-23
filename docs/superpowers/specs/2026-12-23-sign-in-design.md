# Signing in: methods managed in the console, and local accounts

Agreed with the owner on 2026-12-23. Goal: local accounts beside Google and Microsoft, every method switched on and set up in the admin console, room for more methods later. Not goals now: passkeys (second step, but nothing may stand in their way), sending e-mail, SAML, LDAP.

## Rules that must hold

1. **The console can never get into somebody's account**, because it must never see finances. It can't set or reset a password, switch off a second factor, connect a method to a person, or see hashes, secrets or recovery codes. This also holds for somebody who has taken over the console: a method they add or change must not let them sign in as an existing person.
   - An identity is bound to who vouches for it: for OpenID Connect to the issuer, not to the method's name. Changing the issuer makes a new method; people connected to the old one are not connected to the new one.
   - The address (e-mail) from an added method is never trusted, so it opens no allowlist and no invitation by e-mail.
2. **Accounts are never joined by e-mail address.** A person connects another method to their account only while signed in to it, after signing in again just before (within 5 minutes), and can't remove the last way in.
3. The last working method can't be switched off. A switch-off keeps the settings and doesn't delete anyone's identity.
4. Nobody can register by themselves with a password. Whether Google and the others may create accounts stays as it is (open, or the list of addresses), now set in the console too.

## Methods

A list in code of kinds (`google`, `entra`, `oidc`, `local`), each with its fields (name, label, help, secret or not, check) and how it signs in. The console's page and the sign-in page are made from that list, so a new kind is one more class and no new page. Stored in one table: kind, name shown, order, on/off, settings without secrets, secrets sealed. The secrets are sealed with a key from `.env` that `deploy/ensure-settings.sh` makes; the console can write a secret, never read one. What is in `.env` today keeps working and shows in the console as "from the server's settings" until it is saved there.

A change takes effect without a restart, within a minute at most. "Test" checks what can be checked without a person (the address answers, the issuer matches, client id and secret are accepted where the protocol allows it) and says plainly what it couldn't check. No request to addresses inside the server's network.

## Local accounts

- E-mail address as the name to sign in with, unique among local accounts; it is not proof of owning that address.
- **Password**: Argon2id with its own salt per password, parameters stored with the hash and raised at the next sign-in when they change; before that an HMAC with a key from `.env` (made by `ensure-settings.sh`, with a number so that it can be replaced). Memory chosen for a server with 1 GB, and a limit on how many are calculated at once, so that signing in can't take the server down. 12 to 128 characters, no rules about kinds of characters, no forced change; refused when on a list of common passwords that comes with cTrack (nothing is asked on the internet), or when it contains the person's name, address or "ctrack".
- **Second factor**: time-based codes (RFC 6238), one step of tolerance, a code works once; the secret sealed. 10 recovery codes, stored as hashes, each once, shown once, can be made anew. Off, optional or required, set in the console; when required, people without one set it up at the next sign-in before anything else.
- **Guessing**: a growing delay per account and per network address, never a lock that somebody else can cause for good; the person can always come in with a second method. The same answer and about the same time whether the account exists, the password is wrong or the account is disabled. The number of codes tried is limited too.
- **Invitation**: made in the console (or by the server's command) for an address and name. A link with 256 random bits, stored as a hash, valid 7 days, once; the secret is in the part after `#`, so it doesn't reach logs. The person chooses the password. It can't be made for an address that already has a local account. The console sees only whether it was used.
- **Password forgotten**: a recovery code plus a new password; or sign in with another connected method and set a new one; or, as the last way, a command on the server itself (`docker compose run --rm ...`), which gives a one-time link. The person sees at the next sign-in that this was done. The sign-in page says all this in plain words.
- Changing password, second factor or connected methods asks for the password (or signing in) again, ends all other sessions, and is in the audit log without details.

## Sessions

Sessions become rows (hash of a random id, user, method, made, last used, short description of the device; no full IP address), so that a person sees where they are signed in and ends one or all. 8 hours of not using it as today, 30 days at most. Cookies as today; a new session id at every sign-in. Signing out ends the session on the server.

## What people see

- Sign-in page: a button per method in the set order; the fields for a local account under them or alone. Autofill works (`autocomplete`), pasting allowed, show password.
- Profile: "How I sign in" (connected methods, connect, disconnect), password, second factor, "Where I am signed in".
- Console: page **Sign-in**: methods as cards with state and a switch; the fields only when switched on; the address to register at the provider (callback) ready to copy; a short guide per kind; who may join; invitations.

## Tests that must exist

Every rule in the first part as a test from the attacker's side: the console's database role can't read or write hashes, factors, identities, sessions; changing or adding a method doesn't open an existing account; same e-mail through two methods stays two accounts; connecting needs a fresh sign-in and can't be done by a link somebody sends (CSRF, login CSRF, mix-up of two providers, state and nonce); last method can't go; codes and links once, expired, tried in parallel; timing and answers equal; delays; parallel hashing limited; sessions ended on the server; sealed secrets not in logs, exports, backups' readable parts or error texts; people who sign in with Google and Entra today go on without noticing.
