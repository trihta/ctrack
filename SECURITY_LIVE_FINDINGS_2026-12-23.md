# cTrack live security scan — supplemental finding (2026-12-23)

**Reviewed deployment:** `https://ctrack.labnet.si`  
**Scanned application ref:** `main` at `38bc71e62da803de1b82b1f592042169e793382c`  
**Workflow run:** [security-live #51362062498](https://github.com/trihta/ctrack/actions/runs/51362062498)  
**Scanner:** OWASP ZAP passive baseline  
**Scope:** Supplemental note to the targeted static review. This is a scanner observation, not a confirmed vulnerability.

## ZAP-01 — Informational warning: suspicious comments in the production JavaScript bundle

**ZAP rule:** 10027 — Information Disclosure - Suspicious Comments  
**Risk classification:** Informational  
**Affected resource:** `GET https://ctrack.labnet.si/assets/index-ptTlLIFP.js` (HTTP 200)  
**Occurrences:** 1

### Evidence

The live security workflow log reports:

```text
WARN-NEW: Information Disclosure - Suspicious Comments [10027] x 1
https://ctrack.labnet.si/assets/index-ptTlLIFP.js (200 OK)
```

The workflow summary does not include the matched comment text, line, or surrounding JavaScript. The exact content has therefore **not yet been verified**. No claim is made here that the bundle contains a credential, secret, exploitable bypass, or other specific disclosure.

### Why it matters

Comments embedded in production JavaScript are publicly retrievable by anyone who can access the application. Most are harmless (copyright notices, ordinary explanatory comments, stale TODOs). Some can disclose internal URLs, implementation details, unfinished security work, or sensitive operational notes.

The presence of a comment alone does not establish a vulnerability. The actual matched text and its context must be inspected.

### Recommended follow-up

1. Download the `security-live-report` artifact from workflow run #51362062498 and inspect the full ZAP alert evidence for rule 10027.
2. Locate the matched text in the exact deployed bundle `index-ptTlLIFP.js`, then trace it back to its source module or dependency.
3. Classify the content:
   - harmless generated/library/copyright comment: document as a false positive or accepted informational finding;
   - stale TODO/FIXME: remove or resolve it before production bundling where practical;
   - internal endpoint, security weakness, secret, or operational detail: investigate the underlying issue and rotate/revoke any exposed credential if one is actually present.
4. Add a production-build check if the finding is caused by project-owned comments that should not ship.

### Current disposition

**Open — evidence incomplete.** The alert is recorded so it is not lost, but it should not be treated as a confirmed security defect until the exact matched comment is retrieved and reviewed.

## Related scan result

The same workflow reported four warning categories and zero failed rules:

- Re-examine Cache-control Directives [10015] — 4 URLs
- Information Disclosure - Suspicious Comments [10027] — 1 URL
- Storable and Cacheable Content [10049] — 7 URLs
- Cross-Origin-Embedder-Policy Header Missing or Invalid [90004] — 10 URLs

This supplemental note records only rule 10027. The other warning categories require their own evidence and assessment.
