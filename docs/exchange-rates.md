# Exchange rates
Summary: The worker loads the European Central Bank's reference rates. The ledger stays in each account's currency; only totals are converted, when they are shown. A transfer between currencies carries both amounts.
Code: db/migrations/0021_exchange_rates.sql, 0023_currency_totals.sql, web/src/rates.ts, src/Ctrack.Worker/ExchangeRates.cs, `/api/rates` and `/api/reports/cashflow` in src/Ctrack.Api/LedgerExtras.cs, `/api/networth` in InventoryEndpoints.cs
Related: data-model.md, integrations.md
Last updated: 2026-12-23

Design: superpowers/specs/2026-12-22-exchange-rates-design.md

## Rates

- `exchange_rates`: currency, day, how much one euro was worth. About 30 currencies since January 1999. Public data; everyone signed in reads it, only the worker writes it.
- The worker asks for one public file (`eurofxref-hist.zip`) at start and every six hours, with If-Modified-Since. Nothing about users is sent. A file that can't be understood completely (a line cut off, a day still to come, a rate five times the one before) changes nothing; yesterday's rates go on being used. The admin console's overview shows the newest day.
- No rate on a day (weekend, holiday): the last one before it counts. `app.convert(minor, from, to, day)` goes through the euro and returns null without a rate.

## Rules for totals

- What there is now: the newest rate, entries up to today. Income and spending: the rate of each entry's day.
- Convert, add up, then round once. Never store a converted amount. Where the page adds up (forecasts), the API sends fractions of a cent.
- Null must not vanish in a sum: what has no rate is shown apart (`others`, `leftOut`). A rate that was more than ten days old on its day is named (`app.rate_is_old`); a day still to come uses the newest.
- A page that shows single accounts or entries keeps their own currency. The ledger with accounts in several currencies shows a sum per currency.

## Transfers between currencies

`amount_minor` left, `to_amount_minor` arrived. The trigger `check_entry_currency` demands it between currencies and refuses a different amount within one. The form suggests it from the rate of the day; what the bank really credited is what counts. When a community is deleted, the other side of a transfer keeps what arrived.

Between servers a transfer will carry both amounts, so instances never have to agree on a rate.

## Rolling back a release

The version before this one doesn't know `to_amount_minor`: it shows what left as what arrived, so accounts that received a transfer in another currency have a wrong balance there. Nothing stored is changed, and the figure is right again after the update.

## Elsewhere (0023)

- **Assets** add up in their own currency: purchase, attached costs and sale at the rate of their day (`app.item_costs`, with `left_out` and `old_rates`). The list of costs shows each as it was paid.
- **Receipts** keep their own currency (`receipts.currency`), the entry has the account's. Between two currencies the amount that left the account is asked for (`paidMinor`); the form suggests it.
- **Prices, waste, food spending, the personal inflation** are compared in the viewer's currency (`app.my_currency()`), from the currency of the receipt or the stock.
- **Planned costs** are added up on the Overview at the newest rate; payments without an amount or a rate are said. They have a currency: the loan's when they pay one off, else the one chosen. Paying from an account in another currency asks for what left it, and for a loan what arrived. Such a payment doesn't count as a project's spending, because a project adds up in one currency; the form says so.

## Not built

- Rates for currencies the ECB doesn't publish, cryptocurrencies, gains and losses.
