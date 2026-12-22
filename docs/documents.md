# Documents
Summary: Files kept with what they are about: contracts, invoices, warranties. Row-level security decides who sees one; the files are encrypted outside the database, each with its own key.
Code: db/migrations/0020_documents.sql, src/Ctrack.Core/FileVault.cs, src/Ctrack.Api/DocumentEndpoints.cs, src/Ctrack.Admin/Pages/Files.cshtml, web/src/documents.tsx, web/src/pages/Documents.tsx
Related: security-privacy.md, sharing.md, backups.md, operations.md
Last updated: 2026-12-23

Designs: superpowers/specs/2026-12-22-file-storage-design.md and 2026-12-22-communities-and-documents-design.md (section 5).

## Switching it on

Two things must be true before anyone can add a file; the app says which one is missing.

1. **The server has a key**: `CTRACK_FILES_KEY` in `/opt/ctrack/.env`, 32 random bytes in base64. New servers get one from the first-boot script. On an existing one: `echo "CTRACK_FILES_KEY=$(openssl rand -base64 32)" >> /opt/ctrack/.env`, then `docker compose up -d`. **Copy it to your password manager.** Without it nobody can open the documents, not from a backup either. Never change it once files are stored.
2. **A backup of the server has included the files**: any successful one made since this version, even while there were no files yet (`system_backups.with_files`). Or an admin accepts the risk under Documents in the console.

## How it works

- `documents`: title, type, other party, note, tags, valid from and until, days of notice. Homes and sharing like every shared record (sharing.md).
- `document_versions`: one row per stored file, never changed. A new file is a new version; older ones stay readable.
- `document_links`: attaches a document to accounts, entries, planned costs, assets and projects. A link is visible only to someone who may see both sides; for an entry that means its details.
- **Bin**: deleting moves a document to the bin, visible only to its owner (or the community's owner and admins). After 30 days it is deleted.
- **Dates**: Expiring sorts by the day something has to be done (end minus notice). The Overview tells 30 days ahead.
- **Limits**: 25 MB per file and 2 GB per person, set in the console. They count for the document's owner, or for the community that owns it (each has the same space), with older versions and the bin. One upload at a time per person, and none when the disk would have less than 1 GB free (`Files:KeepFreeMegabytes`).
- Types are recognised by the first bytes, not by the name: PDF, pictures, Office files, text, ZIP. Only PDF and pictures are shown by the browser; everything else is a download, so nothing in a file runs in the app.

## Storing

- An upload is the request's whole body, with the name in a header, so it is encrypted while it arrives and never lies readable in a temporary file. Names never appear in addresses.
- `FileVault` encrypts in chunks of 64 KiB with AES-256-GCM. A chunk's number, whether it is the last, and the file's storage key are authenticated, so a file that was changed, shortened or exchanged is refused.
- Each file's own key is in the database, wrapped with the server's key. The disk alone, or the database alone, gives nothing away. Whoever controls the running server can read files; only end-to-end encryption would change that (#19).
- `IFileStore` is the only thing that knows where files lie. Today that is `DiskFileStore` on the volume `files`. S3-compatible or blob storage would be another implementation, with its name in `document_versions.store`.
- Order: file first, then the row. `FileTidying` (in the API, daily) deletes files without a row that are older than a day, but none while a backup is being made, and logs how many documents have no file or were stored with another key.

## Not built yet

Pages written in cTrack, search inside PDFs, keeping a receipt photo as a document, other stores than the disk, moving files between stores.
