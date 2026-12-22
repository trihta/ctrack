# New layout and proper accounting: design

Approved by the owner on 2026-12-22 (mockups on the canvas "ctrack UI mockups", option A for the ledger).

## Why

The app should feel like accounting software without scaring anyone off. Personal settings and app settings were mixed, lists could only be added to, and the books missed prices per item, tax, planned costs and projects.

## Stages (each its own pull request, in this order)

1. **Layout and lists** (#52, #53 in part, #60): modules left, sections on top, account menu, logo A, Consumables, editable lists, ledger with running balance, communities on the overview, admin console in the same look.
2. **Item lines and tax** (#54): price each, category and tax rate per line, also on manual entries. Lines add up to the paid total. Tax is part of the cost, shown for information. Rates are an editable list, not fixed in code.
3. **General ledger and T-accounts** (#55): see below.
4. **Planned costs, liabilities and projects** (#57, #56): one-off and repeating planned costs, loans with instalments; a project collects entries, planned costs, shopping lists and assets across accounts.
5. **Asset types and shopping lists** (#58, #59): tangible or intangible, several named lists; units and asset types become editable lists too.

## Ledger: approaches considered

- **A. Generated (chosen):** debit and credit lines are derived from entries, their lines and opening balances. Always balances; storage and privacy rules stay as they are; no hand-written journal entries.
- **B. Stored postings:** full double entry. Allows manual journals, but rewrites the ledger core and its row-level security and makes entry harder.
- Later, a per-user PRO mode (#61) may add stored manual postings on top of A.

## Rules

- What a viewer may not see stays hidden in every new view. Generated lines read through row-level security; hidden counterparts are shown as one "Not visible to you" amount so totals still balance.
- New tables need RLS, policies, grants and a privacy test. Nothing for `ctrack_admin`.
- Menus list only what works. A module or section appears when it is built.

## Non-goals

Tax returns, reclaiming VAT, statutory bookkeeping.
