# Projects
Summary: Estimating what something bigger will cost before the money is spent (a renovation, a wedding, a holiday): sections, lines, offers to compare, a reserve and a budget. An estimate never changes an account.
Code: db/migrations/0016_projects.sql, 0017_project_links.sql, src/Ctrack.Api/ProjectEndpoints.cs, web/src/pages/Projects.tsx, web/src/pages/ProjectPage.tsx, web/src/ProjectSelect.tsx
Related: planned.md, sharing.md, superpowers/specs/2026-12-22-projects-design.md
Last updated: 2026-12-23

## Data

- `projects`: name, currency (one per project), budget, reserve in percent, dates, `status` planning, active or done. Private, shared or a community's own, like everything else (sharing.md). The currency can change only while nothing has a price, a planned payment or spending (trigger, 0027). Status and a line's state have small endpoints of their own (`/status`, `/state`), so a click doesn't send back old values of the rest.
- `project_sections` and `project_lines`: what is needed, with quantity, unit, price each, contact, link, note and `state` idea, decided or bought. The database makes sure a line's section is of the same project.
- `project_offers`: alternatives for a line, priced per unit. With offers, the chosen one gives the line's price and exactly one is chosen; without, the line's own price counts. A line without any price is counted as "no price yet", never as zero.

## From the estimate to real life (0017)

- **Planned cost:** `POST /api/project-lines/{id}/plan` creates a planned cost with the project's currency and home; a line can have several (a deposit, the rest). Paying it in Planned assigns the entry to the line.
- **Purchase list:** `POST /api/project-lines/{id}/purchase` puts the line on a list, once at a time. Ticking it there, by hand or by a receipt, marks the line as bought (a trigger, for whoever may edit the project). Planning or listing turns an idea into *decided*.
- **Spending:** `project_entries` assigns an entry to one project at most, so money is never counted twice, and optionally to a line. Set with `PUT /api/entries/{id}/project`, when adding or editing an entry, when adding a receipt, or on the project page. Only one's own expenses and income in the project's currency; income counts against the spending, marked as a refund or not; transfers never count.
- **Privacy:** everyone who sees the project sees date, amount and who recorded it (`app.project_spending`). Shop, category and account only for those who may see them anyway. The forms say so before assigning.

## Totals

Only the views `project_line_totals` and `project_totals` add up; the app shows what the API returns.

- Estimate: as chosen, cheapest, most expensive.
- Forecast of a line: the real spending once it is bought; before that the larger of estimate and spending so far. The project's forecast adds spending that belongs to no line.
- Spent so far ends today. What is dated ahead is shown beside it and counts in the forecast.
- The reserve is counted only on what is still open, so it shrinks as the project goes on. Money that came back doesn't make more open than the estimate.
- Left of the budget: budget minus forecast with reserve.

## Rules

- Whoever may edit the project's home edits the estimate; viewers look. Only the owner, or whoever runs the community that owns it, deletes it.
- A finished project is read-only until it is opened again (`app.can_edit_project`).
- Links must start with `http://` or `https://`; the app opens them in a new tab without telling the site where the click came from.

## Next steps

Whether the remaining payments are affordable over time, and copying an estimate as the start of a new project (design, step 3).
