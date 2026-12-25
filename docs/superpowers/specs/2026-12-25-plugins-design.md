# Plugins: design
Agreed with Tilen on 2026-12-25: cTrack draws the pages; only our own plugins for now; a plugin that guards something critical may have storage of its own.

## Why
Without a foundation every new connection brings its own page, tables and rules, and cTrack becomes inconsistent. The core stays complete without any plugin.

## What a plugin is
- A folder `plugins/<id>/` with `plugin.json`, a container that is only asked and only answers (ADR 0010), and texts in every language of the app.
- **The description is the limit.** What it may read, what it may add, which hosts it talks to, where its pages stand, whether it has storage of its own. Checked when cTrack is built and when a call is made; what isn't in it doesn't happen.
- It can run on the server, on a person's own computer, or either (the bank's key).

## Goals
1. Install, switch off and uninstall in the admin console; each person then switches it on for themselves and sees what it may do.
2. Pages, forms and cards look like the rest of cTrack, on phones too.
3. Backup, reset, delete account and sharing work for every plugin without its doing anything.
4. A plugin taken over can lie about its own data and do nothing else.

Not goals: plugins by other people, a shop, code of a plugin in the browser, a public promise about the interface.

## Approaches
| | Chosen | Not chosen |
|---|---|---|
| Pages | The plugin sends a description made of cTrack's parts; cTrack draws it | A page of its own in a frame: looks foreign, breaks on phones, needs strict walls. Its script in the app: has the person's whole session |
| Installing | All plugins of a release are on the server as stopped containers from the stack file; the console starts and stops them through the Docker gate | The gate creates containers: the right to create one is the right to everything on the server. A command on the server: not for people |
| Data | In cTrack's database, by person, under row-level security | Always in the plugin: every plugin would need its own backup, reset and deletion |

## Storage
- **Normally** cTrack keeps a plugin's data (step 2: `plugin_records`), so it is in backups and goes with *Reset my data* and *Delete account*.
- **Storage of its own** only when losing it to somebody would be a disaster, like keys to banks. The description says so with a reason, which the admin reads before installing. Rules: never in a backup; encrypted; opened only by two parts together, one with the plugin and one per person in cTrack's database. So cTrack can't look inside, and deleting the person's part makes it noise at once, also when the plugin doesn't run.

## Where a plugin can appear
Menu or settings page, a card on the overview, a line on an account, dates in the calendar, entries through the import. A new place is added to cTrack for all plugins, never for one.

## Steps
1. Description and its checks, Plugins page in the console, on and off for each person, the gate's start and stop, example plugin.
2. Pages drawn by cTrack, `plugin_records`, the tests every plugin has to pass.
3. The bank as the first plugin (PR #117: keys, reading and the program for the PC stay; the page and what is built into the API go).
4. Energy as the second. What both need alike moves into the common part.
