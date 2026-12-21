# ctrack — Code and Security Review

**Review date:** 2026-12-21  
**Repository:** [trihta/ctrack](https://github.com/trihta/ctrack)  
**Branch:** `main`  
**Reviewed commit:** `f5a733d33ad62cb778857e29acc54dee7d568a38`  
**Review type:** Static application/security review. No application source files were changed.

## Executive summary

The project has a thoughtful security architecture for an early self-hosted finance application: separate database roles, PostgreSQL row-level security (RLS), split entry details for privacy, a separate admin identity database, CSRF protection for cookie-authenticated writes, and meaningful automated tests.

I found **one high-severity authentication issue** and **three medium-severity authorization/session/privacy issues** that should be addressed before treating the application as ready for sensitive household financial data.

| Severity | Count | Summary |
|---|---:|---|
| High | 1 | Entra sign-in allowlist trusts an unverified email claim |
| Medium | 3 | Community viewer can share an account; disabled sessions are not revoked; receipt images have no retention/deletion control |

This is a static review, not a penetration test. I did not access a live deployment, exercise a real Entra tenant, or run the application locally.

## Findings

### F-01 — High: Entra allowlist accepts an unverified email claim

**Files:**  
- `src/Ctrack.Api/SignIn.cs:72-90`
- `db/migrations/0002_security.sql:62-84`
- `deploy/.env.example:27-30`

The sign-in handler explicitly sets `emailVerified` to false for Entra, and its comment correctly says Entra's email claim is not verified. However, the closed-registration check still authorizes a first-time Entra identity when the supplied `email` or `preferred_username` matches `Auth:AllowedEmails`.

The database function avoids linking an unverified identity to an existing user by email, but it then creates a new user row with that email. This makes the email allowlist an unreliable authorization boundary for Entra. It can admit an identity based on a claim that the application itself does not trust; duplicate email rows can also make later verified-email linking ambiguous because `resolve_user` selects the earliest matching row.

The example deployment config also defaults Entra to `common` with an empty `ENTRA_ALLOWED_TENANT_IDS`. In that configuration, the issuer validator accepts identities from any Entra tenant.

**Recommended fix:**
1. Do not authorize Entra registration by email claim.
2. For Entra, authorize by a trusted tenant ID and, where appropriate, an explicit `tid + oid` allowlist or invitation bound to a verified identity.
3. If email allowlisting remains for Google, require Google's verified-email claim as it does today.
4. Add authentication tests proving that an Entra token with an allowlisted but unverified email cannot register, and that an untrusted tenant cannot sign in when tenant restriction is configured.

### F-02 — Medium: A community viewer can attach an account to that community

**File:** `db/migrations/0006_communities.sql:124-130`

The `accounts_insert` policy permits attaching an account to a community only when the current user has community role `owner`, `admin`, or `member`. The `accounts_update` policy is weaker: it only checks that `community_role(community_id)` is not null, which also accepts `viewer`.

An account owner/manager who is only a viewer in another community can therefore update an existing account to attach it to that community. The account's configured `community_role` then determines what the other community members can do with the account. This is inconsistent with the insert policy and with the stricter community-role check used for receipt-agent sharing.

**Recommended fix:** Make the update policy use the same explicit role allowlist as the insert policy, or define and document a deliberate owner-sharing exception consistently across both policies. Add an RLS integration test where a community viewer owns an account and attempts to attach it to that community; assert the intended result.

### F-03 — Medium: Disabling a user does not revoke an active session

**Files:**  
- `src/Ctrack.Api/Program.cs:20-27`
- `src/Ctrack.Api/SignIn.cs:63-90`
- `src/Ctrack.Admin/AdminData.cs:68-80`
- `docs/auth.md` (“Known gaps”)

The user status is checked during OIDC token validation, but normal authenticated API requests do not re-check it. The admin console can set a user to `disabled`, but an already-issued API cookie remains valid.

The cookie uses an eight-hour sliding expiration. Consequently, an actively used session can keep being renewed; this is not reliably limited to eight hours after the administrator disables the account.

**Recommended fix:** Add server-side session revocation or a per-request active-user/security-stamp check. Add an integration test that disables a user while their cookie is still valid and verifies that the next protected API request is rejected. Update `docs/auth.md` to describe the actual behavior until fixed.

### F-04 — Medium: Receipt scan images have no user deletion or retention path

**Files:**  
- `db/migrations/0005_receipt_scanning.sql` (the `app.receipt_scans.image` column and uploader policy)
- `src/Ctrack.Api/ReceiptScanEndpoints.cs` (scan upload/list/read/apply endpoints)
- `src/Ctrack.Api/Program.cs:35-41`

Receipt scans store the original photo/PDF as a database `bytea`. The API exposes upload, list, read, image retrieval, edit, and apply operations, but no delete operation. I found no scheduled cleanup/retention mechanism in the reviewed repository. Applying a scan changes its status but does not remove its original image.

The upload limit is 10 MB per file, while the global rate limiter allows up to 300 requests per minute per user/IP. There is no separate per-user storage quota or upload-specific rate limit. Besides retaining sensitive receipt data indefinitely, this creates an avoidable storage-exhaustion risk.

**Recommended fix:** Add uploader-authorized deletion and a documented retention policy (for example, automatically purge the original image after a configurable period once a scan is applied). Add per-user storage/volume limits and a stricter upload-specific rate limit. Consider separating image storage from the main PostgreSQL database if receipt volume grows.

## Security architecture observations

### Positive controls

- API, worker, migrator, and admin use separate database roles.
- Financial tables are protected by RLS; admin database grants intentionally exclude financial data.
- Entry details are separated from entry amounts to support amount-only privacy.
- The API cookie is HttpOnly, Secure, SameSite=Lax, and writes under `/api` require a custom CSRF header.
- The admin console has a separate identity database and requires authenticator-based MFA.
- PostgreSQL is on an internal Docker network and is not published to the host.
- The receipt agent uses a high-entropy bearer token stored as a SHA-256 hash; pairing codes are single-use and time-limited.
- The repository includes database privacy tests, HTTP attack tests, end-to-end tests, and an external passive security workflow.

### Important design limitation: no end-to-end encryption yet

The repository documentation correctly describes end-to-end encryption as phase 2. At the reviewed commit, financial values and entry details are still stored in plaintext in the server database. Database/server administrators and a compromise of the API/database trust boundary can therefore expose that information. The encryption-related columns in the schema should not be mistaken for implemented encryption.

Receipt OCR sent to the configured Azure Document Intelligence provider also leaves the self-hosted server; the local receipt-agent option avoids that provider transfer when configured and used correctly.

### CI status at review time

The CI run for the reviewed `main` commit (`f5a733d`, run #53) completed successfully:
- .NET build and tests
- Web build
- PostgreSQL-backed end-to-end/Playwright tests
- Docker Compose and Caddy configuration validation
- Docker image builds

This confirms the existing suite passes; it does not disprove the findings above. The live external security workflow depends on the repository's `CTRACK_DOMAIN` variable and was not independently run as part of this review.

## Recommended remediation order

1. **Fix F-01 first.** Authentication/registration must not trust an unverified Entra email.
2. Fix F-02 and add an RLS regression test for community viewers.
3. Fix F-03 so admin disablement actually revokes existing sessions.
4. Implement F-04 retention/deletion and upload quotas before accumulating real receipt data.

## Scope and limitations

Reviewed the current `main` tree at the commit listed above, focusing on authentication, authorization/RLS migrations, API endpoints, admin/session handling, receipt processing/agents, deployment configuration, workflows, and the existing tests. This review did not include a live-server scan, external identity-provider configuration review, runtime fuzzing, dependency CVE analysis, or a full manual review of every UI interaction. No application code was modified.

## Remediation (2026-12-21)

All four findings are fixed in migration `0009_review_fixes.sql` and the API, worker and web changes of the pull request that closes #30, #31, #32 and #33, with regression tests in `tests/Ctrack.Tests/ReviewFixTests.cs` and the CI attack suite.

| Finding | Fix |
|---|---|
| F-01 | Emails are trusted only when the provider vouches for them: Google `email_verified`, Entra only for trusted tenants (the configured tenant id and `AllowedTenantIds`). Closed registration needs a trusted, allowlisted email. Accounts are never linked by email any more (`resolve_user`), which also closes the takeover path through duplicate rows. Email invitations (`my_email`) and adding people by email (`find_user_by_email`, which refuses to choose between two accounts) use trusted emails only. The Entra issuer check compares the tenant id exactly. Existing Google users were marked verified. |
| F-02 | `accounts_update` requires community role owner, admin or member, like `accounts_insert`. |
| F-03 | `ActiveUserMiddleware` checks `app.session_user_active` on every signed-in request (cached 30 s per user), answers 401 and removes the cookie. `agent_authenticate` requires an active owner. |
| F-04 | `DELETE /api/receipts/scans/{id}` for the uploader. The worker purges photos of applied scans after 30 days and deletes unapplied scans after 90 (configurable). Per-user storage quota (200 MB, 413) and upload rate limit (30 per hour, 429). |
