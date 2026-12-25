# 0010 Plugins as separate containers that are asked
Date: 2026-12-25. Status: accepted.

**Context.** Connections to outside services should be plugins: useful for some, not part of the core. The first one, banks, holds the most sensitive keys of the whole server.

**Options.** (a) A class inside the worker: least work, but the keys sit in a process that handles photos and other people's files and has a database role. (b) Assemblies loaded at runtime: other people's code with all rights of the worker. (c) A container of its own that calls cTrack's API with a token: it could write whatever the token allows. (d) A container of its own that is only asked and only answers.

**Decision.** (d). The plugin has no address, password or network of the database and can start nothing. cTrack asks for normalised lines and enters them as the person, through the pipeline that files use.

**Consequences.** The core works with no plugin. A plugin taken over can lie about its own data, not read or change anything else. Every plugin costs a container (about 60 MB) and a small interface, versioned by `contract`. There is no public plugin platform yet: a second plugin shows what is really common.
