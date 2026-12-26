# Documents
Summary: Files kept with what they are about: contracts, invoices, warranties. Row-level security decides who sees one; the files are encrypted outside the database, each with its own key.
Code: db/migrations/0020_documents.sql, 0024_documents_more.sql, 0031_project_flow.sql, src/Ctrack.Core/FileVault.cs, src/Ctrack.Api/DocumentEndpoints.cs, src/Ctrack.Admin/Pages/Files.cshtml, web/src/documents.tsx, web/src/pages/Documents.tsx, PageEditor.tsx, web/src/Preview.tsx, pdf.ts, Markdown.tsx
Related: security-privacy.md, sharing.md, backups.md, operations.md
Last updated: 2026-12-23

Designs: superpowers/specs/2026-12-22-file-storage-design.md and 2026-12-22-communities-and-documents-design.md (section 5).

## Switching it on

Two things must be true before anyone can add a file; the app says which one is missing.

1. **The server has a key**: `CTRACK_FILES_KEY` in `/opt/ctrack/.env`, 32 random bytes in base64. New servers get one from the first-boot script, older ones from their next release (`deploy/ensure-settings.sh`). It is in every backup too, as `files.key.age`, readable only with the recovery key. Never change it once files are stored: without it nobody can open the documents. If it is missing although documents are stored, a release stops and says so instead of making a new one.
2. **A backup of the server has included the files**: any successful one made since this version, even while there were no files yet (`system_backups.with_files`). Or an admin accepts the risk under Documents in the console.

## How it works

- `documents`: title, type, other party, note, tags, valid from and until, days of notice. Homes and sharing like every shared record (sharing.md).
- `document_versions`: one row per stored file, never changed. A new file is a new version; older ones stay readable.
- `document_links`: attaches a document to accounts, entries, planned costs, assets, projects, and lines and offers of a project (0031). A link is visible only to someone who may see both sides; for an entry that means its details, for a line or an offer the project. What the document is about can be deleted; the document stays.
- **Bin**: deleting moves a document to the bin, visible only to its owner (or the community's owner and admins). After 30 days it is deleted.
- **Dates**: Expiring sorts by the day something has to be done (end minus notice). The Overview tells 30 days ahead.
- **Limits**: 25 MB per file and 2 GB per person, set in the console. They count for the document's owner, or for the community that owns it (each has the same space), with older versions, the bin and the words found inside files. One upload at a time per person, and none when the disk would have less than 1 GB free (`Files:KeepFreeMegabytes`).
- Types are recognised by the first bytes, not by the name: PDF, pictures, Office files, text, ZIP. PDF, pictures, text and pages are shown in the app; everything else is a download. Nothing in a file runs in the app.

## Storing

- An upload is the request's whole body, with the name in a header, so it is encrypted while it arrives and never lies readable in a temporary file. Names never appear in addresses.
- `FileVault` encrypts in chunks of 64 KiB with AES-256-GCM. A chunk's number, whether it is the last, and the file's storage key are authenticated, so a file that was changed, shortened or exchanged is refused.
- Each file's own key is in the database, wrapped with the server's key. The disk alone, or the database alone, gives nothing away. Whoever controls the running server can read files; only end-to-end encryption would change that (#19).
- `IFileStore` is the only thing that knows where files lie. Today that is `DiskFileStore` on the volume `files`. S3-compatible or blob storage would be another implementation, with its name in `document_versions.store`.
- Order: file first, then the row. `FileTidying` (in the API, daily) deletes files without a row that are older than a day, but none while a backup is being made, and logs how many documents have no file or were stored with another key.

## Showing files

The panel shows the beginning, Open shows it all over the page. PDFs are drawn by pdf.js as pictures: scripts, forms and links in them do nothing. Its decoders, fonts and character maps come from this server (`/pdfjs/`, copied by a plugin in `vite.config.ts`). Only pages near the screen are drawn, so long files don't fill a phone's memory. The server never takes a file apart.

## Searching inside files

- Searching also finds words in the newest version of PDFs with text, of text files and of pages, without minding capitals and marks (`ciscenje` finds `čiščenje`). A scanned paper is a picture and has no words to find.
- The **browser** takes the text out of a PDF, right after adding it. For PDFs stored otherwise it happens while someone who may change them has Documents open. When the viewer can't be loaded, nothing is stored and it is tried again another time. It is stored once per version (`app.set_version_text`), up to 500 000 characters.
- The text is as private as the file: compressed and encrypted with a key made from the file's own (`text_sealed`), so the database can't search it. The API opens the texts the person may see, one by one, for every search. That is fine for some thousands of documents. One search looks at the newest first and stops after 5 seconds or 50 million characters; the page then says that not every file was looked into (header `X-Search-Incomplete`). The search words travel in the request's body, never in the address.

## Pages

Written in Talerino in Markdown and stored as a document `Title.md`, with sharing, links, bin and versions like any other. Every save is a version. A save names the version it was based on (`X-Base-Version`); if there is a newer one, it is refused and the person decides. HTML in a page is shown as text, and pictures from other servers become links, because loading them would tell that server who reads the page.

## Receipts

The photo of a receipt can be kept when it goes to the ledger, or from the scan as long as the photo exists (30 days). Settings > Defaults has the choice for all. It becomes a private document of its owner, attached to the entry, with `source = 'receipt'`. Those have a list of their own (Documents > Receipts); the main list leaves them out and only says when a search matches one. With an end date, like a warranty, they appear under Expiring too.

## Not built yet

Reading the words in scanned papers, other stores than the disk, moving files between stores.
