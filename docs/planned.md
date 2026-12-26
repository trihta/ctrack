# Planned costs and bills
Summary: What is due: one-off and repeating costs, bills from payment slips, and loan instalments. Paying one writes the ledger entry and moves it to its next due date.
Code: db/migrations/0010_planned_costs.sql, 0018_ledger_integrity.sql, src/Ctrack.Api/PlannedEndpoints.cs, web/src/pages/Planned.tsx, web/src/planned.ts, web/src/bill.ts
Related: inventory.md, data-model.md, sharing.md, security-privacy.md
Last updated: 2026-12-26

## Data

Rows of `app.recurring_costs` with `kind = 'cost'`; `interval_unit` null means one-off. They follow the usual sharing rules (owner, or a community). Costs attached to an asset show up here too.

- `to_account_id`: a loan account without interest. Paying is then a transfer to it, and Planned shows the loan with its outstanding amount. Loans with a plan ([loans.md](loans.md)) bring their instalments themselves; they are no rows here.
- `iban`, `reference`: from a payment slip. Together with the amount they recognise the same bill, also after it was paid. Without a real reference (`SI99` or none) the due date must match too.
- `paid_on`, `paid_entry_id`: when a one-off was paid and by which entry. A paid one-off is inactive and no longer listed.

## Paying

`POST /api/planned/{id}/pay` writes the entry and advances the plan in one transaction. The caller sends the due date they saw; if it has changed (someone else paid), the answer is 409 and nothing is written. The entry's visibility is the account's default unless chosen. ctrack never moves money.

A cost due on the 29th, 30th or 31st is due on the last day of shorter months and returns to its own day afterwards: `due_day` keeps the day, set by a trigger from the date someone enters (0018); the API sends it, and `web/src/planned.ts` counts on from it. A loan can be paid from an account in another currency: then the form asks for what left the account and for what arrived (exchange-rates.md). Overdue counts every missed date of a repeating cost, not only the first.

Paying off a loan is no expense: the Overview shows loan payments beside the planned expenses, not in them.

"Next 30 days" starts today and has 30 days; "Next 12 months" ends the day before the same day next year. So a monthly cost due today counts once, or twelve times.

## Payment slips (UPN QR)

Standard: "Tehnicni standard UPN QR" of the Slovenian banks' association (ZBS), chapter 5: twenty fields, ISO 8859-2, version 15, with a control sum of the field lengths. The browser finds and reads the code when a photo is added; a slip's photo never leaves the device. A code with a wrong control sum, a photo without a readable code and PDF files are treated as receipts.

## Rules

- IBANs, references, names and amounts are never logged and never put into addresses (the app passes them in the page's state).
