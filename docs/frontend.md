# Frontend
Summary: React single-page app in `web/` (Vite, TypeScript, TanStack Query), built to static files that Caddy serves. Covers the overview, ledger, accounts and sharing, assets, consumables, shopping list, receipt scanning, communities, and settings (lists, agents for receipts and backups).
Code: web/
Related: auth.md, security-privacy.md, testing.md, decisions/0009-frontend-react.md
Last updated: 2026-12-25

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
- `src/Shell.tsx`: the frame. The `modules` table in `src/places.ts` defines the left menu and each module's sections in the top menu. Phones have a bar at the bottom with four places of the person's choice (`places`, Settings > UI customization, `user_preferences.phone_bar`) around the + button; modules that no place leads to are in the account menu there. The + opens a small menu (Scan receipt or bill, New entry); add a page to it and to the routes in `App.tsx`. The account menu (initials, top right) holds only what concerns the person; how the app behaves goes under Settings.
- Signing in: `src/pages/Login.tsx`, `src/pages/Welcome.tsx` (links from invitations, outside the app's frame), `src/ProfileSignIn.tsx`, with the calls and texts in `src/signIn.ts` and shared fields in `src/signInParts.tsx`. Passwords go through `asTyped`. While recovery codes are shown the app must not go on by itself (`onHold`).
- `src/icons.tsx`: the logo (same drawing as `public/favicon.svg` and the admin layout) and the icon set (24 px grid, 1.75 px lines).
- `src/AccountPicker.tsx`: one, several or all accounts (the ledger's `?account=` holds an id, ids with commas, or `all`). `src/popup.ts`: menus that close by themselves.
- `src/scans.ts`: sending receipt photos, one after another. `src/bill.ts`: finds and reads a payment slip's QR code on the device (zxing-cpp as WebAssembly, loaded on first use, served from this server). `src/planned.ts`: due dates and totals.
- `src/Suggestions.tsx` with `src/suggestionLists.ts`: ready-made list entries in English and Slovenian; keep both languages in step.
- `src/pages/Scan.tsx`: the live camera (`/scan`, whole screen): `src/paper.ts` finds the sheet several times a second on a small copy, the photo is taken when it lies still, cut out with a margin and sent as JPEG; a payment slip's QR code opens the bill at once. Straightening stays with the receipt agent.
- Installable app: `public/manifest.webmanifest`, icons drawn from `favicon.svg`, and `public/sw.js`, which only takes files shared from other apps (`src/shared.ts` picks them up and empties the shelf). The service worker must never cache pages or API answers.
- `src/Choose.tsx`: a drop-down written like a `<select>`; with more than eight options it becomes searchable. Use it for lists that grow. `src/Picker.tsx`: several of a few things (accounts, what the calendar shows). `src/FreeInput.tsx`: free text with suggestions; `src/ContactInput.tsx` is that for contacts.
- Deleting the record whose page is open goes through `useRemoval` (`ui.tsx`), which refreshes the list and not the page that is gone.
- `src/CurrencySelect.tsx`: the server's currency list. `src/CommunityCards.tsx`: the community tiles.
- `src/sortable.ts`: rearranging rows by a handle, with mouse, finger or arrow keys.
- Words in the app: *contact* is what the code and the API call a payee (whoever money goes to or comes from), *merchant* is the contact on a receipt, *purchase list* is the code's shopping list.
- Totals in the overview are in the user's default currency; others are listed apart until there are exchange rates.
- Defaults have two levels, system (admin console) and user: `useDefaults()` in `src/ui.tsx`; `App.tsx` loads them before the first page and passes the formats to `src/format.ts`. New forms start from them; editing never does.
- `src/home.ts`: whose a record is ("Belongs to"); create and save through `createIn`/`saveIn`, which also hand over. `ShareSelect`, `GiveTo` and `useHomeName` in `ui.tsx` show it.
- `src/budget.tsx`: how a project's budget stands, on its page and its card.
- `src/pages/`: one file per page: Dashboard (overview), Ledger, Accounts (sharing), Inventory (assets), Consumables, Shopping, Receipts (upload, review, apply, match lines), Communities (the list), CommunityPage (one community), Planned (what is due, paying, reviewing payment slips), Lists (everything users can choose from: add, edit, archive), Agents (Agent - OCR), Backups (Agent - Backup), Profile.
- Data is fetched with TanStack Query keys named after the resource (`["accounts"]`, `["stock"]`…); writes invalidate the keys they affect. Pages that wait for background work (scans, agents) poll only while something is pending.

## Languages

- The code is in English and marks every text: `t("Save")`, `t("{0} of {1}", a, b)`, and `tx(...)` where a value is an element, such as a link (`src/t.ts`). The English text is the key. `{app}` is the name of the app.
- Every other language is one file, `src/lang/<code>.json`. A text that depends on a number has a form for each case the language knows (`one`, `two`, `few`, `other`; `on` says which value counts). Write whole sentences, never pieces put together: other languages order and bend words differently. `"Bin#throw away"`: what follows `#` tells two meanings of one English word apart.
- **Wording: professional, and clear to someone who knows no accounting.** It applies to every language, to the web app, the admin console, plugins (`plugin.json` and what they answer) and the programs for computers:
  - Short, neutral, complete statements. Say what is the case and what to do next: "The provider is currently unavailable. Try again shortly."
  - The usual term, the same one everywhere: record, delete, disconnect, server administrator, community, cost centre. "Turn on" and "Turn off" for functions, "Select" for a choice, "Enter" for typing.
  - No short forms (cannot, not can't), no remarks, no jokes, no "by itself", "somebody", "whoever", "for good". Automatically, a person, permanently.
  - Labels are nouns or a verb with its object ("Purpose", "Create code"), never questions. A question is only for a confirmation, and it names the consequence: "Delete {0}? This action cannot be undone."
  - An empty list: "No projects yet. Add your first project, e.g. a renovation."
  - Slovenian: formal "vi", "skrbnik strežnika", "samodejno", "Vnesite", "Izberite", "Dejanja ni mogoče razveljaviti." Receipt is "blagajniški račun" wherever "račun" could be an account.
  - `scripts/texts.mjs` refuses the most common slips in the English texts.
- Messages from the server stay English and are looked up in the same file (`told`); `src/lang/server.json` lists those that are translated. Stored words such as `owner` or `checking` go through `word` (`src/words.ts`).
- `node scripts/texts.mjs` runs with every build and fails when a text is missing, unused or has other values than the English one.
- The language is chosen before the app is loaded (`src/languages.ts`), because some texts are read once: another language takes a fresh page. What counts: the server's, when the admin allows only that one; else the person's own (Settings > Defaults); else the server's default. Before signing in: `GET /auth/look` and what this browser showed last.
- A new language: its file, its name in `src/languages.ts` and in the admin console's Settings page (`Settings.cshtml.cs`).

## Every page the same way

New pages follow this; the parts are in `src/panel.tsx` and `src/paging.tsx`.

- **Head**: `PageHead` with the title on the left and the buttons on the right, the main one last, in the corner. For adding it is `NewButton` ("New account"). Other buttons stand left of it.
- **Content**: everything else is inside `Split`, directly below the head. Its `panel` is the one form or the details that are open, beside the content; on phones it is the whole screen. No form stands on a page by itself or above a list. Exception: one line that is typed again and again, like a line on a purchase list.
- **Panel**: `PanelForm` for forms, `PanelCard` for details. Buttons: the main one ("Save", or what it does: "Mark as paid"), Cancel, others, and Delete last, which asks first. The first field has the focus, Escape closes (and asks when something was typed), then the focus goes back to where it was. A form closes when it has saved.
- **Width**: as wide as the screen suggests (320 to 640 px), or as dragged by its left edge, arrow keys on the edge, double-click for the usual one. One width for all pages, in `localStorage` (`ctrack.panelWidth`), nothing else about it. Fields in it (`.fields`) have one or two columns; `wide` takes the whole row.
- **Between 801 and 1080 px** the panel lies over the right side. Beside an open panel tables leave out the columns marked `hide-sm` when room gets short; `show-sm` marks the line that then says it instead.
- **Lists**: rows of the same kind are a table; things with several figures or buttons of their own (accounts, projects, agents) are cards. An empty list says what belongs there, in `Empty`.
- **Pages of a list**: `usePages(rows, reset)` for lists that are loaded as a whole: filter, sort and add up first, page last. `reset` is everything that starts again at page 1. `useServerPages` for those that can get too long; the endpoint answers with `Sql.PageAsync` (`offset`, `limit` up to 100, total in `X-Total-Count`) and needs an order without ties. `Pager` stands below the list and is not there when everything fits. The number of rows is one choice for all lists (`ctrack.pageSize`).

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
