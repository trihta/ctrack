# Local receipt agent
Summary: An all-in-one program for your own computer (agent + llama.cpp + Qwen3-VL-2B vision model) that reads receipt photos and PDFs locally, with a desktop app or from the command line. It is paired to one account, chosen per user, can be shared with a community, and only ever sees scans routed to it.
Code: src/Ctrack.ReceiptAgent.Core/ (the agent), src/Ctrack.ReceiptAgent/ (CLI), src/Ctrack.ReceiptAgent.Desktop/ (desktop app), agent/, .github/workflows/agent.yml, db/migrations/0007_receipt_agents.sql, src/Ctrack.Api/AgentEndpoints.cs
Related: inventory.md (scan review and apply), sharing.md, security-privacy.md
Last updated: 2026-12-22

## How it works

1. You upload a receipt photo or PDF in Talerino. If your receipt reader is set to an agent, the scan waits for that agent instead of going to the server's OCR.
2. The agent, running on your computer, asks the server every 10 seconds for waiting scans (`GET /agent/jobs/next`). It only makes outgoing HTTPS requests; nothing listens on your computer.
3. It prepares the photo (below), reads it with the bundled model and sends back store, date, total and lines. The scan shows as *read*; you review and apply it as usual.
4. If your computer is off, scans wait. If the agent stops mid-scan, the scan is handed out again after 10 minutes. If the server is away just when a receipt is finished, the result waits (*Running* below).

## What happens to a photo

All on the computer the agent runs on, in this order (`ImagePrep`, `ReceiptReader`):

1. **Decode**, turned upright, at full size. Photos over 100 megapixels are refused from their header alone.
2. **Fiscal code** (`FiscalCodeReader`, `FiscalCode`): the QR code of a Slovenian fiscal receipt is looked for in the photo at full size, then in an enlarged copy of the cut-out receipt. It counts only with exactly 60 digits, a right control digit and a possible date (FURS technical documentation 2.9, chapter 11). Its date replaces the model's. Other codes (payment, web addresses) are ignored. The content is not sent anywhere and not logged.
3. **Find the receipt** (`ReceiptFinder`, `ReceiptStraightener`): a pale sheet, brighter than what is around it, with four sides. It is cut out with a small margin and straightened. A folded corner is worked out from the sides, and the tilt is checked against the rows of print; if the corners can't be trusted the receipt is only turned. When nothing looks convincingly like a receipt (white table, receipt filling the photo) the whole photo is used.
4. **Lighting** (`Lighting`): shadows are evened out. Greys are kept.
5. **Shrink** to `maxImageSide` on the long side, one scale for both sides, never enlarged, and to at most 2.2 megapixels: llama.cpp shows the model no more than 2116 tokens of 32 × 32 pixels. Any picture fits the default context together with the question and an answer of 4096 tokens (about 60 items).
6. **Read** by the model: store, date, total and lines. The model also copies calculation rows like `4.65 * 2.00 KOS = 9.30`, and the agent takes the number at the unit (KOS, KG, L) as the quantity if the two numbers multiply to the line total (`CalculationRow`), because the model mixes up price and quantity.
7. **Doubt check**: without a fiscal code, and when the date is missing, in the future or more than 31 days old, the model is asked once more for the date alone. The second answer counts only if it is within the last 31 days; otherwise the first stays and the app warns about it.

### PDF receipts

A PDF is opened in a process of its own (`PdfWorker`): the program starts itself once more, hands the file over and gets the pages back as pictures (`PdfPages`). PDFium draws them: 200 dots per inch, at most 4000 pixels on the long side, as a viewer shows them (`/Rotate`, stamps). Then:

1. Pages with nothing on them are left out. On the others the fiscal code is looked for, and they are shrunk like photos; finding the receipt and lighting are not needed.
2. **Text:** if the page has text that makes sense, the model gets it together with the picture, between marks that say it is data from the document; sequences the model would take for its own control marks are removed. Text in the PDF's "invisible" mode (a scanner's own text recognition) is not used, nor text that doesn't fit the context size beside the picture and the answer. Text hidden in other ways (white, covered, tiny) is not noticed: the model may be shown words that a person doesn't see, so check the result.
3. Each page is read by the model on its own, so a PDF takes as long as that many photos. Joined (`ReceiptReader.Join`): the store from the first page that names one, the total from the last page that shows one, the lines of all pages in order. Lines that a page repeats from the end of the one before are left out only on evidence: the remaining lines add up to the total (in one way only, each page break on its own), or a whole page is a second copy. Otherwise all stay (without a readable total, with net prices, discounts or shipping), because a line too many is seen in the review and a missing one isn't. The log says how many were left out. The date comes from a page with a fiscal code, else from the first page with a likely one; the doubt check looks at one page.

At most 5 pages. More pages, a password, a damaged or empty file, or one that takes more than 60 seconds (without the agent's own work on the pages) or 1.5 GB of memory to open give a fixed message and no partial result.

A PDF of several pages can take longer than the 10 minutes for which the server reserves a scan. The result is still accepted: only this agent can be given the scan again, and it reads one at a time. If the agent is stopped or restarted in between, all pages are read again.

### Measured

How well this works is measured with made-up receipts and the real model by `.github/workflows/receipt-reading.yml` (`tests/Ctrack.ReceiptBench`): the default settings when the agent's code changes, all variants when started by hand with *full*. Full comparison of 2026-12-22, 9 receipts with 63 items, on GitHub-hosted runners (4 virtual CPU cores, no GPU; each variant on its own, and they differ in speed by up to two times):

| Variant | Date by the model alone | Lines | Quantities | Seconds per receipt |
|---|---|---|---|---|
| 1280 px, whole photo | 9/9 | 60/63 | 59/63 | 103 |
| 2048 px, whole photo | 9/9 | 57/63 | 57/63 | 222 |
| 2048 px, receipt found | 8/9 | 63/63 | 63/63 | 179 |
| 2048 px, found and evenly lit | 7/9 | 63/63 | 63/63 | 193 |
| **1280 px, found and evenly lit (default)** | 9/9 | 63/63 | 63/63 | 98 |

Store, total and the final date (with the fiscal code or the second question) were right in all of them. On one and the same runner 2048 px took twice as long as 1280 (180 against 90 seconds) and brought nothing here; for tiny print it can be raised.

PDFs, measured the same day on two made-up ones (`pdf-01-invoice`: real text in small print, 12 items on two pages with a subtotal; `pdf-02-scan`: a picture only): 16/16 lines and quantities, store, date and total right, 225 and 90 seconds. Without its text the invoice had the same amounts, but the model misread letters in names, and on the first page the subtotal (100.00 instead of 223.66, which would have been the total of a one-page invoice). In print of 9 points only the currency was wrong without the text. The text costs roughly a tenth more time.

## Bundle

Download from the repository's GitHub Releases (`ocr-agent-…`), one file per platform. The number is the build (versions.md); `ctrack-agent --version` and the bottom of the window say it:

| File | For |
|---|---|
| `ctrack-agent-<build>-win-x64.zip` | Windows 10/11, 64-bit |
| `ctrack-agent-<build>-linux-x64.tar.gz` | Linux x64 (glibc) |

Each holds two programs, `ctrack-agent` (command line and background service) and `ctrack-agent-gui` (desktop app), and what both use: `llama/` (llama.cpp `llama-server`, MIT), `model/` (Qwen3-VL-2B-Instruct Q4_K_M with Q8_0 vision projector, Apache-2.0, ~1.5 GB), `licenses/` and a sample receipt. The settings file `agent.json` is made at pairing. Needs about 3 GB free RAM; reading time depends on the CPU: on a GitHub-hosted runner (4 virtual CPU cores, no GPU) a receipt takes 50 to 100 seconds on average, one with 26 items 1.5 to 2.5 minutes. Desktop computers have not been measured; the app shows the average of yours. No installation and no administrator rights, with one exception on Windows: the local model needs the **Microsoft Visual C++ Redistributable (x64)**, which many computers already have. If it is missing, the agent says so; get it from <https://aka.ms/vc14/vc_redist.x64.exe> (Microsoft's address).

## Setup

1. Unpack the bundle in a folder of its own where it can stay, e.g. `%LOCALAPPDATA%\ctrack-agent` or `~/ctrack-agent` (not *Downloads*).
2. In Talerino, open **Settings › Agent - OCR** and get a pairing code. It looks like `ABCD-2345`, is valid for 15 minutes and works once.
3. Start `ctrack-agent-gui`, type the address of your Talerino server (`https://…`), the code and a name for the computer, and click **Pair**. The app keeps the agent's token in `agent.json` (on Linux readable only by you). Your receipt reader switches to this agent.
4. Click **Start**, or install the background service.

The programs are not signed: Windows may warn at the first start (SmartScreen: *More info › Run anyway*). Do that only with a bundle from this repository.

On the command line, for a computer without a screen:

1. Optional test: `ctrack-agent read sample-receipt.png` (any photo or PDF; the first start loads the model, about a minute).
2. `ctrack-agent pair https://budget.example.com ABCD-2345 --name "Home PC"`
3. `ctrack-agent run`, or `ctrack-agent service install`. `ctrack-agent status` checks settings and the connection.

### Upgrading

Never run the old and the new version side by side: there is one service per computer, and two agents would share one pairing.

1. Stop the agent: in the app *Stop* and *Quit*, or Ctrl+C in the terminal. If the service is installed, remove it **from the old folder** (*Remove service*, or `service uninstall`).
2. Unpack the new version into a new folder, on Windows inside your user profile (e.g. `%LOCALAPPDATA%\ctrack-agent-105`): in a folder like `C:\ctrack-agent` other accounts of the computer may be able to change the programs.
3. Copy only `agent.json` from the old folder to the new one. It holds the pairing.
4. Start the new version, install the service again if you used it, and delete the old folder.

If the service still belongs to another folder, the app and `service install` say which one.

### Run modes

Only one agent runs per folder. Whichever it is, the desktop app shows it.

| Mode | Started with | Runs |
|---|---|---|
| Desktop app | *Start* in `ctrack-agent-gui` | while you are signed in and the app is open or in the tray |
| Background service | *Install service* in the app, or `service install` | from the start of the computer, without anyone signed in |
| Terminal | `ctrack-agent run` | until Ctrl+C or the terminal is closed |

## Desktop app (`ctrack-agent-gui`)

A window for what the command line does, in the same folder and with the same `agent.json`. It is built with Avalonia; its window is called *Talerino receipt agent*:

- **Pairing** while `agent.json` holds none: server address, code, name of the computer. The address must be `https://…` (or `http://localhost…` for development), checked before anything is sent, as is that `agent.json` can be changed: a code works only once.
- **Status**, whoever runs the agent (this app, the service or a terminal), from `status.json`:

  | Colour | Meaning |
  |---|---|
  | green | running and connected |
  | amber | starting, connecting or reconnecting, or the local model doesn't run (with the time of the next try) |
  | red | not paired, or the server refused the token |
  | grey | not running; the reason is shown if it ended with an error |

  Also what it is doing, receipts read and failed since the agent started, the time of the last one, the model and the settings in effect (they are changed in Talerino).
- **Start / Stop:** runs the agent inside the app while you are signed in. Closing the window then leaves it in the tray (Open, Start/Stop, Quit); on a Linux desktop without tray icons (plain GNOME) the window is minimized instead. Quitting stops the agent and the model. If the app is killed, Windows ends the model with it; on Linux `llama-server` can stay behind and has to be ended by hand (it doesn't disturb the next start, but keeps its memory). The app does not start by itself at sign-in.
- **Install / Remove service:** runs `ctrack-agent service …` (next section) with administrator rights: the Windows prompt, or `pkexec` on Linux. The app itself never has them. Once the service is installed, Start and Stop control the service. The app warns when the folder is in *Downloads*.
- **Today's log:** the last 500 lines, following new ones.
- **Unpair** forgets the token, after asking; stop a service first. Then revoke the agent in Talerino too.

One window per folder: starting the program again brings the open window forward. It opens no port: it reads `agent.json`, `status.json` and the log every 2 seconds and asks the operating system about the service every 10.

## Background service (Windows, Linux)

The service runs the agent without anyone signed in. Unpack the bundle in its permanent folder first and pair as your own user, then:

| Command | Windows (administrator terminal) | Linux |
|---|---|---|
| install | `.\ctrack-agent service install` | `sudo ./ctrack-agent service install` |
| start, stop | `.\ctrack-agent service start` / `stop` | `sudo ./ctrack-agent service start` / `stop` |
| remove | `.\ctrack-agent service uninstall` | `sudo ./ctrack-agent service uninstall` |
| state | `.\ctrack-agent service status` | `./ctrack-agent service status` |

Without the rights these need, the command says so and exits with code 5. The service uses `agent.json` next to the program (`--config` is refused), and logs, `status.json` and the lock work as for `run` (run mode `service`). Messages that would go to the console go to the log file. Stopping the service stops the model and leaves state `stopped`. To install again (after moving the folder, or after an install that failed half way), run `uninstall` first.

- **Windows:** service `ctrack-agent` under its own virtual account `NT SERVICE\ctrack-agent`, never LocalSystem. Install does not start it; it starts with Windows from then on. After a failure it is restarted (1, 1, then 5 minutes); it stays stopped if the agent is not paired or its token is refused. The account may read the folder and write only `logs\`, `status.json` and `agent.lock` (not `agent.json`, which names the model program it runs): it can't create files in the folder, so `status.json` is written in place by the service, and those files should not be deleted (if one was, uninstall and install again). If `logDirectory` points elsewhere, grant the account write access there yourself. Keep the agent in a folder of its own inside your user profile (for example `%LOCALAPPDATA%\ctrack-agent`): you can pair there as yourself and other users can't change it. Under `C:\Program Files`, `pair` and `run` would need an administrator terminal, because a normal user can't write `agent.json`, the logs or the status there. A folder directly under `C:\` can usually be changed by every signed-in user, and so by the service too; the app and `service install` warn about it. Installing in the root of a drive is refused.
- **Linux:** systemd unit `/etc/systemd/system/ctrack-agent.service`, enabled and started at once, running as the user who ran `sudo` (or `doas`, or `pkexec` from the desktop app). It is never installed as root: from a root login, `install` is refused. The file system is read-only for it except the agent folder, and in that folder the programs, `agent.json`, `llama/` and `model/` are read-only too: the service reads untrusted photos and must not be able to change what you later run, perhaps with `sudo`. (A unit installed by an earlier version gets this with `uninstall` and `install`.) It is restarted after 60 seconds whenever it ends, except when the agent is not paired or its token is refused (exit code 2 or 3): pair again, then `sudo ./ctrack-agent service start`.

### Start at login

Instead of a service:

- **Windows:** Task Scheduler › Create task › *At log on* › action `%LOCALAPPDATA%\ctrack-agent\ctrack-agent.exe` with argument `run`, *Start in* `%LOCALAPPDATA%\ctrack-agent` (the folder you unpacked it to).
- **Linux (systemd user service):** `~/.config/systemd/user/ctrack-agent.service` with `ExecStart=%h/ctrack-agent/ctrack-agent run`, `WorkingDirectory=%h/ctrack-agent`, `Restart=on-failure`; then `systemctl --user enable --now ctrack-agent`.

## Choosing and sharing

- Each user chooses their reader (`GET/PUT /api/preferences`): `server` (Azure OCR if the server has it) or `agent` with a specific agent.
- The owner can share an agent with one community (`PUT /api/agents/{id}` with `communityId`). Its members can then choose it. **Their receipt photos are then processed on the owner's computer**, so share only where that is welcome.
- Revoke an agent (`POST /api/agents/{id}/revoke`) when a computer is retired or lost; its token stops working at once. Whoever had chosen it has to choose a reader again; photos that were waiting for it, and new ones until then, stop with a hint and can be read again afterwards (`app.leave_agent`, `app.route_scan`, 0027). The same when an agent is no longer shared, or its user leaves the community. They never go to the server's reader by themselves: that can be a cloud service.
- A revoked agent can be deleted by its owner (`DELETE /api/agents/{id}`; row-level security refuses one that still works, 0030). Its statistics go; receipts only forget which agent read them.

## Status, metrics and settings in the app

**Settings › Agent - OCR** shows every agent you own or that is shared with you: online or offline (a heartbeat within the last 3 minutes), its state (idle, reading, paused, starting, no model), queue length, receipts read and failed in the last 24 hours, the average reading time over 7 days, the computer (CPU count, memory, OS), the model and the agent version.

The owner can change these settings in the app; the agent pulls them at its next heartbeat (every minute) and applies them without a restart of the agent (changing threads or context size restarts the local model):

| Setting | Range | Meaning |
|---|---|---|
| `pollSeconds` | 2–300 | how often to ask for new scans |
| `maxImageSide` | 640–4000 | long side of the image given to the model |
| `threads` | 0–128 | CPU threads for the model (0 = automatic) |
| `contextSize` | 2048–65536 | model context size |
| `paused` | true/false | a paused agent gets no work; receipts wait for it |

A setting left empty uses the value in `agent.json`. If the settings that arrive can't be read, the last good ones stay in effect, the agent shows it as its last error, and it looks again when they are changed. Settings are versioned (`settings_version`): `POST /agent/heartbeat` sends the agent's status (a JSON object, at most 8 KB) and returns the current version and settings, and the agent applies them only when the version changes. The heartbeats go on while a receipt is read (state *reading*) or the model is started; settings that arrive then are applied right after that receipt, because applying them can restart the model.

The status is visible to everyone the agent is shared with, so it holds no receipt content: errors are reported as a short reason ("The model's answer could not be understood"), never the exception text. The details stay in the agent's own console log on the owner's computer. Metrics are counts and times only (`app.agent_stats`), for the owner and members of the community it is shared with.

## Running: connection, retries and logs

- The console shows connection changes: `connected to …`, `server not reachable; retrying in …s`, `reconnected to …`. The status sent to the app includes `connectedSince`.
- It never gives up on its own: any error (server down or restarting, timeouts, unexpected answers) is retried with backoff from 15 seconds up to every 5 minutes. Before it asks for a receipt the agent checks that the local model runs, and starts it again if its process has ended. While that fails the state is *no model* and no receipts are taken; starting it is tried again at least every minute, with the settings last asked for, also while the server can't be reached (about every 2 minutes when the server doesn't refuse connections but silently drops them, because each try first waits up to 60 seconds for an answer). If the model's process ends while a receipt is read, it is started again and that receipt read once more; only if that fails too is the receipt reported as failed. If the model can't be started again, the receipt is not reported: the server hands it out again after 10 minutes, and the log says so. Only a revoked or wrong token stops the agent (exit code 3).
- A finished result isn't thrown away when the server is away for a while (no answer, a 5xx error, too many requests): the agent keeps it in memory, never on the disk or in the log, and sends it again after 15 seconds, then with growing pauses of up to 2 minutes, for 10 minutes. It reads nothing else meanwhile, shows *reading* and goes on with its heartbeats. After that, or if the agent is stopped, the server hands the scan out again. If the server refuses the result for good (the scan was deleted or is no longer this agent's, or an earlier try did arrive), the log says so, without content; a result the server calls wrong, or still answers with an error 500 after the 10 minutes, is reported as failed.
- If the agent is too old for the server, or the server for the agent, it says which in its window (state *Update needed*) and log, takes no receipts, and tries again with the same pauses (versions.md). A receipt it has already read is still accepted.
- If the server can't be reached at start, the agent starts the model with its local settings and keeps trying; the app's settings apply once it connects.
- Log files: `logs/agent-YYYY-MM-DD.log` next to the agent (setting `logDirectory`), one per day, the newest 14 kept. Logs hold scan ids, line counts, times and error reasons (for a preparation step that failed: its name and the kind of error), never stores, items or amounts: a shared agent reads other people's receipts.
- Only one agent runs per agent folder, and pairing or unpairing is refused while it runs ("Stop the agent first."): `run` holds `agent.lock`, and a second one exits with code 4. The file stays in the folder; it counts only while an agent holds it (not after one stopped or was killed).
- A running agent writes `status.json` next to `agent.json` for other programs on the same computer: connection, state, read and failed counts, last error reason, next retry, settings in effect, version, run mode (`cli`, `app` or `service`), process id and `updatedAt` (UTC). Like the log it holds no stores, items or amounts. It is rewritten at least every 30 seconds. The agent is not running if the state is `stopped` (written when it stops, its token is refused or the model can't be started; `lastError` says which), the file is older than 2 minutes, or its process is gone.
- A folder that can't be written to (permissions, read-only disk) costs the status file and the log, not the agent.
- Windows: start it as `.\ctrack-agent run` in PowerShell (PowerShell doesn't run programs from the current folder without `.\`).

## GPU

The Windows and Linux bundles use the CPU only; how long that takes is under *Bundle*. A llama.cpp build with GPU support can be put in `llama/` instead (then set `llama.extraArgs` to `["-ngl", "99"]`).

## Local settings (`agent.json`)

| Key | Default | Meaning |
|---|---|---|
| `serverUrl`, `token` | set by `pair` | Talerino address and this agent's secret |
| `pollSeconds` | 10 | how often to ask for new scans |
| `maxImageSide` | 1280 | the picture for the model is shrunk to this many pixels on the long side (lower is faster) |
| `llama.port` | 8089 | local port of the bundled model server (127.0.0.1 only); if it is in use, the next free one is taken |
| `llama.threads` | 0 | CPU threads (0 = automatic) |
| `llama.extraArgs` | `[]` | extra llama-server arguments, e.g. `["-ngl", "99"]` with a GPU build of llama.cpp |
| `llama.externalUrl` | null | use an already running OpenAI-compatible server (e.g. a bigger model in LM Studio or llama.cpp on a GPU machine) instead of the bundled one |

## Limits

- Photos (JPEG, PNG, TIFF) and PDFs of up to 5 pages without a password. HEIF is reported as a failed scan with a clear message; set the phone camera to JPEG ("Most Compatible").
- A 2B model reads clear receipts well; long, crumpled or faded ones need more corrections in the review step. Bigger models can be used through `externalUrl`.

## Security

- Pairing codes are single-use, expire after 15 minutes and are stored hashed. Agent tokens are 256-bit random, shown once, stored hashed on the server.
- The agent API (`/agent/*`) only lets an agent claim scans routed to it whose uploader it still serves, and submit results for scans it holds. It has no access to the ledger or anything else.
- Photos are untrusted (they can come from other community members): the agent reads the image header first (JPEG, PNG or TIFF, nothing else) and refuses photos over 100 megapixels, or whose size it can't tell for certain, before decoding; the decoder has the same limit set once more. This also bounds the memory for decoding. Pictures are decoded by OpenCV (OpenCvSharp4, slim runtime) and QR codes read by zxing-cpp, native code that is part of the agent program: share an agent only with people you trust, and prefer the background service, whose account can change little.
- PDFs are opened by PDFium in a separate process, one at a time, that ends with the file, because PDFium ends its process when memory runs out and can't be interrupted. That process limits itself to 1.5 GB of memory (Linux: `RLIMIT_DATA`, Windows: a job object; where that can't be set, PDFs are not opened and the scan is reported as a failed reading), is ended after 60 seconds, and leaves no crash dump; what comes back from it is checked. Scripts, actions, forms and embedded files are never run or opened: the build has no JavaScript and the agent only asks for pictures and text. It is not a sandbox: the process has the same rights as the agent.
- Results are validated and trimmed by the server; they still go through the user's review before anything is created.

## Building the bundle

`.github/workflows/agent.yml` builds the bundles for Windows and Linux: it publishes both programs self-contained into one folder, adds llama.cpp and the model (`agent/fetch-runtime.sh`) and the licences of everything inside (`agent/fetch-licenses.sh`, `licenses/`). On Linux it runs the real model on `agent/samples/receipt-sl.png` and on the same receipt as a PDF, and checks that it reads the total; then it starts the bundle's desktop app on a virtual screen with the real model, ends it with SIGTERM and checks that the agent says *stopped* and no `llama-server` is left. It runs on pull requests that touch the agent and keeps both bundles there as artifacts for 7 days, to try them by hand (GitHub wraps each in a ZIP of its own). When started by hand, a Windows computer also reads the sample receipt with the finished bundle, from a folder named with č and ž, and must say what is missing when the Visual C++ files are taken away. Only then is a release published, if *Publish it* was ticked.

`.github/workflows/agent-windows.yml` runs the agent's own tests on Windows and opens a PDF with the published Windows programs, on pull requests that change the agent.

The build number comes from the workflow (versions.md); there is no version to change by hand.

### Pinned downloads

Every binary the build downloads by itself is named in `agent/bundle.json` with its SHA-256, and the build fails if one doesn't match (`agent/download.sh`): llama.cpp (one exact release), the model, and the two archives only licences are taken from (PDFium's, Intel IPP's). NuGet packages, GitHub actions and the licence texts themselves are not in it.

To update llama.cpp:

1. Choose a release of `ggml-org/llama.cpp` that has both files, and get their digests: `gh api repos/ggml-org/llama.cpp/releases/tags/<tag> --jq '.assets[] | [.name, .digest] | @tsv'`.
2. Set `release`, and `name` and `sha256` for both platforms, in `agent/bundle.json`. The licence comes from the same tag by itself.
3. Open a pull request. `agent` must be green, and `receipt-reading` (it starts by itself) must read as well as before: compare its table with *Measured* above.

After an update of the PDFium or OpenCV packages the build can stop at the archive of their licences: check that the new address belongs to that version, then put the digest from the message (for PDFium also shown on its release page) into `licenceArchives`.
