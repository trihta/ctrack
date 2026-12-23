# Frontend
Summary: React single-page app in `web/` (Vite, TypeScript, TanStack Query), built to static files that Caddy serves. Covers the overview, ledger, accounts and sharing, assets, consumables, shopping list, receipt scanning, communities, and settings (lists, receipt reading).
Code: web/
Related: auth.md, security-privacy.md, testing.md, decisions/0009-frontend-react.md
Last updated: 2026-12-23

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
- `src/App.tsx` asks `/api/me` whenever the tab is looked at. Not reachable: a banner, and the page stays. Signed out: the page is hidden, not removed, and signing in happens in another tab, so what was typed is kept; when somebody else signs in, the tab starts anew. `src/Boundary.tsx`: a hint with Reload instead of a white page.
- `src/format.ts`: money from minor units, dates, relative times. `src/ui.tsx`: shared pieces (`Section`, `Field`, `Money`, `useAction` = mutation plus cache invalidation, `ShareSelect`).
- `src/Shell.tsx`: the frame. The `modules` table there defines the left menu (bottom bar on phones) and each module's sections in the top menu; phones have four modules plus the + button, with Communities and Settings in the account menu, and the + opens a small menu (Scan receipt or bill, New entry); add a page to it and to the routes in `App.tsx`. The account menu (initials, top right) holds only what concerns the person; how the app behaves goes under Settings.
- `src/icons.tsx`: the logo (same drawing as `public/favicon.svg` and the admin layout) and the icon set (24 px grid, 1.75 px lines).
- `src/AccountPicker.tsx`: one, several or all accounts (the ledger's `?account=` holds an id, ids with commas, or `all`). `src/popup.ts`: menus that close by themselves.
- `src/scans.ts`: sending receipt photos, one after another. `src/bill.ts`: finds and reads a payment slip's QR code on the device (zxing-cpp as WebAssembly, loaded on first use, served from this server). `src/planned.ts`: due dates and totals.
- `src/Suggestions.tsx` with `src/suggestionLists.ts`: ready-made list entries in English and Slovenian; keep both languages in step.
- `src/pages/Scan.tsx`: the live camera (`/scan`, whole screen): `src/paper.ts` finds the sheet several times a second on a small copy, the photo is taken when it lies still, cut out with a margin and sent as JPEG; a payment slip's QR code opens the bill at once. Straightening stays with the receipt agent.
- Installable app: `public/manifest.webmanifest`, icons drawn from `favicon.svg`, and `public/sw.js`, which only takes files shared from other apps (`src/shared.ts` picks them up and empties the shelf). The service worker must never cache pages or API answers.
- `src/ContactInput.tsx`: searchable drop-down of contacts that also accepts a new name (entries, receipts, stock). `src/CurrencySelect.tsx`: the server's currency list. `src/CommunityCards.tsx`: the community tiles.
- `src/sortable.ts`: rearranging rows by a handle, with mouse, finger or arrow keys.
- Words in the app: *contact* is what the code and the API call a payee (whoever money goes to or comes from), *merchant* is the contact on a receipt, *purchase list* is the code's shopping list.
- Totals in the overview are in the user's default currency; others are listed apart until there are exchange rates.
- Defaults have two levels, system (admin console) and user: `useDefaults()` in `src/ui.tsx`; `App.tsx` loads them before the first page and passes the formats to `src/format.ts`. New forms start from them; editing never does.
- `src/home.ts`: whose a record is ("Belongs to"); create and save through `createIn`/`saveIn`, which also hand over. `ShareSelect`, `GiveTo` and `useHomeName` in `ui.tsx` show it.
- `src/budget.tsx`: how a project's budget stands, on its page and its card.
- `src/pages/`: one file per page: Dashboard (overview), Ledger, Accounts (sharing), Inventory (assets), Consumables, Shopping, Receipts (upload, review, apply, match lines), Communities (the list), CommunityPage (one community), Planned (what is due, paying, reviewing payment slips), Lists (everything users can choose from: add, edit, archive), Agents (receipt reading), Profile.
- Data is fetched with TanStack Query keys named after the resource (`["accounts"]`, `["stock"]`…); writes invalidate the keys they affect. Pages that wait for background work (scans, agents) poll only while something is pending.

## Deploying

`release.yml` builds `web/dist` and copies it to `/opt/ctrack/web` on the server, which Caddy serves at `/` (falling back to `index.html` for app routes). Files are unpacked over the old build and stale files removed afterwards, so open pages keep working during a deploy.

## Rules for UI code

- Same-origin calls only, `credentials: 'same-origin'`; send `X-Ctrack-Csrf: 1` on POST/PUT/PATCH/DELETE (`api.ts` does both).
- Money is integer minor units from the API; format with `money()` and the account currency; parse input with `parseMoney()` (accepts `12,34`, `12.34`, `1.234,56`, `1,234.56`; null for what it can't read and for `1.234`, which can mean two things). Never treat null as zero or empty: show `amountProblem()`.
- An entry with `details: null` is "amount only": show "Private entry" and the amount.
- Content Security Policy (in `deploy/Caddyfile`, also applied by `vite preview` and checked by the e2e tests): same-origin scripts and styles only, no inline `<script>` or `<style>`, no CDNs; WebAssembly is allowed for the QR reader (`wasm-unsafe-eval`, which does not allow `eval`); fonts are bundled (`@fontsource`). React's `style={{…}}` is fine (set through the DOM, not inline markup).
- Must work at phone width; touch targets ≥ 44 px; every input has a visible label (tests find fields by label).
- Never put notes, payees or amounts in URLs or in anything logged.

## Mockups

Design canvas "ctrack UI mockups" (claude.ai artifact): the look the app follows (green #007a47, Inter text with tabular figures, Space Grotesk for the logo only). Spending is shown in ink, income in green; red is for problems and deleting.
