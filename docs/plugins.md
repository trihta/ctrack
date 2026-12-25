# Plugins
Summary: Extras that not everybody needs, all built alike. A plugin is a description (`plugin.json`) and a container that is only asked. The admin installs it in the console, each person switches it on. cTrack works without any.
Code: plugins/, src/Ctrack.Plugins/, src/Ctrack.Plugin.Example/, src/Ctrack.Api/PluginEndpoints.cs, src/Ctrack.Admin/Pages/Plugins.cshtml, db/migrations/0041_plugins.sql, deploy/start-stack.sh, deploy/plugins.test.sh, web/src/pages/Plugins.tsx
Related: superpowers/specs/2026-12-25-plugins-design.md, decisions/0010-plugins.md, admin.md, security-privacy.md
Last updated: 2026-12-25

## State

Built: descriptions, installing and removing, switching on for oneself, the example. Next: pages drawn by cTrack and storage in its database (design, step 2). Until then a plugin can't show anything.

## plugin.json

`plugins/<id>/plugin.json`, read when cTrack is built; a mistake or an unknown field stops the build's tests. `src/Ctrack.Plugins/Plugin.cs` is the definition.

| Field | |
|---|---|
| `contract` | version of the interface, now 1 |
| `id` | small letters and digits; also the name of the folder and of the service `plugin-<id>` |
| `name`, `about` | in every language of the app |
| `runsOn` | `server`, `computer` (a person's own), or both |
| `may` | rights from `Plugin.Rights`. The person agrees to them; a plugin that wants more after an update asks again |
| `hosts` | whom it talks to outside. Empty: it has no way out |
| `storage` | left out: cTrack keeps its data. Otherwise `why`, see below |
| `toTry` | not for daily use |

## Rules

- A plugin never gets the database, a password of the server, or another plugin's network. It is only asked and only answers.
- What isn't in the description doesn't happen. A new right is added to `Plugin.Rights` for all plugins, with texts in the console and in the app (`web/src/pages/Plugins.tsx`).
- **Storage of its own only for what would be a disaster in other hands**, like keys to banks. It is encrypted, in no backup, and opens only with two parts: the plugin's and one per person in cTrack's database. So cTrack can't look inside, and *Delete* in the console makes it noise at once.
- Its pages are made of cTrack's parts. No script of a plugin runs in the browser.

## Life of a plugin

A release puts every plugin's container on the server, stopped (`deploy/start-stack.sh`); running ones get the new version and go on. In the console, *Install* starts it, *Switch off* stops it, *Uninstall* stops it and keeps or deletes its settings and data. What it entered into accounts always stays. The Docker gate can start and stop `plugin-…` only; it can't make a container.

## A new plugin

1. Copy `plugins/example` and `src/Ctrack.Plugin.Example`; write the description.
2. A service `plugin-<id>` in `deploy/docker-compose.yml` with `<<: *plugin`, on its network `plug-<id>`, which the API and the worker join too; `plug-<id>-out` when it has hosts.
3. Its project in `ctrack.slnx`, `ci.yml` and `release.yml`.
4. `bash deploy/plugins.test.sh` compares the stack file with the description; `PluginTests` checks the description.
