# Projects
Status: approved by the owner on 2026-12-22 (approach A)
Date: 2026-12-22 (issue #56)

## Why
A space to model what something bigger will cost before the money is spent, and to follow it afterwards: a renovation, a wedding, a holiday, a hobby. Temporary by nature, but the records stay.

## What the user gets
A menu item **Projects** in the left menu with a tile per project (planned, spent, left, date) and, inside a project:

- **Estimate**: lines grouped in sections ("Kitchen", "Electrics"). A line has text, quantity, unit price, total, an optional contact and link, and a state: idea, decided, bought. Sections and lines can be rearranged like purchase lists.
- **Options**: a line can hold alternatives (three offers for windows). One is chosen; switching it changes the totals at once.
- **Scenarios** come from that: "cheapest", "as chosen", "most expensive" are shown side by side, plus a reserve in percent (10 % by default).
- **Budget and money**: the budget, what is decided, what is spent, what is left, and when payments fall due. "Can we afford it" compares the remaining payments with available liquid assets and the planned expenses until then.
- **From plan to reality**: a line can become a planned cost (with a date) or go on a purchase list in one click. An entry or a receipt can be assigned to a project, and to a line, so planned and actual stand next to each other.
- **Closing**: a finished project is read-only and leaves the overview; its entries stay in the ledger. An estimate can be copied as the start of a new project.

## Rules
- Belongs to: only me, me but shared, or a community, like everything else. Private entries stay private: other members see that an amount was spent on the project, not what it was.
- An entry belongs to at most one project; money is never counted twice. Estimates never change account balances.
- One currency per project until there are exchange rates.

## Data
`projects`, `project_sections`, `project_lines` (with `option_of` for alternatives); `project_id` on entry details, planned costs, purchase lists and assets, `project_line_id` on entry details and planned costs. New tables with row-level security, grants and privacy tests.

## Approaches
- **A. Own estimate with links to planned costs, lists and entries (proposed).** Can model before anything is real; nothing invades the ledger.
- **B. Only a tag on entries and planned costs.** Quick, but there is no modelling in advance.
- **C. A project as a virtual account (envelope).** Good for saving up, wrong for comparing offers. Can be linked later.

## Steps
1. Projects with estimate, sections, options, totals; tiles; sharing.
2. Links: to planned costs, purchase lists, entries and receipts; planned against actual.
3. Affordability over time, copying, closing.
