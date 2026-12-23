# Forecasts
Summary: Income, spending and savings planned for a period by category, compared with the ledger. High-level planning; bills and projects stay in Planned and Projects. Nothing here changes an account.
Code: db/migrations/0022_forecasts.sql, src/Ctrack.Api/ForecastEndpoints.cs, web/src/forecast.ts, web/src/pages/Forecasts.tsx, web/src/pages/ForecastPage.tsx
Related: data-model.md, exchange-rates.md, sharing.md
Last updated: 2026-12-23

Design: superpowers/specs/2026-12-22-forecasts-design.md

## The table

- A forecast has a first month, 1 to 60 months, and parts of equal length; a part is one or more whole months. Period, parts and currency don't change afterwards, because every amount depends on them. Another period is a new forecast that starts with a copy.
- A row is a category, a whole group of categories, or an account to save on, with one amount per part (`forecast_rows.amounts`).
- It can start with what really happened in the same number of months before, with the monthly budgets categories used to have, with a copy, or empty.
- Planned amounts are read by everyone who sees the forecast. So a shared one that starts from real figures takes only entries whose details everyone on the account sees; what it leaves out is told once after it is made. Sharing a private one later comes with a warning.
- Any number of forecasts, also for the same period. They are never added up.

## What counts as real

- Income and spending on the forecast's accounts, up to today, in its currency at the rate of each day (`app.forecast_actuals`).
- Each entry counts once: in its category's row, else in its group's, else under "not planned".
- Entries whose details the viewer may not see are one sum per kind, "Private entries". Accounts they can't see aren't counted, and the page says how many.
- A refund is taken off the spending of its category. A plan that starts from a period in which more came back than was spent starts at zero there.
- Transfers don't count. Savings are compared with how the account's balance changes, whatever changes it; the account must have the forecast's currency. Savings on an account the viewer can't see are planned but not compared.
- Ahead or behind: the plan up to today, with the running part counted by its days.
- Real amounts come per month; the page adds them up to parts, and shows every month with the part's plan shared evenly.
