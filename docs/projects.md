# Projects
Summary: Estimating what something bigger will cost before the money is spent (a renovation, a wedding, a holiday): sections, lines, offers to compare, a reserve and a budget. An estimate never changes an account.
Code: db/migrations/0016_projects.sql, src/Ctrack.Api/ProjectEndpoints.cs, web/src/pages/Projects.tsx, web/src/pages/ProjectPage.tsx
Related: planned.md, sharing.md, superpowers/specs/2026-12-22-projects-design.md
Last updated: 2026-12-22

## Data

- `projects`: name, currency (one per project), budget, reserve in percent, dates, `status` planning, active or done. Private, shared or a community's own, like everything else (sharing.md).
- `project_sections` and `project_lines`: what is needed, with quantity, unit, price each, contact, link, note and `state` idea, decided or bought. The database makes sure a line's section is of the same project.
- `project_offers`: alternatives for a line, priced per unit. With offers, the chosen one gives the line's price and exactly one is chosen; without, the line's own price counts. A line without any price is counted as "no price yet", never as zero.

## Totals

Only the views `project_line_totals` and `project_totals` add up: as chosen, cheapest, most expensive, decided, bought, and with the reserve. The app shows what the API returns and doesn't calculate them again.

## Rules

- Whoever may edit the project's home edits the estimate; viewers look. Only the owner, or whoever runs the community that owns it, deletes it.
- A finished project is read-only until it is opened again (`app.can_edit_project`).
- Links must start with `http://` or `https://`; the app opens them in a new tab without telling the site where the click came from.

## Next steps

Turning a line into a planned cost or a purchase list line, assigning entries and receipts to a project, planned against actual, and whether it is affordable over time (design, steps 2 and 3).
