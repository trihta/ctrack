# Frontend
Summary: Not built yet. `web/` holds a placeholder page that checks sign-in and lists accounts. The UI direction is set by the mockups; the framework choice is open.
Code: web/
Related: auth.md, security-privacy.md
Last updated: 2026-12-21

## Mockups

Design canvas "ctrack UI mockups" (claude.ai artifact): dashboard with "Just me / Household" scope, ledger with per-entry visibility, add-expense and share-account phone screens, admin console, asset detail with attached costs, pantry and shopping list phone screens.

## Framework (open decision)

- SvelteKit or React (static build served by Caddy): best fit for phase 2, because encryption uses Web Crypto / libsodium in JavaScript.
- Blazor WebAssembly: one language with the backend, but browser crypto goes through JS interop and the download is larger.
Record the choice as an ADR.

## Rules for UI code

- Same-origin calls only, `credentials: 'same-origin'`; send `X-Ctrack-Csrf: 1` on POST/PUT/PATCH/DELETE.
- Money is integer minor units from the API; format with `Intl.NumberFormat` and the account currency.
- An entry with `details: null` is "amount only": show "Private entry" and the amount.
- Content Security Policy allows only same-origin scripts: no inline scripts, no CDNs.
- Must work at phone width; touch targets ≥ 44 px.
