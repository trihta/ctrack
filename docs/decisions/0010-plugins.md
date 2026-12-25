# 0010 Plugins: described, only asked, drawn by cTrack
Date: 2026-12-25. Status: accepted.

**Context.** Connections and extras should be plugins. Without a common foundation each brings its own page, storage and rules.

**Decision.** (1) A description is the limit of what a plugin may do. (2) It runs in a container of its own that is asked and only answers. (3) Its pages are descriptions too, drawn with cTrack's parts. (4) cTrack keeps its data; storage of its own only with a stated reason, for secrets. (5) Containers come from the stack file and are started and stopped, never created, from the console. (6) Only our own plugins.

**Not chosen.** Pages in a frame or scripts of plugins (foreign look, or the person's whole session). Assemblies loaded into the worker (all its rights). A gate that creates containers (as good as root for whoever controls it). Plugins by others, which would need signing and review.

**Consequences.** Every plugin is on the server's disk even when nobody uses it. A page can only show what cTrack has parts for; a missing part is added once, for all.
