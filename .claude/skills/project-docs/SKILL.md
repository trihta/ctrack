---
name: project-docs
description: Use when reading, writing or updating project documentation (.md files): keep one short overview index plus one focused file per subtopic, and load only the topics a task needs.
---

# Project docs: overview + topic files

Goal: Claude never has to load all documentation to work. It reads one short overview, then only the topic files the task touches. Saving context must never cost correctness: when in doubt, read more.

## Layout

```
CLAUDE.md                 # 10-20 lines: what the repo is, build/test commands, "read docs/README.md first"
docs/
  README.md               # the overview / index (always read first)
  architecture.md
  data-model.md
  security-privacy.md     # auth, RLS, encryption, threat model
  auth.md
  admin.md
  integrations.md
  frontend.md
  deployment.md
  testing.md
  decisions/
    0001-backend-dotnet.md   # ADRs, one decision per file, never rewritten
  CHANGELOG.md
```

Topic names follow the project; add or split topics as it grows. Never create a second overview.

## docs/README.md (the overview)

- At most ~150 lines. It is a map, not a manual.
- Starts with 3-6 sentences: what the system is, its main parts, and the non-negotiable rules (e.g. "admins can never read user finance data").
- Then a topic table, one row per file: file | one-line summary | read it when... | main code paths.
- Lists the ADRs by number and title.
- Holds no detail that lives in a topic file. Facts live in exactly one place.

## Topic files

Each starts with this header:

```
# <Topic>
Summary: <2-3 sentences>
Code: <folders/files this topic covers>
Related: <other topic files>
Last updated: <YYYY-MM-DD>
```

- One subject per file, ideally under ~400 lines. Past that, split it into subtopics (e.g. `integrations.md` -> `integrations/README.md` + `integrations/bank-sync.md`) and add them to the overview table.
- Write facts, rules, and the why. Do not paste code; point to it by path. Code is the source of truth for implementation detail.
- Link to other topics instead of repeating them.

## Reading docs for a task

1. Always read `docs/README.md` first.
2. Pick every topic file whose "read it when" or code paths match the task. A change that crosses topics (e.g. a new field that is encrypted and shown in the UI) needs all of them: data-model, security-privacy, frontend.
3. Always read `security-privacy.md` for anything touching auth, permissions, sharing, encryption, admin or user data.
4. If the docs and the code disagree, trust the code, finish the task, and fix the doc.
5. Never guess an implementation detail from a summary. If it matters, open the code or the full topic file.

## Writing and updating docs

- Update the affected topic file in the same commit as the code change, and bump its `Last updated`.
- New topic: create the file with the header, add a row to the overview table, link it from related topics.
- An architectural decision (a choice between real options, hard to reverse) gets a new ADR: context, options, decision, consequences. Earlier ADRs are never edited; a reversal is a new ADR that says it supersedes one.
- User-visible changes get a line in `CHANGELOG.md`.
- Keep the overview in step: if a topic's scope or code paths changed, update its row.
- Remove stale text instead of adding "note: this changed" layers.
- No secrets, tokens, real personal data or real financial records in docs, ever.

## Checks before finishing

- Every topic file is listed in the overview, and every row points to an existing file.
- No fact is stated in two files.
- The overview is still under ~150 lines.
- Links between files resolve.
