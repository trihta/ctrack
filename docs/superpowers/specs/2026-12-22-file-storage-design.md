# Where documents are stored
Status: direction agreed with the owner on 2026-12-22 (chat): the server's disk first, blob or S3-compatible storage possible later
Date: 2026-12-22

Belongs to Documents (2026-12-22-communities-and-documents-design.md, section 5; #75, #25). It replaces the note in #25 that files go to object storage from the start.

## Decisions

- **One small interface** in the API: save a stream, open a stream (also a part of it), delete, exists. The first implementation writes to a Docker volume. S3-compatible storage (Vultr, MinIO, AWS) and Azure Blob are further implementations; nothing else in cTrack knows which one is used.
- **The database is the truth.** A row per file version: random storage key, which store holds it, size, SHA-256, content type found from the bytes, original name. Owner, community and visibility stay in the tables with row-level security. A storage key says nothing about the person, the name or the type.
- **The store is recorded per file**, so two can be used side by side. Moving to another store is a background job that copies, verifies the checksum, switches the row, then deletes. It can stop and go on at any time, and can go back.
- **Encrypted before it is stored**, with a key per file that is wrapped by the server's key (AES-GCM in chunks, so parts can be read). A storage provider, or whoever copies the disk, sees neither contents nor names. The wrapped key leaves room for users' own keys (#19).
- **Always through the API**, never by public or signed links to the store: permissions are checked on every download. This costs the server's bandwidth; for a household that is nothing.
- **Order of writing**: file first, then the row. A nightly job deletes files without a row that are older than a day, and reports rows without a file.
- **Limits**: size per file and total per person, set in the admin console. Shown before an upload is refused.
- **Backups**: a user's copy holds their files with their names. The server's copy holds the encrypted files and the database that has their wrapped keys. The server's key must be in the owner's password manager, or a restored server can't open documents; the recovery check says so.

## Not now

Signed links, deduplication between users (it tells one person that another has the same file), a content delivery network.

## Open

- With object storage, whether the server's backup copies the files out of it as well or relies on the provider. Decide when the second store is built.
- Full copies grow with documents. When a full copy gets too large, backups fetch only files that the computer doesn't have yet; the SHA-256 per file makes that possible.
