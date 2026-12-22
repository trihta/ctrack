# Changelog

## Unreleased
- CI costs: one run per pull request (newer pushes cancel older runs), bootstrap tests only when the script changes, agent bundles for Linux and Windows only (no macOS), optional self-hosted runner through the `CTRACK_RUNNER` variable.
- Receipt agent 0.2.0: settings from the app, status and metrics (0.1.0 predates them, so the app showed it offline and ignored settings); no crash on exit; reconnects after any error and restarts a stopped local model; shows connection changes; daily log files (14 kept) without receipt contents; starts even when the server is unreachable.
- Security: the Content-Security-Policy no longer allows inline styles; end-to-end tests run under the production policy (read from the Caddyfile) and fail on any violation.
- Fix: a refused or failed Google/Microsoft sign-in returns to the sign-in page with the reason (e.g. "Registration is closed") instead of an HTTP 500, and is logged. Live check no longer mistakes the web app's fallback page for a federation document.
- Admin console without a VPN: HTTPS on port 8443 through Caddy, only for allowlisted public IPs (`CTRACK_ADMIN_ALLOW`); `finish-setup.sh` offers it; the live check verifies other IPs are dropped.
- First-boot script: WireGuard to your own router (e.g. MikroTik) as an alternative to Tailscale for the admin VPN; finish-setup writes the tunnel and prints the router command.
- Security (dependency review F-06 to F-08): Microsoft .NET 10 packages 10.0.16 (and the indirect Microsoft.Bcl.Cryptography), SDK 10.0.405; builds fail on known moderate+ advisories, direct and transitive, with reviewed exceptions that expire; npm audit in CI; base images pulled fresh on every build; SBOM and provenance on release images. ImageSharp stays at 3.1.11 until 2027-01-31 under a documented exception (patched versions need a Six Labors licence key); meanwhile the receipt agent refuses decompression-bomb photos and caps decoder memory.
- Vultr first-boot script (`deploy/bootstrap/vultr-user-data.sh`): hardening, Docker, Tailscale and a generated `.env` on first boot, plus an interactive `finish-setup.sh` for sign-in secrets, VPN, backups and the GitHub deploy key. Tested in CI on a fresh Ubuntu 24.04 machine.
- Fix (follow-up review F-05): concurrent receipt uploads can no longer exceed the per-user storage quota.
- Security fixes from the code review (CODE_REVIEW.md): emails count only when the provider vouches for them (Google verified, trusted Entra tenants) and accounts are never linked by email (closes an account-takeover path); community viewers can no longer share accounts with the community; disabled users are refused on every request and their agents stop; receipt scans can be deleted, photos are removed 30 days after applying and unused scans after 90 days, with a per-user storage quota and an upload rate limit.
- Fix: the web server now forwards the receipt agent API (`/agent/…`) to the API; before, agents could not pair or fetch work on a deployed server. Found by the attack suite.
- Fix: text with a NUL character (and numbers or dates out of range) now gets a 400 answer instead of a server error. Found by the attack suite.
- Security testing: an attack suite in CI tries to reach other people's data (by id, through every read endpoint, via roles, CSRF, agent tokens, hostile input and uploads); a live check of the real server after every release and weekly (certificate, HTTPS, headers, public endpoints, open ports, OWASP ZAP), reporting failures as a GitHub issue.
- Let's Encrypt pinned as the certificate authority, with a switch to its staging CA for first installs; CI validates the Caddyfile and the compose file.
- Docs: installation guide rewritten in depth; new guides for TLS and DNS, server hardening, and an operations runbook (monitoring, rollback, Postgres upgrades, restores, rotating secrets, incidents).
- Web app (React): dashboard, ledger, accounts and sharing, categories, inventory, pantry, shopping list, receipt scanning and review, communities, receipt agents. Built and deployed by the release workflow; Playwright end-to-end tests in CI.
- Receipt agents: settings managed in the app and pulled by the agent (poll interval, image size, threads, context size, pause); heartbeat with status; online state and metrics (queue, read/failed, average time) shown to users.
- Development-only email sign-in for local work and end-to-end tests.
- API: categories, recent entries, cash-flow report, sign-in providers.
- Communities (households): invitations by email, roles, accounts and shared records shared with a community.
- Local receipt agent: all-in-one bundle (agent, llama.cpp, Qwen3-VL-2B) that reads receipts on the user's own computer; pairing, per-user choice, sharing with a community, revocation.
- Sign-in keys persist across redeploys; Entra `organizations` tenants supported.
- Docs: installation guide, administration guide, sharing, receipt agent.
- Receipt scanning: upload a photo, the worker reads it (Azure AI Document Intelligence), review and correct, then apply to create the entry, receipt lines and stock. OCR-tolerant matching of store names and lines. Payee endpoints.
- HTTP-level tests for the API and the admin console login (including the authenticator step).
- Inventory: assets with attached and recurring costs, value and total cost of ownership; consumables and food with stock batches, expiry, opening, waste; receipts with learned line matching; shared shopping list with cheapest-store hints; barcode lookup; price, store, food-spending and personal inflation reports; net worth including assets.
- Initial skeleton: API with Google/Entra sign-in, admin console with local accounts and authenticator, worker with job queue and integration pipeline, migrator, PostgreSQL schema with row-level security and encryption-ready columns, Docker Compose stack, CI and release workflows, docs.
