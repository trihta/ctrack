# Admin console
Summary: A separate ASP.NET Core app with its own database of admin accounts (password + required authenticator), published only on a VPN address. It manages users and watches service health; it cannot read finances.
Code: src/Ctrack.Admin/
Related: security-privacy.md, deployment.md
Last updated: 2026-12-21

## Separation

- Own process, port and cookie (`ctrack_admin`), no shared code paths with user sign-in.
- Admin accounts live in the `ctrack_admin` database, owned by `ctrack_admin_identity`.
- Reads the user database as `ctrack_admin`: user directory columns, `status` updates, job and integration health, audit log.
- Compose binds it to `ADMIN_BIND:8081` (the VPN interface). Caddy never routes to it.

## Admin accounts

- Created only on the server: `docker compose run --rm admin create-admin <name>`. It asks for a password (min 14 chars), shows an authenticator secret, and only keeps the account if a valid code is entered.
- Sign-in: password, then authenticator code. Pages require the `amr=mfa` claim, so a password alone never gets in.
- Lockout after 5 failures for 15 minutes; 30-minute sliding session.

## What admins can do today

Overview page: database reachability, job counts, integration status by provider, user list with enable/disable (audited).

## Planned

- Passkeys for admin sign-in (ASP.NET Core Identity in .NET 10 supports them).
- Audit log viewer, backup status, job retry/cancel, integration provider settings.
