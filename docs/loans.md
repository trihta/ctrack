# Loans
Summary: A loan account can have an interest rate and instalments. The plan is worked out from what is owed; paying an instalment writes a transfer for the debt and an expense for the interest.
Code: db/migrations/0028_assets_and_loans.sql, src/Ctrack.Api/LoanEndpoints.cs, web/src/loans.tsx, web/src/pages/Accounts.tsx, tests/Ctrack.Tests/LoanTests.cs
Related: planned.md, inventory.md, data-model.md, exchange-rates.md
Last updated: 2026-12-23

Design: superpowers/specs/2026-12-23-assets-and-loans-design.md

## Data

- **What is owed is the account's balance**, never a second number. Without terms a loan is an account like before.
- `loan_terms` (one per account): kind (`annuity`, the same instalment; `principal`, the same part of the debt), first due date and day, months, category of the interest, asset, usual paying account. `part_minor` is the instalment (or its part of the debt) in use, so that it doesn't change by a cent every month.
- `loan_rates`: % a year from a day on. `loan_payments`: which entries paid a due date.
- The plan itself is never stored: `app.loan_plan(account)`, from `app.loan_schedule`.

## Rules

- Interest of a month = owed x rate / 12, rounded once to the currency's smallest amount (a whole yen; hundredths otherwise, also where a currency has three decimals). The rate valid on the due date counts. A due day of 29 to 31 falls on the last day of short months.
- Instalment = owed x i / (1 - (1 + i)^-n); without interest owed / n. The last one takes what is left, so the plan ends at exactly 0.
- A new rate changes the instalment from the first due date after its start; the end stays. An instalment that would leave far more than usual for the end (somebody borrowed more) is worked out anew.
- Paying: `POST /api/loans/{id}/pay` with the due date the person saw; paid already is 409. More than the instalment pays off more and ends the loan earlier. The split can be corrected (`PUT .../payments/{due}`): what left the account stays.
- The two entries belong together: deleting one deletes the other, and the instalment is due again. When the loan's or the paying account goes with its community, what is left stays as it is.
- Extra repayment (`/repay`): only debt. Shorter loan (same instalment) or lower instalment (same end).
- Getting the money is no income: a transfer from the loan into an account, or only the debt when it went to the seller. The asset keeps its price.
- Interest counts as an expense on the day it is paid; what pays off the debt is a transfer. Interest is not among the costs of the asset, only beside them.
- Under Planned the next instalment stands like a bill (`series` has the amounts of the next year). It is changed only with the loan. An instalment planned by hand for the same loan is ended when the plan is made, and the page says so.

## Who sees what

Whoever sees the account sees the terms, rates and plan; who may add entries to it may change them. The entries of a payment follow their own rules: the interest is shown only to who sees the details of its entry, so neither one from an account that isn't shared nor one marked amount only is named, nor are the paying account, the asset or the category unless the person sees them anyway. Someone who can't see one of these doesn't remove it by saving the form.

## Not built

Counting days like banks do (hence the correction), fees, months without instalments, fetching Euribor.
