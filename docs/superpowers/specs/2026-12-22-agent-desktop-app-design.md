# Receipt agent desktop app

Date: 2026-12-22 · Status: draft for approval

## Intent

Running the receipt agent should not need a terminal. A small desktop app pairs the agent, shows whether it is connected and working, shows its log, and installs it as a background service that runs without anyone logged in. The command line stays for headless machines.

## Decisions taken

- Native desktop window with **Avalonia** (MIT licence, Windows, macOS, Linux), chosen over a local web page and a Windows-only window (2026-12-22).
- CLI stays as it is (`ctrack-agent pair|run|read|status`).

## What the person sees

- **First start (not paired):** server address field (`https://budget.example.com`), pairing code field, computer name, **Pair** button. Errors in plain words ("code expired", "server not reachable").
- **Main window:**
  - Connection indicator: green *connected*, amber *reconnecting* (with next retry time), red *revoked / not paired / stopped*.
  - State: idle, reading, paused (set in the ctrack app); receipts read and failed today; last reading time; model; settings in effect (from the server, read-only here).
  - **Run mode:** *Stopped* · *Running while I'm signed in* · *Background service*. Buttons: Start / Stop; Install service / Remove service.
  - **Log:** today's log, newest at the bottom, follows new lines; "Open log folder".
  - **Unpair:** forgets the token (the agent should also be revoked in the app; the button links there).
- **Tray / menu-bar icon** in the same three colours; closing the window keeps the agent running in the tray when in "while signed in" mode.

## How it works

- Projects: the existing agent code becomes a library (`Ctrack.ReceiptAgent.Core`); `ctrack-agent` (CLI, also the service) and `ctrack-agent-gui` (Avalonia) both use it. Both executables ship in each bundle (self-contained; the app adds about 30–40 MB to a 1.5 GB bundle).
- **Status between processes:** the running agent (in the app, the CLI or the service) writes `status.json` next to `agent.json` on every change (connection, state, counts, settings, next retry) and appends to the daily log. The app reads these files; no network port or IPC is opened. Only one agent may run per folder (a lock file), so the app shows the service's status instead of starting a second agent.
- **Background service:**
  - Windows: a Windows service `ctrack-agent` running `ctrack-agent.exe run --service` under its own low-privilege virtual account `NT SERVICE\ctrack-agent` (not LocalSystem: it decodes untrusted photos). Installing asks for administrator rights once (UAC), grants that account read access to the bundle and write access to `logs/`, `status.json` and `agent.json`. The app warns if the bundle is in Downloads and suggests a permanent folder first.
  - Linux: a systemd unit running as the user who installs it (needs sudo once).
  - macOS: a LaunchAgent in `~/Library/LaunchAgents` (runs while that user is signed in; no admin rights).
  - The CLI gets the same as commands: `ctrack-agent service install|uninstall|start|stop|status`, for headless machines.
- The service and the app use the same rotating logs (0.2.0).

## Non-goals

- Changing agent settings locally (they are managed in the ctrack app).
- Auto-update (a later step; the app shows when a newer release exists).
- GPU builds (separate decision).

## Testing

- Core logic (status file, lock, service command lines per OS) in unit tests.
- Avalonia headless tests for the pairing form and the indicator states.
- CI builds the app for all three platforms; the existing real-model smoke test keeps running through the CLI.
- Manual check on Windows by the owner (service install with UAC).

## My calls (please check)

- Status through files instead of a local port: nothing listens, nothing to secure.
- Windows service under a virtual account with only the folder permissions it needs.
- Separate GUI executable rather than one executable doing both (Windows console vs window programs).
