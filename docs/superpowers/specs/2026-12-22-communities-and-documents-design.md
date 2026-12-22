# Communities that own things, and documents: design

Status: approved by the owner on 2026-12-22.

## Why

A community today is a circle of people someone shares with. Every record still belongs to a person: whoever created the joint account keeps it after leaving, and deleting a community deletes the lists shared with it. Groups that outlive their members (a household, a club, a shared cabin, a building) need to own their money, things and papers.

The same design must feel right for two people in a flat. Everything beyond "we share this" is optional and stays out of sight until used.

## Goals

- A community owns accounts, planned costs, assets, items, lists and documents, and has its own page.
- People inside a community can form **groups** that see their own part plus what is common.
- Costs can be divided fairly and everyone sees what they owe and why.
- Documents: files and written pages, attached to what they are about, found again by search, with dates that remind.

## Non-goals

Statutory bookkeeping for associations, voting, chat, collaborative live editing, electronic signatures.

## Anti-goals

- A couple having to think about groups, keys or dues.
- A community gaining sight of anything personal that nobody put into it.

## 1. Ownership

A record has one of three homes:

| Home | Who decides | When someone leaves |
|---|---|---|
| Personal | the person | unchanged |
| Personal, shared with a community | the person; members see or use it | it leaves with them |
| The community's own | the community's owner and admins | it stays |

- In the database: `owner_id` null and `community_id` set means the community owns it. The creator is kept for information only and has no extra rights.
- "Shared" stays, because sharing a salary account must not give it away. New records made on a community's page belong to the community; elsewhere the form asks as today.
- **Hand over**: a person can give a record to the community. It can't be taken back, and the app says so first. Existing records stay as they are until someone does this.
- The role *owner* can be passed on. The last owner can't leave without passing it on.
- A community can be deleted only when it owns nothing, or after a second confirmation that lists what will be lost. Today's silent deletion ends.

**Per-entry privacy** stays for personal and shared accounts. On an account the community owns, owner and admins always see the details, because they answer for its money; an author can still hide details from ordinary members.

## 2. Groups

A group is some of the community's members, with a name: an apartment, a family, a team, "the kids". The community chooses the word for them ("Apartment", "Family", "Group"). A person can be in several.

Each record the community owns says who sees it:

- **Everyone** in the community (the default),
- **One group** and the community's owner and admins,
- **Owner and admins only**.

So a resident who signs in sees the common things and their own apartment, never a neighbour's. A household has no groups and never meets this choice.

## 3. Dividing costs

- A cost of the community, one-off or repeating, can be divided between members or groups: equally, by number of people, by size (such as square metres), or by fixed shares or percentages. These keys are values on the group or member, editable by admins, and changes apply from a date on.
- Dividing creates what each one owes, with the calculation shown. Rounding cents go to the largest share, so parts always add up.
- Paying it back is an entry on the community's account, matched to the group. Each group sees its balance; admins see all.
- Amounts owed appear in each person's Planned. Payment slips for them can come later (we already read UPN QR; writing one is a small step).
- A reserve fund is simply a community account with a planned contribution.
- The existing `entry_splits` (shares per person on an entry) is replaced by this, not kept beside it.

## 4. The community's page

Overview (balance, what is due, what each owes, documents that expire), Money, Things (assets, items, lists), Documents, People (members, groups, roles). Empty sections explain themselves in one line. Finance, Inventory and Overview keep showing everything together and can be filtered by community.

## 5. Documents

**Documents is a module of its own in the left menu**, beside the Documents section on a community's page and the documents shown on each record.

- Sections on top: All documents, Expiring, Pages, Bin.
- A table with title, type, belongs to, attached to, valid until, changed; sortable, with a preview beside it.
- Filters that combine: text (title, party, notes, tags and contents), type, tag, whose (only me, a community, a group), attached to, valid or expired, date range, file or page. The filter is in the address, without names or text of documents, so it survives a reload.
- Several files can be dropped in at once and sorted afterwards.
- On phones it is in the account menu, and Scan in the + menu can save a photo as a document.

A document is a **file** (PDF, image, Office file) or a **page** written in cTrack (house rules, how to bleed the radiators, meeting minutes).

- Title, type (an editable list with suggestions: contract, invoice, warranty, insurance, minutes, instructions), other party, notes, tags.
- Dates: valid from, valid until, notice period. They appear in Planned as reminders, and later in the calendar (#26).
- Attached to any number of accounts, entries, planned costs, assets or a community. The attached record shows its documents.
- Same homes and visibility as every other record.
- **Versions**: a new file or an edited page adds a version; older ones stay readable. Deleting goes to a bin for 30 days.
- **Search** over title, party, notes, tags, page text and the text inside PDFs. Photos and scans become searchable later through the receipt agent.
- Pages are Markdown with a simple editor. No raw HTML.
- The receipt photo behind an entry can be kept as a document instead of being deleted after 30 days.

### Storing files: approaches

| | How | For | Against |
|---|---|---|---|
| A | In the database, like receipt photos | Row-level security covers the content too; one backup | The database grows fast; restoring takes long |
| **B (proposed)** | Encrypted files on the server's disk, details in the database | Simple, no new provider; the disk or a copied file alone is useless | Two things to back up together |
| C | Object storage (S3) | Grows without limit | Another account, cost and party; more to set up |

B sits behind an interface, so C can be added later. Every version has its own random key; the keys are stored encrypted with a server key that is kept outside the database and outside its backup. File names on disk are random. This protects against a stolen disk or backup, not against someone who controls the running server; that needs end-to-end encryption (#19), which the version keys prepare.

### Safety

- The API checks access through row-level security before opening a file. No public links.
- Accepted types by content, not by name; 25 MB per file and a quota per person and community, both adjustable.
- Files are sent as downloads; previews only for images and PDF, isolated from the app. Nothing in a file is ever run. Text is extracted in the worker with time and memory limits.
- The admin console sees counts and sizes, never names or contents. Titles, parties and contents are never logged.

### Backups come first

Uploading is switched on only when a backup that includes the files has succeeded, or an admin has explicitly accepted going without. The restore is part of the guide and tested in CI.

## Approaches considered for communities

- **A. Real ownership plus groups (proposed).** One rule set for every kind of community. Touches the access rules of every shared table once.
- **B. Keep sharing, add a page that collects what is shared.** Fast, but things still leave with people, and residents can't be told apart.
- **C. A separate building module.** Good for buildings, useless for clubs and cabins, and a second set of access rules to keep safe.

## Order

1. Ownership, handing over and the community's page.
2. Backups, then documents: files with links, dates, versions and search; pages.
3. Groups and who sees what.
4. Dividing costs and balances.

Each is its own plan and pull request with privacy tests: a stranger, a member of another group, a viewer, and someone who has left must each see exactly what the tables above say.

Access checks for groups touch every query. They go into the same two database functions all shared tables already use, so a table can't forget them.

## Effects on other plans

- Federation (#15): a community still lives on one instance. Groups and ownership are attributes of the community and travel with it.
- General ledger (#55): a community's books are its own accounts; the generated ledger works per person and per community.
- Item lines and tax (#54) and projects (#56) are unchanged; a project can belong to a community.
