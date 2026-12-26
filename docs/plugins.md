# Plugins
Summary: Extras that not everybody needs, all built alike. A plugin is a description (`plugin.json`) and a container, or a program on the person's own computer, that is only asked. The admin installs it in the console, each person switches it on. Talerino works without any.
Code: plugins/, src/Ctrack.Plugins/ (description, parts of a page, checks), src/Ctrack.PluginKit/, src/Ctrack.Plugin.Example/, src/Ctrack.Api/PluginEndpoints.cs, src/Ctrack.Api/PluginPages.cs, src/Ctrack.Api/SourceEndpoints.cs, src/Ctrack.Core/PluginClient.cs, src/Ctrack.Worker/PluginSources.cs, db/migrations/0043_plugin_sources.sql, web/src/sources.tsx, db/migrations/0042_plugin_records.sql, web/src/pages/PluginPage.tsx, web/src/plugins.ts, src/Ctrack.Admin/Pages/Plugins.cshtml, db/migrations/0041_plugins.sql, deploy/start-stack.sh, deploy/plugins.test.sh, web/src/pages/Plugins.tsx
Related: superpowers/specs/2026-12-25-plugins-design.md, decisions/0010-plugins.md, bank-plugin.md (the first one), admin.md, security-privacy.md
Last updated: 2026-12-25

## State

Built: descriptions, installing and removing, switching on for oneself, pages drawn by Talerino, data that Talerino keeps, dates in the calendar, sources that enter payments, storage of its own, running on a person's computer, the example, the bank, the tests every plugin passes. A card on the overview comes when a plugin needs it.

## plugin.json

`plugins/<id>/plugin.json`, read when Talerino is built; a mistake or an unknown field stops the build's tests. `src/Ctrack.Plugins/Plugin.cs` is the definition.

| Field | |
|---|---|
| `contract` | version of the interface, now 1 |
| `id` | small letters and digits; also the name of the folder and of the service `plugin-<id>` |
| `name`, `about` | in every language of the app |
| `runsOn` | `server`, `computer` (a person's own), or both |
| `may` | rights from `Plugin.Rights`. The person agrees to them; a plugin that wants more after an update asks again |
| `hosts` | whom it talks to outside. Empty: it has no way out |
| `pages` | up to 5: `id`, `title`, `place` in the menu (`Plugin.Places`; `settings` is opened from the page Plugins), `kinds` of records it gets and may write, `shared` when a community can have it too |
| `storage` | left out: Talerino keeps its data. Otherwise `why`, see below |
| `toTry` | not for daily use |

## Rules

- A plugin never gets the database, a password of the server, or another plugin's network. It is only asked and only answers.
- What isn't in the description doesn't happen. A new right is added to `Plugin.Rights` for all plugins, with texts in the console and in the app (`web/src/pages/Plugins.tsx`).
- **Storage of its own only for what would be a disaster in other hands**, like keys to banks. It is encrypted, in no backup, and opens only with two parts: the plugin's and one per person in Talerino's database. So Talerino can't look inside, and *Delete* in the console makes it noise at once.
- Its pages are made of Talerino's parts. No script of a plugin runs in the browser.

## A page

Talerino asks `POST /v1/ask` with an `Ask`; the plugin gives back an `Answer` (`src/Ctrack.Plugins/Page.cs`).

- **To look:** the answer is a page made of parts: `text`, `facts`, `cards`, `table`, `bars`, `actions`, `copy`, `file` (a small text to download), `steps`; buttons that ask the plugin, open a form or lead to one of its hosts; forms with `text`, `long`, `number`, `money`, `date`, `choice`, `check`. Texts are plain. The plugin says what, Talerino decides how it looks, how amounts and dates are written, and how it all fits on a phone. Looking never changes anything.
- **Something was pressed:** the answer says which records to keep and delete, a word about it, or a problem, which is shown where the person typed. Talerino saves, then asks for the page again.
- **Sending the person elsewhere** (`Go`, to one of its hosts): `Ask.Address` is where they come back to. `code`, `state` and `error` behind it then arrive as the deed `back`, and are taken out of the address at once.
- `Check` refuses whatever goes beyond the description: unknown parts and fields, links elsewhere, kinds of records no page names, sizes. Nothing of a refused answer is shown, saved or logged.
- A plugin learns the day, the language, whether the person may change something, and the page's records. **Not who asks.** It keeps nothing between two questions, apart from storage of its own.
- A part that is missing is added to `Page.cs`, `Check` and `PluginPage.tsx`, for all plugins.

## Its data

What may be empty needs a default in the plugin's own type: empty fields are left out when a record is written. `plugin_records`: kind, key and a JSON object of up to 20 KB, of a person or of a community, at most 10,000 each. Members of a community change its records, viewers look, as everywhere. They are in the person's backup, and go with *Reset my data*, *Delete account*, the community, or the plugin. The kind `date` (`{"on", "title"}`) shows in the calendar, if the person allowed it.

## Sources: entering payments

For plugins with the right `add:entries`. The plugin says which real accounts it can read (`Sources` in an answer); **Talerino draws the rest on the plugin's page**, the same for each: which account here a source belongs to, how it is doing, *Update now*, *Disconnect*.

- A source is a row in `integration_connections` with `plugin` and `source_ref`, the plugin's own name for it, which must stay the same. One source per account here, and one account per source of a person (unique indexes). Two people can each connect the same joint account at the bank to different accounts here; its payments then count twice in what both see. The form says so. Talerino can't notice it without telling one of them what the other has connected. `app.source_bound()` tells everybody on the account that something feeds it, not what.
- Same currency; not loans; only where the person may add entries.
- The worker reads twice a day (`SourceSchedule`, `app.queue_source_reads()`): the question `Read` with the source and the day to start from, two weeks before the last time. The lines go through the same import as a bank file, so what is known by its reference is left out, and what was typed by hand is recognised (import-export.md). `import_staging` keeps references only. *Update now* at most every two hours.
- **What isn't certain is never guessed.** A line that could be an entry already, that could be half of a transfer, or in another currency waits as `ask` in `import_staging` (`GET /api/sources/lines`, `POST /api/sources/lines/{id}`): same, transfer, new or not entered. Only its owner sees it. An entry typed by hand is taken for the same only when both say with whom and every word of the shorter name is in the other (`Found.Sure`); amount and day alone are not enough. A bank's fee or an odd name asks once more than needed; that is on purpose.
- Trouble is a fixed word (`Check.Troubles`). `expired`, `gone`: waits for the person. `amounts`: an amount that hundredths can't hold; nothing of that reading is taken. `busy`: six hours. `away` (their computer is off): an hour, or as soon as it is back. Anything else: three hours.
- The source's **booked** balance is kept with the day it is of (`source_balance_on`), and compared with the account on that day (`app.balance_on`), whatever time zone the browser or the worker is in. Available and expected amounts are never used, nor a closing balance that doesn't say of which day it is; then there is no comparison. A difference is shown, never repaired silently: *Match the bank balance* moves the opening balance (`app.match_source_balance`, owner only, not while payments wait). When binding, the person can ask for that once, after the first payments are in.
- Nothing is read while the plugin is switched off, for everybody or for the person, or while the account is disabled. Unbinding and binding again enters nothing twice.

## Storage of its own

`app.plugin_boxes`: the number of the person's box and 32 random bytes, their part of what opens it, made when they first use the plugin on the server. Both go with every question (`Ask.Storage`). The plugin's part is a file, `secrets/plugin-<id>.key`, made by `deploy/ensure-settings.sh` and mounted into its container alone; its volume is `plugin-<id>` at `/data/plugin`. Neither is in a backup. Deleting the row makes the box noise; `Ask.End` then has the plugin clean up.

## On a person's own computer

- The person chooses when switching it on (`plugin_people.runs`). It can't be moved, only removed and set up anew.
- A program `ctrack-<id>` is paired with a code (15 minutes, once) and gets a token (`ctrp_…`); `plugin_computers` has only hashes. One computer per person and plugin.
- Nothing listens at home. The program asks `/agent/plugin/next`, which the server holds open for up to half a minute; a question is a row in `plugin_questions`, and so is the answer (`/agent/plugin/answer`) until it is read, usually less than a second. Only the person's own connections see them; the console has nothing on these tables. It gets no `Storage`: it has its own.
- Its builds are in `compatibility.json` as `<id>-agent` (versions.md). It reads questions with `Wire.Newer`, because the server can be newer.
- *Turn off*: the program waits. *Remove my data*, or a server that was restored from an older backup: it is told `disconnected`, stops, and **keeps what it has**. Only the person deletes that, on the computer. Pairing again goes on with it.
- Questions and answers are deleted with the pairing, after 15 minutes by the worker, and are in no backup of the server (`SystemBackup.cs`, `backup.sh`).

## Life of a plugin

A release puts every plugin's container on the server, stopped (`deploy/start-stack.sh`); running ones get the new version and go on. In the console, *Install* starts it, *Turn off* stops it, *Uninstall* stops it and keeps or deletes its settings and data. What it entered into accounts always stays. For a person, *Turn off* is a pause, and *Remove my data* deletes records, sources and storage. The Docker gate can start and stop `plugin-…` only; it can't make a container.

## A new plugin

1. Copy `plugins/example` and `src/Ctrack.Plugin.Example`; write the description.
2. A service `plugin-<id>` in `deploy/docker-compose.yml` with `<<: *plugin`, on its network `plug-<id>`, which the API and the worker join too; `plug-<id>-out` when it has hosts. With storage of its own: a secret and a volume as `plugin-bank` has, and its id in the loop of `ensure-settings.sh`.
3. Its project in `ctrack.slnx`, `ci.yml` and `release.yml`.
4. Its `IPlugin` into `PluginRules.Every` (`tests/Ctrack.Tests/PluginPageTests.cs`) with a few records: every page is asked for in every language, empty and used, for people who may and may not change something, and everything on it is pressed.
5. `bash deploy/plugins.test.sh` compares the stack file with the description; `PluginTests` checks the description.
