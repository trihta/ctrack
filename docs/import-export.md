# Import and export
Summary: Every list can be saved as Excel or CSV and filled from such a file; the ledger also takes bank statements (CAMT.05x, MT940, OFX). Everything is shown before it is saved, nothing is entered twice, and an import can be undone.
Code: src/Ctrack.Core/Import/ (reading and matching), src/Ctrack.Core/LedgerImport.cs, src/Ctrack.Api/ListDefinitions.cs, ImportExportEndpoints.cs, db/migrations/0034_import_export.sql, web/src/ImportExport.tsx
Related: integrations.md, security-privacy.md, frontend.md
Last updated: 2026-12-23

The full copy of a person's data (Profile) is something else: ExportEndpoints.cs, backups.md.

## Lists

- One definition per list in `ListDefinitions.cs`: its columns, their types and other names (English and Slovenian), and the SELECT. `POST /api/export/{list}` gets the ids the page shows, so the file has the same rows in the same order. In Excel numbers and days are real ones; a CSV has the person's decimal sign, `;` with a comma, and a byte order mark.
- Import adds rows and never changes any. A row like one that is there is marked "Already exists" and left out. The columns are those of the export; those that are worked out are ignored.
- A new list: a definition, a branch in `app.import_known` (like one that is there, what will be different, why not) and in `app.import_list` (the INSERT), its table in `app.import_mark`, and `useImportExport` on the page.
- One project's lines and one forecast's rows belong to a record (`into`); a forecast has a column for each period.

## Reading a table

`TableReader` finds the headings (banks write other lines above them), which column is what, and how days and amounts are written, judged by the whole column. When everything can be read in two ways (03/04/2026, 1.234) it asks. What the person says is kept for files with the same headings (`import_memory`, a hash of the headings). A cell that can't be read is a reason at its row, never a zero.

## Bank statements

- `BankFile`: CAMT.053, .052 and .054 in all versions, MT940 (`?20` pieces, SEPA marks, `/TAG/` pieces, free text as Slovenian banks send it), OFX 1 and 2. Only booked lines; expected ones are shown and left out. Several payments booked as one are parted when the bank says how much each was.
- A line's name is the bank's own reference, or, where there is none or it isn't unique, a hash of day, amount, text and a number for equal ones (`h:…`). `bank_refs` keeps it for each account with the entry it stands for. An entry deleted here keeps its reference without an entry, so it is shown as deleted and doesn't return by itself.
- `BankMatch` decides, for files and for bank connections: imported before; deleted here; **the same** as an entry (same amount, up to 5 days apart; proposed up to 3 days when no other could be meant and the names don't contradict each other); the **other half of a transfer** (the opposite amount on another own account; proposed only when the account number is known to be one's own); or new. What isn't clear is left out until the person decides: at the row of a file, or under *Payments to review* for a bank connection. An entry that stands for one line of a source never stands for a later one of the same source, so equal payments stay two.
- "The same" only links the reference; the entry stays as it is. The other half turns the payment into a transfer.
- The number of an own account is remembered with the first statement (`import_memory`), privately.
- The balance in the statement is compared with Talerino's on that day after the import. A difference is shown, never corrected.
- The contact is found by the beginning of the bank's text; the category is the contact's usual one, else that of the last entry with this name.

## Saving and undoing

`app.import_entries` and `app.import_list` save all rows or none, as the person. `imports` and `import_rows` keep what was made with a mark of how it was. `app.undo_import` removes what has neither changed nor been used since (a receipt, a project, a planned cost) and names what stays.

## Limits

10 MB and 20 000 rows; an Excel file may unpack to 100 MB. XML without DTDs, nothing fetched. The file is read in memory and forgotten; its name never reaches the server. Texts that start like a formula get an apostrophe in CSV and are marked as text in Excel. 20 000 entries take about a minute to save.

## Not built

Changing rows by import; the old .xls format; ZIP files of several statements.
