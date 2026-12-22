# Frontend
Summary: React single-page app in `web/` (Vite, TypeScript, TanStack Query), built to static files that Caddy serves. Covers the ledger, accounts and sharing, inventory, pantry, shopping list, receipt scanning, communities and receipt agents (status, metrics, settings).
Code: web/
Related: auth.md, security-privacy.md, testing.md, decisions/0009-frontend-react.md
Last updated: 2026-12-21

## Running it

```
cd web
npm ci
npm run dev          # http://localhost:5173, proxies /api, /auth, /health to CTRACK_API (default http://localhost:5080)
npm run build        # type-check + static build in web/dist
npm run e2e          # Playwright against `vite preview` and a running API (see testing.md)
```
For local work without Google or Entra, run the API with `ASPNETCORE_ENVIRONMENT=Development` and `Auth__DevSignIn=true`: the sign-in page then offers "Development sign-in" by email (`GET /auth/dev`). It is refused unless both are set, so it can never be on in production.

## Structure

- `src/api.ts`: `api.get/post/put/del` (same-origin, CSRF header on writes, `ApiError` with the server's message) and the response types.
- `src/format.ts`: money from minor units, dates, relative times. `src/ui.tsx`: shared pieces (`Section`, `Field`, `Money`, `useAction` = mutation plus cache invalidation, `ShareSelect`).
- `src/pages/`: one file per page: Dashboard, Ledger, Accounts (sharing, categories), Inventory, Pantry, Shopping, Receipts (upload, review, apply, match lines), Communities, Agents.
- Data is fetched with TanStack Query keys named after the resource (`["accounts"]`, `["stock"]`…); writes invalidate the keys they affect. Pages that wait for background work (scans, agents) poll only while something is pending.

## Deploying

`release.yml` builds `web/dist` and copies it to `/opt/ctrack/web` on the server, which Caddy serves at `/` (falling back to `index.html` for app routes). Files are unpacked over the old build and stale files removed afterwards, so open pages keep working during a deploy.

## Rules for UI code

- Same-origin calls only, `credentials: 'same-origin'`; send `X-Ctrack-Csrf: 1` on POST/PUT/PATCH/DELETE (`api.ts` does both).
- Money is integer minor units from the API; format with `money()` and the account currency; parse input with `parseMoney()` (accepts `12,34` and `12.34`).
- An entry with `details: null` is "amount only": show "Private entry" and the amount.
- Content Security Policy (in `deploy/Caddyfile`, also applied by `vite preview` and checked by the e2e tests): same-origin scripts and styles only, no inline `<script>` or `<style>`, no CDNs; fonts are bundled (`@fontsource`). React's `style={{…}}` is fine (set through the DOM, not inline markup).
- Must work at phone width; touch targets ≥ 44 px; every input has a visible label (tests find fields by label).
- Never put notes, payees or amounts in URLs or in anything logged.

## Mockups

Design canvas "ctrack UI mockups" (claude.ai artifact): the look the app follows (green #007a47, Space Grotesk headings, Inter text).
