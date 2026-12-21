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


---

# Follow-up review — post-remediation

**Review date:** 2026-12-21  
**Reviewed commit:** `25dfafa8b3532b6ec427c668ae72461a803ae636`  
**Scope:** Re-reviewed the F-01 to F-04 remediation and the affected authentication, RLS, session, receipt-upload and retention paths. This is a static follow-up review, not a penetration test.

## Result

The four original findings are **closed in the code reviewed**:

| Original finding | Follow-up result | Verification |
|---|---|---|
| F-01 — Unverified Entra email used for registration | **Fixed** | `SignInPolicy` trusts Google only with `email_verified=true`, and Entra only for configured trusted tenants. Registration requires a trusted allowlisted email when closed. `resolve_user` no longer links identities by email. |
| F-02 — Community viewer can attach an account | **Fixed** | `accounts_update` now requires community role owner, admin or member, matching the insert policy. |
| F-03 — Disabled user keeps an active session | **Fixed with documented 30-second cache window** | `ActiveUserMiddleware` checks active status on signed-in requests; agent authentication also checks owner status. |
| F-04 — Receipt scans lack deletion and retention | **Fixed, with a quota-hardening gap below** | Uploader deletion, applied-photo purge, old-scan deletion, storage quota and upload-specific rate limiting are present. |

## New finding

### F-05 — Low: Concurrent receipt uploads can exceed the configured per-user storage quota

**Files:**  
- `src/Ctrack.Api/ReceiptScanEndpoints.cs:97-114`
- `src/Ctrack.Core/Db.cs:11-27`
- `src/Ctrack.Api/Program.cs:35-47`

The upload handler calculates the user's current stored image size, checks whether the new file fits, and then inserts it in the same transaction. However, the transaction uses PostgreSQL's default isolation level (READ COMMITTED), and the quota check does not lock a per-user quota row or otherwise serialize concurrent uploads.

If several uploads from the same user run concurrently, they can all read the same pre-upload total, all pass the check, and all insert. For example, with a 200 MB quota and an empty account, 30 concurrent 10 MB uploads could theoretically store up to 300 MB. The upload rate limiter limits request frequency but does not make the quota check atomic.

**Impact:** The configured 200 MB limit is not a strict upper bound under concurrent requests. This is a resource-exhaustion/operational hardening issue, not an authentication bypass.

**Recommended fix:** Serialize quota checks per user (for example, acquire a transaction-scoped PostgreSQL advisory lock keyed by the authenticated user before calculating the total) or maintain an atomic per-user usage counter updated in the same transaction. Add a concurrent-upload regression test that proves the total cannot exceed the configured quota.

## Positive verification

- The new migration avoids a unique constraint on email, allowing separate provider identities without silently merging accounts.
- The email lookup used for account membership refuses ambiguous matches when multiple active verified accounts share an email.
- Community invitation matching now uses only verified email addresses.
- Receipt deletion is scoped by the uploader's RLS policy; another user receives no row to delete.
- Retention keeps the ledger receipt/entry while purging the applied scan image, and removes unapplied scans after the configured age.
- The receipt upload handler sniffs file signatures rather than trusting the supplied MIME type and enforces a 10 MB per-file limit.
- The follow-up CI run for `25dfafa` completed successfully: .NET build/tests, web build, end-to-end tests, deployment configuration validation and all four Docker image builds.

## Remaining design considerations (not new findings)

- Disabled-user checks are cached for 30 seconds; this is an explicit, bounded revocation delay.
- Sessions still have no absolute maximum lifetime while the user remains active; sliding expiry is documented.
- End-to-end encryption remains planned, not implemented. Financial data is server-readable at this stage.
- The receipt upload rate limiter and memory cache are process-local. The current Compose deployment has one API instance; if the API is scaled horizontally, use shared/distributed rate limiting and cache invalidation.

## Follow-up scope and limitations

I reviewed the current source for the four remediations and the directly affected paths, along with the latest CI result. I did not perform a live deployment scan, external identity-provider exercise, runtime penetration test, full dependency CVE assessment, or exhaustive manual review of every feature. No application source code was modified by this follow-up review.

## Remediation of F-05 (2026-12-21)

Fixed in the pull request that closes #35. The upload handler takes a transaction-scoped advisory lock per user (`pg_advisory_xact_lock` on a hash of the user id) before summing stored photos and inserting, so concurrent uploads by one user are serialised and can't all pass the check. Regression test `Concurrent_uploads_cannot_exceed_the_storage_quota` fires 20 uploads at once with room for 4 and asserts exactly 4 succeed and the stored total stays within the quota. `deployment.md` now states that the API must run as a single instance while the rate limiter and the disabled-user cache are in memory.


---

# Follow-up review 2 — quota remediation

**Review date:** 2026-12-21  
**Reviewed commit:** `05f1bdbfe9cdad065d6360331988297147b0e98c`  
**Scope:** Re-reviewed the F-05 fix at the current `main` HEAD, including the upload transaction, per-user quota calculation, advisory lock, regression test, deployment constraints, and CI run.

## Result: F-05 closed

The upload transaction now obtains a PostgreSQL transaction-scoped advisory lock before calculating the user's retained receipt-image total:

```sql
select pg_advisory_xact_lock(
  hashtextextended('receipt-quota:' || app.current_user_id()::text, 0)
)
```

The lock key is namespaced and derived from the authenticated database user id. It is held until the transaction commits or rolls back, so concurrent uploads by the same user serialize their quota check and insert. Different users do not intentionally contend for the same key, apart from the theoretical possibility of a 64-bit hash collision.

The regression test `Concurrent_uploads_cannot_exceed_the_storage_quota` starts 20 concurrent uploads with quota for four images, expects exactly four successful uploads and verifies the stored byte total remains within the configured limit.

**F-05 is closed based on the code and regression test.** This is a source-level verification; I did not independently run the test outside GitHub Actions.

## Current findings

| Finding | Current status |
|---|---|
| F-01 — Unverified Entra email trust | Fixed |
| F-02 — Community viewer account sharing | Fixed |
| F-03 — Disabled-user session revocation | Fixed, with documented 30-second cache window |
| F-04 — Receipt deletion and retention | Fixed |
| F-05 — Concurrent upload quota bypass | Fixed |

**No additional high- or medium-severity finding was confirmed in this focused follow-up.** This is not a claim that the entire application is vulnerability-free; the scope was the quota fix and the previously identified remediation paths, not a fresh exhaustive audit of every feature and dependency.

## Deployment and CI notes

- The CI workflow for `05f1bdb` (run #70) passed all jobs: .NET build/tests, web build, end-to-end tests, deployment configuration validation, and all four Docker image builds.
- The deployment documentation now explicitly requires a single API instance because the upload rate limiter and disabled-user cache remain process-local. Do not horizontally scale the API until those controls use shared infrastructure.
- The advisory-lock fix is database-coordinated and therefore protects the quota check across multiple API processes, but it does not make the other in-memory controls distributed.

## Remaining architectural limitations

- End-to-end encryption is still not implemented; financial data remains readable by the server/database trust boundary.
- The disabled-user cache creates a documented maximum 30-second delay before a disable action is observed by every API process.
- The review remains static. No live deployment penetration test, external IdP exercise, dependency vulnerability scan, or independent runtime test was performed.
