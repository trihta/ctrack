# Security review — 2026-12-22

## Scope and method

- Repository: `trihta/ctrack`
- Reviewed ref: `main`
- Reviewed commit: `eb107e2459905a5d9f68f2b7a1e967d309c51bd2`
- Review type: read-only static security review.
- Areas inspected: API authentication and middleware, PostgreSQL schema/RLS and security-definer functions, community/account sharing, receipt uploads, agent protocol, admin console, worker, browser/service-worker code, Docker/deployment configuration, GitHub Actions, dependencies, and security documentation.
- No application, configuration, workflow, migration, or existing review file was modified.
- No live deployment penetration test or end-to-end attack execution was performed. GitHub Actions was inspected, but the latest CI run was still in progress at review time.
- This is not a full Git-object/history secret scan. No claim is made that every historical commit is free of secrets.

## Findings

### F-09 — High, conditional: public pull requests may execute on a self-hosted runner

**Evidence**

- `.github/workflows/ci.yml:44` routes Linux jobs to `vars.CTRACK_RUNNER` when configured.
- `.github/workflows/release.yml:16` uses the same variable for the image-build and deploy jobs.
- `.github/workflows/agent.yml:38` passes the variable into its build matrix.
- `docs/deployment.md:53` explicitly warns not to use a self-hosted runner once the repository is public.
- The repository is currently public.

**Impact**

If `CTRACK_RUNNER` is set to a self-hosted runner label, untrusted code from public fork pull requests can execute on that runner through pull-request workflows. A malicious pull request can modify application code, tests, package scripts, or build inputs that CI executes. On a self-hosted machine this can expose runner files, network access, persistent credentials, and other workloads reachable from the host.

**Confidence / condition**

The workflow-level risk is confirmed. Whether the repository variable is currently set, and whether a self-hosted runner is actually selected, could not be verified through the available GitHub read access. Treat this as an immediate configuration check.

**Recommendation**

- Verify that `CTRACK_RUNNER` is unset, or does not resolve to a self-hosted runner, for all public pull-request workflows.
- Prefer GitHub-hosted runners for every workflow that executes code from a pull request.
- If a self-hosted runner is needed for trusted release work, isolate it from PR workflows and use a separate protected workflow/job with narrowly scoped permissions and no persistent access to production credentials.
- Do not rely on the documentation warning as the control; enforce the separation in workflow conditions.

### F-10 — Medium: receipt-agent pairing accepts non-loopback HTTP hosts beginning with “localhost”

**Evidence**

- `src/Ctrack.ReceiptAgent/Program.cs:43` permits any server URL whose string starts with `http://localhost`.

**Impact**

The prefix check also accepts hosts such as `http://localhost.attacker.example`. The agent then sends the pairing code to that URL over plaintext HTTP. If a user is tricked into pairing against such a URL, the recipient can obtain the one-time pairing code and may redeem it against the real cTrack server to pair an attacker-controlled agent to the user's account.

**Recommendation**

Parse the value as a `Uri`. Permit HTTP only when `Uri.IsLoopback` is true and the scheme/host/port are valid for local development. Require HTTPS for every non-loopback host. Add tests for `localhost.attacker.example`, `localhost.evil`, IPv4/IPv6 loopback, and normal HTTPS URLs.

### F-11 — Medium: llama.cpp release binary is downloaded from “latest” without a pinned digest

**Evidence**

- `agent/bundle.json:4` sets the llama.cpp release to `latest`.
- `.github/workflows/agent.yml` resolves a recent matching release asset and downloads it, but unlike the model files in `agent/bundle.json`, the binary asset is not checked against a pinned SHA-256 digest or verified signature.

**Impact**

The agent bundle incorporates and executes a third-party native binary. A compromised upstream release, repository release account, or asset replacement could put malicious code into the published cTrack agent. The agent runs on the user's computer, processes receipt images, and has access to its local configuration and agent token.

**Recommendation**

Pin an exact llama.cpp release and asset name. Verify the downloaded binary using a checksum obtained through a trusted, authenticated release process (preferably a signed checksum/attestation). Fail the build if the expected digest or signature does not match. Keep the model checksum verification already present.

### F-12 — Medium, accepted/temporary risk: ImageSharp 3.1.11 is retained with multiple NuGet advisories suppressed

**Evidence**

- `Directory.Packages.props:18` pins `SixLabors.ImageSharp` to `3.1.11`.
- `Directory.Build.props:16-25` suppresses six GitHub advisories for this dependency, with an expiry of 2027-01-31.
- The comments explain that patched versions require a licensing decision and that ImageSharp is used by the receipt agent.

**Impact**

The receipt agent processes user-supplied images. Keeping an image-decoding library with known advisories increases exposure to malformed or malicious image files. The audit suppressions intentionally allow the build to pass; they do not remediate the vulnerabilities.

**Recommendation**

Keep the exception time-limited and tracked in issue #39. Before expiry, either upgrade to a supported patched version after resolving the licensing requirements, or replace ImageSharp with a suitable maintained alternative. Preserve image dimension, pixel-count, and decoder-memory limits, and add malicious-image regression tests. Recheck the current advisory severity and affected-version ranges before deciding whether the exception can safely remain.

### F-13 — Low: service-worker share target accepts cross-site POSTs and has no per-file size limit

**Evidence**

- `web/public/sw.js:10-15` handles every POST to `/share`, parses its multipart body, and stores up to 20 files in the browser Cache API.
- The handler does not check the request's `Origin` or Fetch Metadata headers and does not impose a file-size limit.

**Impact**

A third-party site can potentially submit a cross-site HTML form to the same-origin `/share` endpoint. The service worker can store attacker-supplied files on the user's device, consuming browser storage and potentially causing unwanted files to be picked up by the app's share-import flow. This does not by itself expose the user's existing cached files or bypass API authorization.

**Recommendation**

Accept only same-origin share-target requests (validate `Origin` when present and reject cross-site Fetch Metadata), require the expected multipart content type, and impose reasonable per-file and aggregate size limits before writing to Cache API storage.

## Product assurance priority: financial correctness

This is not a security finding, but it is a major product-readiness concern and deserves at least as much attention as the security findings. A finance application must be boringly reliable: users need to be able to trust the balances and totals it displays. A dashboard showing an incorrect balance is materially worse than a missing convenience feature.

Before expanding feature count further, the project should build extensive automated coverage around financial integrity, including:

- Transfers and reversals, including ensuring both sides remain consistent.
- Editing and deleting historical transactions, with correct downstream balance and aggregate recalculation.
- Concurrent writes, including simultaneous updates that affect the same account or budget.
- Currency handling, conversion rules, decimal precision, and rounding.
- Recurring transaction generation, duplicate prevention, and schedule boundaries.
- Budget calculations across periods, categories, transfers, refunds, and edited transactions.
- Import idempotency, so retries or duplicate imports cannot silently create duplicate financial records.
- Database recovery and consistency after interrupted transactions, worker crashes, restarts, or partial failures.

These tests should verify persisted ledger state and derived balances/totals—not only HTTP status codes or UI output. Include property/invariant tests where practical (for example, transfer symmetry and balance reconciliation), plus integration tests against PostgreSQL for transaction and concurrency behavior. Test interrupted operations and recovery paths deliberately.

**Recommendation:** prioritize financial integrity and reconciliation tests ahead of adding more user-facing features. Treat every balance, total, and budget figure as a correctness claim that must be supported by tested database behavior.

## Previously reviewed items and corrections

- The earlier authentication/email-trust, account/community role, disabled-user session, receipt-retention, and receipt-quota fixes were found in the current code paths inspected.
- The dependency audit is now present in CI. The Microsoft .NET package family previously flagged in the dependency review is pinned to patched 10.0.16 packages in the current package file.
- ImageSharp remains an explicit, time-limited accepted risk; see F-12.
- **Correction to the earlier review:** the claim that the generated deployment SSH private key is written to `/var/log/ctrack-bootstrap.log` is not supported by the current script. The outer bootstrap script redirects its own output to that log, but the key is generated and printed later by the separately executed `/opt/ctrack/finish-setup.sh`. I did not confirm that the private key is persisted in the bootstrap log. This is not reported as a finding.

## Secret exposure assessment

No obvious live API key, password, database credential, OAuth client secret, access token, or private SSH key was identified in the current source/configuration files inspected. Example configuration values are placeholders or blank. This is not proof that no secret exists in the complete Git history, tags, deleted branches, Actions logs, artifacts, or GitHub secret-scanning alerts. Those require a dedicated full-history secret scan and access to the relevant GitHub security settings.

## Overall assessment

The most urgent action is to verify the `CTRACK_RUNNER` repository variable immediately because the repository is public. F-10 should be fixed before distributing the receipt agent broadly. F-11 and F-12 are supply-chain/dependency risks that should be resolved through pinned, verifiable dependencies. F-13 is a lower-severity browser-side abuse case.

Separately, financial correctness is the central product-quality risk. The project should demonstrate that transaction mutations, transfers, imports, recurring entries, budgets, concurrency, and recovery all preserve ledger invariants and produce reconciled balances before it is treated as dependable for real-world financial data.

This review is static and scoped to the commit above; it is not a certification that the application is secure.
