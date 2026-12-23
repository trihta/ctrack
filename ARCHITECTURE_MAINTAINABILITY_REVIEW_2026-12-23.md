# cTrack Architecture and Maintainability Review

**Review date:** 2026-12-23  
**Reviewed ref:** `main`  
**Reviewed commit:** `38bc71e62da803de1b82b1f592042169e793382c`  
**Review type:** Targeted static architecture and maintainability review  
**Changes made to application code:** None

## Executive assessment

cTrack has a sound foundation for a substantial self-hosted application. Its strongest architectural decisions are the separation of deployable responsibilities (API, worker, admin, migrator and Docker gate), PostgreSQL-enforced row-level security, transactional user-scoped database access, explicit migrations, and integration/end-to-end tests against real PostgreSQL.

**Recommendation: keep the current deployment architecture. Do not rewrite it, and do not split it into microservices.** A modular monolith with separate operational processes is appropriate for the product's scale and its independent-core direction.

The main weakness is that the codebase's *deployment boundaries are clearer than its domain boundaries*. The API project contains large feature endpoint classes, the C# project named `Ctrack.Core` is mostly shared infrastructure rather than a domain/application core, and important domain behaviour is spread between endpoint SQL and PostgreSQL functions. That can work, but it raises the cost of changing a domain safely as the feature set grows.

The next step should be incremental modularisation during stabilisation—not a large refactor before the planned import/export and Energy work is complete.

## Findings

### AM-01 — Protect `main` and require successful checks before merging

**Priority: High (process / release safety)**

The GitHub branch metadata for `main` reported `protected: false`, with required status checks disabled. The repository has a PR workflow and substantial CI, but the branch configuration does not currently enforce that workflow as a merge gate.

This means the process can be bypassed by a direct push or a merge that does not wait for the intended checks. That undermines the investment in CI, especially for a financial application.

**Recommendation**
- Enable branch protection or a ruleset for `main`.
- Require pull requests; disallow force pushes and branch deletion.
- Require the relevant CI checks to pass before merge.
- Require the branch to be up to date with `main` before merging, if compatible with the team's workflow.
- Keep emergency bypass limited to repository administrators and document when it is used.
- As external contributors arrive, require at least one maintainer review. Until then, required CI is the minimum useful control.

**Acceptance criteria**
- A normal contributor cannot push directly to `main`.
- A PR cannot merge while required build/test/security checks are failing or pending.
- The protection configuration is documented.

### AM-02 — Domain boundaries are not yet represented strongly in the C# architecture

**Priority: High (structural maintainability)**

The deployable services are separated sensibly, but the shared `Ctrack.Core` project is not currently a rich domain or application layer. Its source is primarily database access, file storage, audit helpers, schema/version support and shared constants. For example, `Domain.cs` contains constants such as entry kinds, visibility and roles; the main domain behaviour is elsewhere.

A large part of the business model and its invariants lives in PostgreSQL functions/triggers, while API use cases and SQL queries live in `Ctrack.Api`. This is a legitimate database-centric design—particularly because RLS and atomic financial invariants are important—but the domain boundaries are not consistently visible as code ownership boundaries.

**Why it matters**
- New features can increase coupling between otherwise separate areas.
- It is harder to identify the single authoritative location for a domain's rules.
- Future contributors may add behaviour in whichever layer is easiest, rather than the layer that owns the concept.
- A future plugin contract will be harder to define if core domain ownership is implicit.

**Recommendation**
- Keep one deployable application and PostgreSQL database for now.
- Introduce explicit feature/domain folders and ownership within the existing projects before creating more projects.
- For each domain, identify its endpoints/use cases, contracts, queries/commands, database functions and tests.
- Keep database-enforced invariants (RLS, ledger constraints, atomic multi-row operations) in PostgreSQL where that is the strongest boundary.
- Avoid duplicating the same business rule in both C# and SQL.
- Do not create a generic domain framework or a new assembly for every feature.

A practical first structure would be feature-oriented folders such as `Features/Ledger`, `Features/Inventory`, `Features/Projects`, `Features/Documents` and `Features/Loans`, with the database migration history remaining sequential.

### AM-03 — Several API feature classes combine too many responsibilities

**Priority: High (incremental refactoring)**

Some API feature files are large and combine request records, route mapping, validation, SQL construction, response shaping and workflow orchestration:

- `src/Ctrack.Api/InventoryEndpoints.cs` — 695 lines.
- `src/Ctrack.Api/DocumentEndpoints.cs` — 566 lines.
- `src/Ctrack.Api/ProjectEndpoints.cs` — 368 lines.
- `src/Ctrack.Api/Endpoints.cs` — 349 lines and the central route composition.

File length alone is not a defect. The concern is the number of different reasons these files may need to change. For example, inventory contains assets, recurring costs, products, stock, receipts, shopping and reporting concerns in one endpoint module.

**Recommendation**
- Split by cohesive use case or subdomain when those files are next changed.
- Keep endpoint mapping thin: parse/validate HTTP input, invoke the use case, translate the result to HTTP.
- Move multi-step workflows and non-trivial validation into named services/use-case handlers.
- Keep SQL close to the domain that owns it, but separate query definitions from route registration where that improves readability.
- Avoid a mechanical one-class-per-method refactor. Extract only where it gives a clear responsibility boundary or makes tests easier.

**Suggested order**
1. Inventory: distinguish assets, stock/consumables, receipts and shopping workflows.
2. Documents: separate file lifecycle, text search and document-to-record links.
3. Projects: separate project planning from purchases/ledger linking.
4. Keep route composition in `Endpoints.cs`, not business logic.

### AM-04 — SQL-first business logic is powerful, but API response contracts are weakly typed

**Priority: Medium**

The current approach intentionally puts important calculations and access rules in PostgreSQL. That is a strength for transactional integrity and RLS. However, `Ctrack.Api/Sql.cs` converts query results into `Dictionary<string, object?>` rows, and many endpoint responses are assembled from these dictionaries. The frontend then maintains its own interfaces in `web/src/api.ts`.

This makes query aliases part of an implicit API contract. Renaming a SQL alias can break the frontend without a compiler identifying the mismatch.

**Recommendation**
- Preserve PostgreSQL as the authority for data integrity and security predicates.
- For stable API responses, introduce typed response records/DTOs at the API boundary, especially for high-value areas such as ledger, balances, loans and projects.
- Keep dynamic dictionaries for genuinely dynamic reports or export payloads where they are justified.
- Consider generating or validating a TypeScript client from an OpenAPI contract once the API shapes are stable; do not introduce a large code-generation system just to eliminate a few DTOs.
- Add contract tests for critical response shapes if generation is deferred.

This is not a recommendation to move all business logic from SQL into C#.

### AM-05 — Job lease recovery can allow a long-running job to be claimed twice

**Priority: Medium (conditional reliability risk)**

In `src/Ctrack.Worker/Jobs.cs`, a running job becomes eligible for another claim when `locked_at` is older than 15 minutes (around lines 68–79). The handler does not visibly renew that lease. `FinishAsync` updates the job by ID alone (around lines 85–99); it does not verify that the finishing worker still owns the current claim.

If a handler legitimately runs longer than 15 minutes and another worker instance is running, the same job can be reclaimed while the first handler is still executing. The old worker can subsequently update the job state after the newer claim has started. That creates a possible duplicate-execution and stale-completion race.

This is a conditional design risk, not evidence that a production duplicate has occurred.

**Recommendation**
- Add lease renewal/heartbeat for jobs that may run longer than the lease.
- Give each claim a unique lease token or monotonically increasing attempt/generation identifier.
- Make completion/failure updates conditional on the current lease token (and current owner), not only the job ID.
- Ensure handlers are idempotent because recovery after a crash can still result in a retry.
- Add a test with a deliberately expired lease and two workers, proving that a stale worker cannot complete or overwrite a newer claim.

This is worth fixing before increasing worker concurrency or adding long-running integrations.

### AM-06 — The integration interface is an internal extension point, not yet a plugin contract

**Priority: Medium (roadmap clarification)**

`IIntegrationProvider` in `src/Ctrack.Worker/Integrations.cs` is a useful provider boundary: providers fetch and normalise data, while staging, de-duplication and posting are shared. However, `src/Ctrack.Worker/Program.cs` currently registers no implementations. The providers are added through worker dependency injection, so this is not a public plugin system.

That is appropriate for the current stage and consistent with the agreed product direction. It should not be expanded into dynamic plugin loading yet.

**Recommendation**
- Finish and stabilise the core import/export workflows first.
- Keep the current provider abstraction internal until at least two or three real integrations have exercised it.
- When plugins are designed, define separate contracts for ingestion, export, external integrations and optional submodules. They do not all have the same lifecycle or permissions.
- Keep identity, household membership, permissions, financial integrity and core data ownership in cTrack Core.
- Require core to remain fully useful with zero plugins; plugin failure/removal must not damage core data.
- Prefer a constrained external process or HTTP boundary with scoped capabilities over loading arbitrary third-party assemblies into the API or worker.

### AM-07 — Frontend API types are centralised in one growing contract file

**Priority: Low**

`web/src/api.ts` currently contains the common HTTP client and a large collection of interfaces for many domains. This is manageable at the current size, and the page components are already separated by feature. As more domains are added, the central file risks becoming a shared change hotspot.

**Recommendation**
- Keep the shared request/error/CSRF client in one small module.
- Move domain types and domain-specific API functions into files such as `api/ledger.ts`, `api/inventory.ts`, `api/projects.ts` and `api/documents.ts` when those areas are next materially changed.
- Avoid a mass frontend reorganisation now; do it incrementally.

### AM-08 — Test coverage is strong, but the test project is becoming a large shared assembly

**Priority: Low (watch item)**

The test suite has valuable coverage: real PostgreSQL databases with production migrations and roles, in-memory hosting of the real API, ledger calculations compared with an independent model, privacy tests and browser end-to-end coverage. That is a major strength.

Most automated tests currently live in one `tests/Ctrack.Tests` project, which references the API, Admin, DockerGate, Worker and agent projects. This is convenient while the project is small, but may eventually create a broad dependency/build surface and make ownership less clear.

**Recommendation**
- Do not split tests just for symmetry.
- Start by grouping tests into domain folders and applying consistent traits/categories (unit, database integration, HTTP, security, agent, E2E).
- Split into separate test projects only when execution time, dependency isolation or independent CI execution justifies it.
- Keep the independent ledger model tests and real-PostgreSQL RLS tests as required regression gates.

## What should be preserved

These are good decisions and should not be lost during refactoring:

1. **Separate operational processes.** API, worker, admin, migrator and Docker gate have distinct responsibilities and security boundaries.
2. **PostgreSQL RLS as an enforcement layer.** User-scoped transactions set the user context before application queries execute.
3. **Database-level financial invariants.** Integer minor units, constraints, triggers and atomic SQL functions are appropriate for the ledger.
4. **Sequential, immutable migrations.** Keep shipped migrations unchanged; add new migrations for schema changes.
5. **Real PostgreSQL integration tests.** Tests exercise production migrations and roles rather than relying only on mocks.
6. **Independent calculation tests.** The ledger integrity tests compare application results with a separate calculation model.
7. **Central package management and vulnerability auditing.** Nullable reference types and strict TypeScript settings are also good baseline controls.
8. **Architecture decision records.** Continue recording decisions that materially constrain future changes.

## Recommended target structure

This is a direction to move toward gradually, not a demand to create all these projects now:

```text
src/
  Ctrack.Api/
    Features/
      Ledger/
        Endpoints
        Contracts
        Queries
        UseCases
      Inventory/
      Projects/
      Documents/
      Loans/
  Ctrack.Core/
    Database/
    Security/
    Files/
    Shared/
  Ctrack.Worker/
    Jobs/
    Integrations/
  Ctrack.Admin/
  Ctrack.DockerGate/
  Ctrack.Migrator/
db/
  migrations/                 # one ordered migration history
tests/
  Ctrack.Tests/
    Ledger/
    Inventory/
    Projects/
    Security/
    Integrations/
    Agents/
```

The exact folder names are less important than having explicit domain ownership and keeping infrastructure concerns out of feature workflows.

## Prioritised action plan

### Now / before broad external contributions
1. Protect `main` and require CI.
2. Fix the worker job lease/ownership race and add a concurrency regression test.
3. Agree on a lightweight feature-folder and API responsibility convention.

### During the planned stabilisation phase
4. Split the largest endpoint modules when they are next touched.
5. Introduce typed API DTOs for ledger, loans, projects and other critical response shapes.
6. Document domain ownership: which layer owns each invariant, query and workflow.
7. Organise tests by domain and test type.

### After the core is stable
8. Exercise the internal provider interface with real import/export integrations.
9. Define versioned, permission-scoped plugin contracts only after real use cases are understood.
10. Keep optional submodules isolated from core identity, permissions and financial invariants.

## Explicit non-recommendations

- Do not rewrite the application into microservices.
- Do not introduce MediatR, CQRS frameworks, repositories or generic abstractions everywhere just to follow a pattern.
- Do not move all business rules out of PostgreSQL; preserve database-level security and financial invariants.
- Do not create a public plugin SDK before the core and internal integration contracts are stable.
- Do not perform a broad folder/project refactor while the import/export work is still in flight.

## Scope and limitations

This review is based on static inspection of the public repository at commit `38bc71e62da803de1b82b1f592042169e793382c` on 2026-12-23. It is a targeted architecture and maintainability review, not a complete line-by-line code audit.

It does not include:
- Running a local build or test suite.
- Runtime profiling, production telemetry or query-plan analysis.
- A full review of every endpoint, SQL function, migration or frontend component.
- Verification of private GitHub settings, production configuration or live deployment behaviour.
- Unmerged pull requests. In particular, the open import/export and sign-in PRs are not part of the reviewed `main` commit.

No application code, configuration, migrations, tests or workflows were modified as part of this review.
