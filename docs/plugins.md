# Plugins
Summary: Extras that not everybody needs, all built alike. A plugin is a description (`plugin.json`) and a container that is only asked. The admin installs it in the console, each person switches it on. cTrack works without any.
Code: plugins/, src/Ctrack.Plugins/ (description, parts of a page, checks), src/Ctrack.PluginKit/, src/Ctrack.Plugin.Example/, src/Ctrack.Api/PluginEndpoints.cs, src/Ctrack.Api/PluginPages.cs, db/migrations/0042_plugin_records.sql, web/src/pages/PluginPage.tsx, web/src/plugins.ts, src/Ctrack.Admin/Pages/Plugins.cshtml, db/migrations/0041_plugins.sql, deploy/start-stack.sh, deploy/plugins.test.sh, web/src/pages/Plugins.tsx
Related: superpowers/specs/2026-12-25-plugins-design.md, decisions/0010-plugins.md, admin.md, security-privacy.md
Last updated: 2026-12-25

## State

Built: descriptions, installing and removing, switching on for oneself, pages drawn by cTrack, data that cTrack keeps, dates in the calendar, the example, the tests every plugin passes. With the bank (design, step 3) come: entries through the import, a line on an account, storage of its own, running on a person's computer. A card on the overview comes when a plugin needs it.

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
| `pages` | up to 5: `id`, `title`, `place` in the menu (`Plugin.Places`; `settings` is opened from the page Plugins), `kinds` of records it gets and may write, `shared` when a community can have it too |
| `storage` | left out: cTrack keeps its data. Otherwise `why`, see below |
| `toTry` | not for daily use |

## Rules

- A plugin never gets the database, a password of the server, or another plugin's network. It is only asked and only answers.
- What isn't in the description doesn't happen. A new right is added to `Plugin.Rights` for all plugins, with texts in the console and in the app (`web/src/pages/Plugins.tsx`).
- **Storage of its own only for what would be a disaster in other hands**, like keys to banks. It is encrypted, in no backup, and opens only with two parts: the plugin's and one per person in cTrack's database. So cTrack can't look inside, and *Delete* in the console makes it noise at once.
- Its pages are made of cTrack's parts. No script of a plugin runs in the browser.

## A page

cTrack asks `POST /v1/ask` with an `Ask`; the plugin gives back an `Answer` (`src/Ctrack.Plugins/Page.cs`).

- **To look:** the answer is a page made of parts: `text`, `facts`, `cards`, `table`, `bars`, `actions`, `copy`, `steps`; buttons that ask the plugin, open a form or lead to one of its hosts; forms with `text`, `long`, `number`, `money`, `date`, `choice`, `check`. Texts are plain. The plugin says what, cTrack decides how it looks, how amounts and dates are written, and how it all fits on a phone. Looking never changes anything.
- **Something was pressed:** the answer says which records to keep and delete, a word about it, or a problem, which is shown where the person typed. cTrack saves, then asks for the page again.
- `Check` refuses whatever goes beyond the description: unknown parts and fields, links elsewhere, kinds of records no page names, sizes. Nothing of a refused answer is shown, saved or logged.
- A plugin learns the day, the language, whether the person may change something, and the page's records. **Not who asks.** It keeps nothing between two questions.
- A part that is missing is added to `Page.cs`, `Check` and `PluginPage.tsx`, for all plugins.

## Its data

What may be empty needs a default in the plugin's own type: empty fields are left out when a record is written. `plugin_records`: kind, key and a JSON object of up to 20 KB, of a person or of a community, at most 10,000 each. Members of a community change its records, viewers look, as everywhere. They are in the person's backup, and go with *Reset my data*, *Delete account*, the community, or the plugin. The kind `date` (`{"on", "title"}`) shows in the calendar, if the person allowed it.

## Life of a plugin

A release puts every plugin's container on the server, stopped (`deploy/start-stack.sh`); running ones get the new version and go on. In the console, *Install* starts it, *Switch off* stops it, *Uninstall* stops it and keeps or deletes its settings and data. What it entered into accounts always stays. The Docker gate can start and stop `plugin-…` only; it can't make a container.

## A new plugin

1. Copy `plugins/example` and `src/Ctrack.Plugin.Example`; write the description.
2. A service `plugin-<id>` in `deploy/docker-compose.yml` with `<<: *plugin`, on its network `plug-<id>`, which the API and the worker join too; `plug-<id>-out` when it has hosts.
3. Its project in `ctrack.slnx`, `ci.yml` and `release.yml`.
4. Its `IPlugin` into `PluginRules.Every` (`tests/Ctrack.Tests/PluginPageTests.cs`) with a few records: every page is asked for in every language, empty and used, for people who may and may not change something, and everything on it is pressed.
5. `bash deploy/plugins.test.sh` compares the stack file with the description; `PluginTests` checks the description.
