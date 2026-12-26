# Projects
Summary: Estimating what something bigger will cost before the money is spent (a renovation, a wedding, a holiday): sections, lines, offers to compare, a reserve and a budget. An estimate never changes an account.
Code: db/migrations/0016_projects.sql, 0017_project_links.sql, 0031_project_flow.sql, 0049_project_currencies.sql, 0052_exact_totals.sql, src/Ctrack.Api/ProjectEndpoints.cs, web/src/pages/Projects.tsx, ProjectPage.tsx, ProjectLines.tsx, ProjectForms.tsx, web/src/budget.tsx, web/src/ProjectSelect.tsx
Related: planned.md, sharing.md, superpowers/specs/2026-12-22-projects-design.md
Last updated: 2026-12-26

## Data

- `projects`: name, currency (the one it adds up in), budget, reserve in percent, dates, `status` planning, active or done. Private, shared or a community's own, like everything else (sharing.md). The currency can change only while nothing has a price, a planned payment or spending (trigger, 0027). Status and a line's state have small endpoints of their own (`/status`, `/state`), so a click doesn't send back old values of the rest.
- `project_sections` and `project_lines`: what is needed, with quantity, unit, price each, contact, link, note and `state` idea, decided or bought. The database makes sure a line's section is of the same project.
- A line and an offer have a `currency` of their own (0049; null: the project's), so a hotel can be in dirhams in a project in euros. The views convert prices at the newest rate, so an estimate moves with it; a price without a rate counts as none, and the line says *No exchange rate*.
- `project_offers`: alternatives for a line, priced per unit. With offers, the chosen one gives the line's price and exactly one is chosen; without, the line's own price counts. The first offer is chosen by itself; when the chosen one is deleted, the cheapest left is. Every offer has an id of its own and is added, changed, chosen and deleted alone (`/api/project-lines/{id}/offers`, `/api/project-offers/{id}`), because its note and files belong to it. A line without any price is counted as "no price yet", never as zero.
- Files: a document can be attached to the project, a line or an offer (documents.md). Deleting an offer never deletes a document.

## From the estimate to real life

- **Bought:** the button on a line opens a small form with everything filled in. `POST /api/projects/{id}/purchases` calls `app.project_buy`: the entry, its place in the project, the line's state and the tick on its purchase list, all or nothing. The caller chooses the entry's id, so sending it twice saves it once; a second purchase of a line that somebody has just entered is refused. Instead of a new entry it takes one that is in the ledger already, and without a line it is spending outside the estimate ("Other spending"). The account can be in any currency: the form suggests the amount at the day's rate, the ledger gets what is typed, in the account's currency. "Mark as purchased only" changes the state alone.
- **Planned cost:** `POST /api/project-lines/{id}/plan` creates a planned cost with the project's currency and home; a line can have several (a deposit, the rest). Paying it in Planned assigns the entry to the line.
- **Purchase list:** `POST /api/project-lines/{id}/purchase` puts the line on a list, once at a time. The page sends it to the list that was used last for the project (`lastList`) and asks only when there are several and none was used yet. Ticking it there, by hand or by a receipt, marks the line as bought (a trigger, for whoever may edit the project). Planning or listing turns an idea into *decided*.
- **Spending:** `project_entries` assigns an entry to one project at most, so money is never counted twice, and optionally to a line. Also set with `PUT /api/entries/{id}/project`, when adding or editing an entry, when adding a receipt, or on the project page. Only one's own expenses and income, in any currency; `app.project_payments` converts each at the rate of its day and also returns the original amount; income counts against the spending, marked as a refund or not; transfers never count.
- **Privacy:** everyone who sees the project sees date, amount and who recorded it (`app.project_payments`). Shop, category and account only for those who may see them anyway. The forms say so before assigning.

## Totals

Only the views `project_line_figures` and `project_figures` add up; the app shows what the API returns.

- Payments are converted, added up exactly and rounded once, so a total can differ by a cent from the sum of the rounded payments shown. A payment without a rate is in no total; `unrated` counts them, and every place with a total says that it is incomplete.
- Estimate: as chosen, cheapest, most expensive. Each line is an amount to the cent.
- Committed (`committed_minor`): what is spent already or decided on. A bought line counts what was paid, or its price while nothing is entered; a decided one the larger of price and spending; an idea only what was spent on it; and spending that belongs to no line. Entries dated ahead count. It is never more than the forecast.
- Forecast of a line: the real spending once it is bought; before that the larger of estimate and spending so far. The project's forecast adds spending that belongs to no line.
- Spent so far ends today. What is dated ahead is shown beside it and counts in the forecast.
- The reserve is counted only on what is still open, so it shrinks as the project goes on. Money that came back doesn't make more open than the estimate.
- Expected in the end: the forecast with its reserve. Left of the budget: budget minus that.
- The bar shows committed (solid) and expected (lighter) as parts of the budget. Green up to 90 % expected, yellow up to 100 %, red above; the words beside it say the same.

## Rules

- Whoever may edit the project's home edits the estimate; viewers look. Only the owner, or whoever runs the community that owns it, deletes it.
- A finished project is read-only until it is opened again (`app.can_edit_project`).
- Links must start with `http://` or `https://`; the app opens them in a new tab without telling the site where the click came from.

## Next steps

Whether the remaining payments are affordable over time, and copying an estimate as the start of a new project (design, step 3).
