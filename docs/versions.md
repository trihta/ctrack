# Versions
Summary: Everything that is published (the server, Agent - OCR, Agent - Backup, Agent - Bank) gets the next number of one line, from 101. One file says which builds work together. Too old programs are told so and lose nothing.
Code: compatibility.json, src/Ctrack.Versions/, deploy/build-number.sh, src/Ctrack.Api/VersionEndpoints.cs, src/Ctrack.Admin/Pages/Versions.cshtml, db/migrations/0032_build_numbers.sql, tests/contracts/, tests/Ctrack.Tests/VersionTests.cs
Related: deployment.md, operations.md, receipt-agent.md, backups.md
Last updated: 2026-12-23

## The numbers

There is one line for everything: server 101, OCR agent 102, backup agent 103, server 104 ... A higher number is newer. Nobody types one: the workflow that publishes takes the next and makes a tag in git, `server-101`, `ocr-agent-102`, `backup-agent-103`, `bank-agent-105`. There never was an Agent - Bank 0.1.0: it stands for "any".

- The number is taken before building, because it is inside the program. If that run then fails, its number is left out. Gaps are normal.
- Running it again for the same commit keeps the number.
- Two runs at once can't get the same number: each first creates `refs/builds/<number>` in the repository, which only one can do (`deploy/build-number.sh`, tested by `deploy/build-number.test.sh`).
- Built by hand or in a pull request, a program says `dev`. That counts as newest.
- What was published before the numbers (`agent-v0.2.0`, `backup-v0.1.0-rc1` ...) stays as it is and keeps working. Those programs call themselves 0.1.0, 0.2.0 and 0.3.0; `before101` in the file puts them in order.

## Publishing

GitHub › Actions › Run workflow:

| What | Workflow | Then |
|---|---|---|
| Server | `release` | approve `production` |
| Agent - OCR | `agent`, tick *Publish it* | download it from Releases |
| Agent - Backup | `backup-agent`, tick *Publish it* | download it from Releases |
| Agent - Bank | `bank-agent`, tick *Publish it* | download it from Releases |

*Only to try out* makes a pre-release: Talerino tells nobody to update to it. If it is good, untick "pre-release" on its page under Releases; it needs no new build.

People are told about a new agent only after the next server release, because the server never looks on the internet: which agents there are is written into it when it is built. So publish agents first, then the server.

## What works together

This table is `compatibility.json`; a test fails if they differ.

| Program | Oldest that works | Recommended, and why | Oldest server it needs |
|---|---|---|---|
| Agent - OCR | version 0.1.0 | version 0.3.0: reads PDF receipts and finds the receipt in a photo | any |
| Agent - Backup | version 0.1.0 | build 101: keeps older copies when documents are missing | any |
| Agent - Bank | version 0.1.0 | version 0.1.0: keeps the key to the bank on your computer | any |

| | |
|---|---|
| Backups, format | 1 |

"Build 101" as recommended means: any with a number.

What happens:

| The program is | It | Its owner sees |
|---|---|---|
| older than the oldest that works | gets no work: the server answers 426 and says which build to get. Receipts wait, no backup is made. A receipt it had already read is still taken. | "Update needed" in red, with the link. For a backup also that the newest copy is too old |
| older than recommended | works | "Update available", why, and the link. Only when there is a published one to get |
| newer than the server | works, unless it needs a newer server. Then it says so in its log and window, and tries again by itself | nothing in Talerino |
| from an unknown text | works | the text |

Where to look: user app › Settings, on each agent's card, and at the bottom the server's build. Admin console › Versions: the server, the database, how many computers run which build (sums only, security-privacy.md) and the table. On a computer: `ctrack-agent --version`, `ctrack-backup --version`, or the bottom of the agent's window. `/health` doesn't say the build, because it is open to everyone; paired programs get it in the header `X-Ctrack-Build`.

## Backups

Each copy has a `manifest.json`: the format, the server's build, the newest migration of its database and the time. Nothing about a person. In a user's ZIP it is a file like the others. In the server's copy it is one more encrypted part, `manifest.json.age`, because the published backup program 0.1.0 throws away a copy with any part that isn't made with age. The nightly backup puts `manifest-<stamp>.json.age` beside its files.

Before a restore, the server says whether it can take the copy (operations.md, Real restore). An older copy always fits a newer server: the migrations do the rest. Copies from before the manifest have none; they fit every server with a number.

## Going back

`release` with *version* takes a build number (`101`) or a commit (operations.md, Rollback). It warns when the database may be newer than that server, or when a published agent needs a newer one. A server that would refuse agents nobody can replace yet is not released at all.

## Changing what the server and an agent say to each other

1. Can the old form go on working beside the new? Then do that. New fields only; never take away or rename one that a program reads.
2. Run the tests. `A_build_that_is_said_to_work_does` plays what published programs send (`tests/contracts/<program>/<version>.json`, taken from their source) against today's server.
3. If the agent now sends or reads something else, record that too, under the number of the first build that does it, once it is published. Don't change recordings of builds that are out there.
4. Does the new agent need something that older servers don't have? Set its `needsServer` to the number of the first server that has it. That server must be released first.
5. A backup is made differently, so that an older server couldn't put it back: raise `copies.format`.
6. The new agent does something people should have: publish it, then set `recommended` to its number and say `why`, in words that follow "build 105 ...". Copy both into the table above.

**Raise `oldestThatWorks` only** when an old program would do harm or can't work any more, for example because of a security hole. Everyone who has it must then replace it by hand. In this order: publish the new agent, release a server that recommends it, give people some weeks (the console shows how many are left), then raise it. `release` refuses a number that isn't published.
