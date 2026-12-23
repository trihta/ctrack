# cTrack security and code review — 2026-12-23

**Reviewed ref:** `main` at `82b49f846d9a5a0e0a7ad2ad4b8097a1bf681761`  
**Review type:** targeted static code review; no application code was changed.

## Executive summary

The project has moved forward materially since the 2026-12-22 review. Several earlier findings have been addressed, the database and application test coverage has expanded, and the repository now includes a separate Docker gate and encrypted server-backup workflow.

I found no new critical authentication or row-level-security bypass in the paths examined. I did find two loan-handling defects that can affect financial correctness, one of which can silently omit unpaid interest from the ledger and repayment plan. That is the most important issue in this review.

This is not a full line-by-line audit or a live penetration test. The review concentrated on the new and security-sensitive changes described below.

## Findings

### F-14 — Medium: a payment smaller than the scheduled interest can silently close an instalment

**Location**
- `db/migrations/0028_assets_and_loans.sql`, `app.loan_pay`, approximately lines 407–425.
- `src/Ctrack.Api/LoanEndpoints.cs`, `POST /api/loans/{id}/pay`, approximately lines 149–157.
- Current loan tests: `tests/Ctrack.Tests/LoanTests.cs`, payment scenarios around lines 101–110.

**What happens**

The SQL function calculates the interest to record as:

```sql
v_interest := least(coalesce(p_interest, s.r_interest), p_amount);
```

If the scheduled interest is greater than the amount supplied, the function silently reduces the interest to the amount paid. When the whole amount is consumed by interest, no principal-transfer entry is created, but a `loan_payments` row is still inserted. That due date is then excluded by `app.loan_dues`.

For example, if the scheduled interest is 25,000 minor units and the caller records a payment of 10,000 with no explicit interest override:
- only 10,000 is recorded as interest;
- no principal is paid;
- the due date is marked as paid;
- the remaining 15,000 of interest is neither carried forward nor added to the loan balance.

The next plan is calculated from the unchanged principal balance, so the omitted interest disappears from the loan's history and projected total cost.

The endpoint's `Paid` validation checks that the amount is positive and within the configured maximum; it does not reject an amount below the scheduled interest. The current tests cover normal payments and currency conversion, but not this underpayment case.

**Recommendation**

Do not mark an instalment as paid when the payment does not cover its interest. Either reject the payment with a clear validation response, or explicitly model partial interest and carry the unpaid amount forward. Add regression tests that assert both persisted ledger entries and the resulting loan plan.

### F-15 — Low: cross-currency extra repayment can fail with an unhandled database error when the account-side amount is omitted

**Location**
- `src/Ctrack.Api/LoanEndpoints.cs`, `POST /api/loans/{id}/repay`, approximately lines 171–180 and validation at 208–212.
- `db/migrations/0028_assets_and_loans.sql`, `app.loan_repay` and `app.loan_transfer`, approximately lines 369–379 and 460–475.

**What happens**

The API's shared `Paid` validator allows `LeftMinor` to be null. That is valid when the paying account and loan use the same currency.

For an extra repayment, `app.loan_repay` passes that nullable value to `app.loan_transfer` without first checking whether the two accounts have different currencies. `loan_transfer` uses `p_left` as the source-account amount for a cross-currency transfer. If it is null, the insert attempts to write a null `amount_minor`.

The regular instalment function `app.loan_pay` explicitly checks for a missing `p_left` when currencies differ; `app.loan_repay` does not. The resulting not-null violation is not among the SQL errors translated by `Endpoints.Guard`, so this path can return HTTP 500 instead of a useful validation response.

**Recommendation**

Apply the same currency-aware validation to extra repayments: require a positive `LeftMinor` when the paying account currency differs from the loan currency. Add tests for both missing and supplied account-side amounts.

### F-13 — Low / residual hardening: share-target service worker still relies on Referer when deciding whether to accept a POST

**Location**
- `web/public/sw.js`, approximately lines 14–28.
- `web/src/shared.ts`, shelf retrieval and cleanup.

**What improved**

The current implementation now rejects a cross-origin referrer when one is present and caps accepted files at 10 MB each and 60 MB per request. This is better than the previous implementation.

**Residual concern**

The check is conditional on `e.request.referrer` being non-empty. The handler does not also validate the `Origin` header or Fetch Metadata such as `Sec-Fetch-Site`. The shelf is cleaned when the app retrieves it; there is no independent aggregate cap across repeated submissions.

I have not demonstrated a reliable cross-origin path that reaches this service-worker handler, so this is a hardening gap rather than a confirmed exploit.

**Recommendation**

Validate `Origin` and/or `Sec-Fetch-Site` where available, while preserving the legitimate operating-system share-target flow. Add a browser test for a cross-site POST with a suppressed referrer, and consider a persistent shelf quota or expiry cleanup.

## Previous findings: current status

| Previous finding | Status on current `main` | Evidence checked |
|---|---|---|
| F-09 — public pull requests could use a self-hosted runner if a private variable was set | **Resolved** | CI and agent workflows now specify GitHub-hosted runners; the old `CTRACK_RUNNER` override is absent from the inspected workflows. |
| F-10 — receipt-agent HTTP URL check accepted hostnames beginning with `localhost` | **Resolved** | `ServerAddress.Problem` parses the URI and requires the exact host `localhost` for HTTP. HTTPS remains allowed for normal server addresses. |
| F-11 — llama.cpp runtime fetched from a moving `latest` release | **Resolved** | `agent/bundle.json` pins release `b13605` and per-platform SHA-256 values; `agent/fetch-runtime.sh` verifies the downloaded asset. |
| F-12 — ImageSharp advisory suppressions were being used while its licensing decision was pending | **Resolved in current dependency set** | ImageSharp is no longer in `Directory.Packages.props`; no active `NuGetAuditSuppress` entry remains in `Directory.Build.props`. |
| F-13 — share-target storage had no request-size limits or origin check | **Partially addressed** | Per-file and per-request caps and a Referer check have been added; the residual concern is described above. |

The earlier review's correction concerning the bootstrap SSH key remains unchanged: the allegation that a generated private key was persisted in the bootstrap log was not substantiated.

## Positive changes verified

- The latest main CI run completed successfully, including .NET restore/audit, build, automated tests, Playwright end-to-end tests, deployment configuration checks, and the Ubuntu bootstrap matrix.
- The receipt-reading workflow completed successfully for its benchmark variants.
- The new loan tests cover amortisation schedules, interest calculations, normal payments, concurrent attempts to pay the same instalment, currency conversion, rate changes, extra repayments, and account permissions.
- The Docker gate is a separate service. The inspected Compose topology keeps it off the API and worker networks, publishes no host port for it, drops Linux capabilities, and mounts the Docker socket only into that gate.
- The server backup implementation encrypts database dumps and document files with age. A real restore test script is present and restores into a fresh PostgreSQL instance.

**CI qualification:** In the inspected push run, the `system-backup` and `docker-gate` jobs were skipped by their workflow conditions. Their test scripts exist, but those two integration tests were not executed by that particular push run. The successful push run should not be read as proof that those two jobs ran.

## Overall assessment

The security foundations and engineering discipline are improving. The separation of the Docker gate, encrypted backup path, pinned runtime download, and expanded tests are meaningful improvements.

The main remaining product risk is still financial correctness. The new loan feature is sophisticated enough that edge cases around partial payments, rate changes, rounding, early repayment, and cross-currency flows need explicit tests. F-14 is a concrete example of why HTTP success and a green test suite are not enough: a ledger can be internally consistent while still omitting an amount that should have been recorded.

I would fix F-14 before encouraging users to rely on the loan feature for real financial records. F-15 should be fixed alongside it. Keep prioritising ledger invariants and recovery tests over adding more features.

## Scope and limitations

Reviewed current-main source and database changes in the authentication and request pipeline, loan and inventory endpoints, document storage, backup endpoints and backup service, Docker gate, PostgreSQL migrations, deployment Compose/Caddy configuration, CI workflows, and relevant automated tests.

This was a targeted static review, not:
- a complete line-by-line audit of every file;
- a live penetration test of a deployed instance;
- a test of the production server, its secrets, GitHub environment protection, or private Actions settings;
- a full scan of all Git history, tags, deleted branches, or Actions logs for exposed credentials.

The latest open pull requests (#102, #103, and #104 at the time of review) are not part of this assessment; they have not been merged into the reviewed `main` commit.
