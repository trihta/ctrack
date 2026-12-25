# Cost centres
Summary: What something costs, such as the household, the car or the dog, whoever paid and from whichever account. A cost centre holds no money: the payment leaves the real account once and is only counted here. Slovenian: stroškovno mesto.
Code: db/migrations/0044_cost_centres.sql, src/Ctrack.Api/CostCentreEndpoints.cs, web/src/costs.tsx, web/src/pages/CostCentres.tsx, CostCentrePage.tsx
Related: data-model.md, sharing.md, projects.md
Last updated: 2026-12-25

## Data

- `cost_centres`: name, note, one currency, archived. Private, shared or a community's own, like everything else (sharing.md), but never shared on a single account: `shared_account_id` is there only so that the shared functions fit. The currency can't change while something is counted.
- `cost_centre_entries`: a payment and what of it counts. `amount_minor` null is all of it, and follows the payment when that is changed. A receipt can be split among several; what is left over counts nowhere.
- **Never more than was paid.** `app.check_cost_parts` checks it at the end of the transaction, also when the payment is changed, and locks the payment so that two people can't both take the rest. A payment that shrinks below its parts is refused; the form then saves the parts first.
- Expenses and income in its own currency, no transfers. Income counts against it, so a refund lowers what something cost.
- An expense that is counted here never becomes half of a transfer by itself when a bank statement is imported (`app.import_candidates`).

## Not an account, not a project

An account would hold the money a second time. A project has an estimate, a budget and an end; a cost centre just goes on. A payment can be in a project and in a cost centre: they answer different questions, and neither adds to the other.

## Who sees what

- Everyone who sees the cost centre sees date, amount and who paid (`app.cost_centre_spending`). Contact, category and account only for those who may see them anyway, and that it is a part of a bigger payment only for those who may see the payment. Others' categories show as "Not visible to you". The forms say so before saving.
- Only one's own payments can be counted, by whoever may edit the cost centre. Taking one out: whoever may edit it, or whoever paid.
- Someone who leaves the community leaves their payments counted: that is what it cost.
- Totals end today; what is dated ahead is listed and counts when its day comes. The average takes the full months since the first payment, within the 12 shown.

## How payments get there

The field *Cost centre* on an entry and on a receipt, or *Add payments* on the page, for several at once: one's own that count nowhere yet, such as what the bank brought in.
