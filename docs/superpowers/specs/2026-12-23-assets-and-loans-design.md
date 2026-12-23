# Asset values and loans with interest

Agreed with the owner on 2026-12-23. Goal: right figures by the usual accounting rules, with as few questions as possible. Not goals: tax depreciation, fetching Euribor, a history of values.

## Assets: "How does its value change?"

| Choice | Stored | Value today |
|---|---|---|
| Stays the same (default) | `manual` | the last value entered, else the price |
| Loses value evenly | `linear` | from the start value to the end value over the months of use, never below the end value |
| Changes by % a year | `yearly`, `yearly_change numeric(6,3)`, -100 to 100 | start value x (1 + rate) ^ (whole months / 12) |

- Start: price and purchase date. Once a value of a day is entered (an appraisal), that value and day. With `linear` the end of use stays where it was, so the rest is spread over the months that are left.
- Bought in the future: the price. Whole months count (14 March to 13 April is none). Rounded once, at the end.
- Existing assets keep their value: `none` shows no value as before, `linear` stays, no asset gets a % by itself.
- Cost per month = value lost per month + other costs per month.
  - Value lost: `linear` (start - end) / months of use while in use, 0 after; `yearly` with a loss: the loss of the last 12 months / 12; else 0.
  - Other costs: attached costs less refunds of the last 12 months, divided by the months owned in them (1 to 12).
  - A gain is never set off against costs. It is its own line: "Gained since bought".
- Form: price, date, the question; months or years and "worth at the end" (default 0) only for evenly; the percentage only for %. "Worth today" is a field of its own with a date.

## Loans

A loan account can have terms. Without them it works as before.

`app.loan_terms` (one per account): instalment kind (`annuity` default, or `principal`: equal principal, falling instalment), first due date, due day, months in all, interest category, asset (optional), paying account (optional).
`app.loan_rates`: account, valid from, yearly rate in % `numeric(7,4)`, 0 to 100. One row = fixed; more rows = changes.
`app.loan_payments`: account, due date (unique per account), principal entry, interest entry.
Rights are those of the account: whoever sees the account sees them, owner and editors change them.

### Rules
- **What is owed is the account's balance in the ledger**, never a second number. The plan always starts from it.
- Interest of an instalment = owed x rate / 12, rounded half up to the currency's smallest unit. The rate valid on the due date applies. A due day of 29 to 31 falls on the last day of short months and returns.
- Annuity = owed x i / (1 - (1 + i) ^ -n), with rate 0 owed / n. The last instalment takes what is left, so the plan ends at exactly 0.
- A new rate: the same end date, a new instalment from the first due date on or after the day it starts.
- The form asks for years OR the instalment. From the instalment the number of months follows; an instalment that doesn't cover the interest is refused with a clear text.
- **Existing loan**: what is owed today, next due date, and years left or the instalment. Interest paid before is not known and not claimed ("since you added it here").
- **Paying**: one confirmation, one amount. In one transaction it makes a transfer for the principal and an expense for the interest in the chosen category, and moves the plan on. The split can be corrected to match the bank's letter (banks count days differently). Different currency: what left the account is asked, as elsewhere. Paying the same due date twice is refused. Deleting one of the two entries deletes both, after saying so.
- **Extra repayment**: principal only, on any day. The person chooses "shorter loan" (same instalment, fewer months) or "lower instalment" (same end).
- **Getting the money** is not income. Either it arrived in an account (a transfer from the loan), or it went straight to the seller (the loan is linked to the asset; the price stays the asset's price and no entry is made in an account), or it is an existing loan (opening balance).
- Interest is an expense in cash flow and forecasts, on the day it is paid. Principal is a transfer. On the Overview instalments due are the figure beside planned expenses, not in it.
- The due instalment shows under Planned like a bill and is paid there; it is made from the plan and can't be edited there.
- An asset with a loan shows value, owed and what is yours (value - owed). Interest is not part of the asset's cost, but is shown beside it.

### What is shown
On the account: owed now, next instalment (interest and principal), interest paid, interest still to come, last instalment. "Show the whole plan" opens the table. Nothing else unless asked for.

### Tests that must exist
Known schedules (100 000, 3 %, 240 months: 554.60 a month; 0 %; 1 month; currencies with 0 and 3 decimals), plan ends at 0 for random loans, sum of principal = owed, rate change in the middle, both kinds of extra repayment, months from instalment and back, 31st of the month, correcting a split, paying twice, deleting a half, roles and other users (privacy test for every table), figures on Overview, forecast and net worth before and after getting a loan and paying, asset values for each choice incl. appraisal and future purchase.
