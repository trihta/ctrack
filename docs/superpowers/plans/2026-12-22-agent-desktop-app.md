# Receipt agent desktop app Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A desktop app (`ctrack-agent-gui`) that pairs the receipt agent, shows its connection, state and log, runs it while signed in (tray) or installs it as a background service, with the same service commands in the CLI.

**Architecture:** The agent code moves into a library used by two executables: the existing CLI (also the service) and a new Avalonia app. Processes share state through files in the agent folder (`status.json`, the daily logs, a lock file), never a network port. Service installation is per OS behind one interface.

**Tech Stack:** .NET 10, Avalonia 11 (latest stable 11.x, MIT), Microsoft.Extensions.Hosting.WindowsServices 10.0.16, xUnit, Avalonia.Headless.XUnit.

**Spec:** `docs/superpowers/specs/2026-12-22-agent-desktop-app-design.md`

## Global Constraints

- Branch `feature/agent-desktop` from `main`. Agent version 0.3.0 (`-p:Version` in agent.yml; `<Version>` in the csproj files).
- No network listener anywhere in the agent or the app.
- Windows service name `ctrack-agent`, account `NT SERVICE\ctrack-agent` (never LocalSystem). Linux: systemd unit `ctrack-agent.service` running as the installing user. macOS: LaunchAgent `org.talerino.ctrack-agent` in `~/Library/LaunchAgents`.
- Logs and status never contain stores, items or amounts (0.2.0 rule).
- New packages go in `Directory.Packages.props`; the NuGet audit must pass (no new suppressions).
- Single-file, self-contained publish for both executables, per RID `win-x64`, `linux-x64`, `osx-arm64`; macOS binaries ad-hoc signed as today.
- Server URL rule unchanged: `https://…`, or `http://localhost…` for development.
- Docs: `docs/receipt-agent.md` (desktop app, service), `agent/README.txt`, CHANGELOG, in the same commits as the code.

## Review Focus

- The agent is killed (crash, power loss) and `status.json` stays behind saying "connected": the app must show *stopped*, judged by `updatedAt` older than 2 minutes or the recorded process no longer running. Test in Task 2.
- The service runs and the person also clicks *Start* in the app: the second agent must not start (lock), and the app shows the service's status. Test in Task 2 and Task 4.
- The bundle lives in a path with spaces (`C:\Users\Ana\My Files\ctrack agent`): service command lines must quote it. Test in Task 3.
- The service account can't write to the folder (permissions changed, read-only disk): writing status or logs must not stop the agent. Test in Task 2.
- A pairing address with a trailing slash, `http://` to a real host, or a typo: refused with the CLI's wording, before any request. Test in Task 4.

---

### Task 1: Split the agent into a library and the CLI

**Files:**
- Create: `src/Ctrack.ReceiptAgent.Core/Ctrack.ReceiptAgent.Core.csproj` (library, `RootNamespace` `Ctrack.ReceiptAgent`, references ImageSharp)
- Move (git mv) into it: `AgentConfig.cs`, `AgentLog.cs`, `AgentRunner.cs`, `CtrackClient.cs`, `ImagePrep.cs`, `LlamaServer.cs`, `ModelHost.cs`, `ReceiptModel.cs`
- Modify: `src/Ctrack.ReceiptAgent/Ctrack.ReceiptAgent.csproj` (CLI, references Core, keeps `ctrack-agent`, `agent.json` copy; drops the ImageSharp reference), `ctrack.slnx`, `tests/Ctrack.Tests/Ctrack.Tests.csproj` (reference Core and CLI), `Directory.Build.props` only if the ImageSharp licence check needs it (it applies to the direct reference, now Core)

**Interfaces:**
- Produces: the same public types and namespace `Ctrack.ReceiptAgent` from the Core assembly. `CtrackClient.Version` must still return the published version: read it from `typeof(CtrackClient).Assembly`.

- [ ] **Step 1:** Move the files, adjust project references. No code changes beyond the version lookup.
- [ ] **Step 2:** Run `dotnet build ctrack.slnx` and `dotnet test ctrack.slnx` — all existing agent tests pass unchanged (CI if the SDK is unavailable locally).
- [ ] **Step 3:** Run `dotnet publish src/Ctrack.ReceiptAgent -c Release -r linux-x64 --self-contained -p:Version=0.3.0 -o /tmp/b` and check `/tmp/b/ctrack-agent` exists and `agent.json` is next to it (CI job `agent` covers the smoke test).
- [ ] **Step 4: Commit** "Agent: core library shared by the CLI and the coming desktop app".

### Task 2: Status file and single-instance lock

**Files:**
- Create: `src/Ctrack.ReceiptAgent.Core/AgentStatusFile.cs`, `src/Ctrack.ReceiptAgent.Core/InstanceLock.cs`
- Modify: `AgentRunner.cs` (write status on every change of connection, state, counts, settings, retry), `src/Ctrack.ReceiptAgent/Program.cs` (`run` takes the lock)
- Test: `tests/Ctrack.Tests/AgentDesktopTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record AgentStatus(string Connection, string State, int Read, int Failed, double? LastSeconds, string? LastError, DateTime? NextRetryAt, string Model, int? PollSeconds, int? Threads, int? ContextSize, bool Paused, string Version, string RunMode, int ProcessId, DateTime UpdatedAt)`; `RunMode` is `cli`, `app` or `service`.
  - `public static class AgentStatusFile { const string FileName = "status.json"; static void Write(string agentDir, AgentStatus s); static AgentStatus? Read(string agentDir); static bool IsLive(AgentStatus s, DateTime nowUtc, Func<int, bool> processAlive); }` — `Write` goes through a temp file and `File.Move(…, overwrite: true)`, catches `IOException` and `UnauthorizedAccessException` (never throws). `IsLive` = `nowUtc - UpdatedAt <= 2 min && processAlive(ProcessId)`.
  - `public sealed class InstanceLock : IDisposable { static InstanceLock? TryAcquire(string agentDir); }` — exclusive `FileStream` on `agent.lock` with `FileShare.None`, `DeleteOnClose`; `null` when another agent holds it.
  - `AgentRunner` gains constructor parameter `string runMode = "cli"` and writes the status file through `AgentStatusFile.Write(config.BaseDirectory, …)` at most once per second, plus on every heartbeat.
  - CLI `run` without the lock prints `Another ctrack agent is already running in this folder (see status.json).` and exits with code 4.

- [ ] **Step 1: Write the failing tests**
  - `Status_file_round_trips_and_writes_atomically` (write, read back equal; no `status.json.tmp` left).
  - `Status_is_stale_when_old_or_process_gone`: `IsLive` false for `UpdatedAt` 3 minutes ago; false when `processAlive` returns false; true for 10 seconds ago with a live process.
  - `Status_write_failure_does_not_throw`: a read-only directory (Unix: mode 0555; skip on Windows) → `Write` returns normally.
  - `Only_one_agent_per_folder`: first `TryAcquire` non-null, second null, after disposing the first a new one succeeds.
  - `Runner_writes_status_while_working`: with `FakeHost` and the test server, after one `ProcessOnceAsync` the file has `Connection = "connected"`, `Read = 1`, `RunMode = "cli"`.
- [ ] **Step 2:** Run `dotnet test --filter AgentDesktopTests` — FAIL (types missing).
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run — PASS; full suite passes.
- [ ] **Step 5: Commit** "Agent: status.json and single-instance lock".

### Task 3: Background service per OS, CLI `service` commands

**Files:**
- Create: `src/Ctrack.ReceiptAgent.Core/Service/IServiceManager.cs`, `WindowsServiceManager.cs`, `SystemdServiceManager.cs`, `LaunchdServiceManager.cs`, `ServiceManager.cs` (factory)
- Modify: `src/Ctrack.ReceiptAgent/Program.cs` (`service install|uninstall|start|stop|status`; `run --service` hosts the runner with `UseWindowsService()` on Windows, plain run elsewhere), `src/Ctrack.ReceiptAgent/Ctrack.ReceiptAgent.csproj` (+ `Microsoft.Extensions.Hosting.WindowsServices`)
- Test: `tests/Ctrack.Tests/AgentDesktopTests.cs`

**Interfaces:**
- Produces:
  - `public enum ServiceState { NotInstalled, Stopped, Running, Unknown }`
  - `public interface IServiceManager { ServiceState Query(); IReadOnlyList<ServiceCommand> InstallCommands(string agentExe, string agentDir); IReadOnlyList<ServiceCommand> UninstallCommands(); ServiceCommand Start(); ServiceCommand Stop(); bool NeedsElevation { get; } }`
  - `public sealed record ServiceCommand(string FileName, IReadOnlyList<string> Arguments, string? WriteFile = null, string? FileContents = null)` — commands are data, so they are testable; `ServiceManager.Run(ServiceCommand)` executes (writes the file first when set).
  - `public static IServiceManager ServiceManager.ForCurrentOs(string user)`
  - Windows install: `sc.exe create ctrack-agent binPath= "\"<exe>\" run --service" start= auto obj= "NT SERVICE\ctrack-agent" DisplayName= "ctrack receipt agent"`, `sc.exe description …`, `sc.exe failure ctrack-agent reset= 86400 actions= restart/60000/restart/60000/restart/300000`, then `icacls "<dir>" /grant "NT SERVICE\ctrack-agent:(OI)(CI)RX"` and `(OI)(CI)M` on `logs`, plus `M` on `agent.json` and `status.json`.
  - systemd: unit at `/etc/systemd/system/ctrack-agent.service` with `ExecStart="<exe>" run --service`, `User=<user>`, `Restart=always`, `RestartSec=60`, `NoNewPrivileges=true`, `ProtectSystem=strict`, `ReadWritePaths=<dir>`; then `systemctl daemon-reload`, `systemctl enable --now ctrack-agent`.
  - launchd: plist at `~/Library/LaunchAgents/org.talerino.ctrack-agent.plist` with `ProgramArguments` `[<exe>, run, --service]`, `RunAtLoad`, `KeepAlive`; `launchctl bootstrap gui/<uid> <plist>`.

- [ ] **Step 1: Write the failing tests** (command data only; nothing is executed)
  - `Windows_service_uses_a_virtual_account_and_quotes_paths`: with exe `C:\Users\Ana\My Files\ctrack agent\ctrack-agent.exe`, the create command's arguments contain `obj=` followed by `NT SERVICE\ctrack-agent` and a `binPath=` value of `"C:\Users\Ana\My Files\ctrack agent\ctrack-agent.exe" run --service`; no command mentions `LocalSystem`.
  - `Systemd_unit_runs_as_the_user_and_can_only_write_its_folder`: file contents contain `User=ana`, `ReadWritePaths=/opt/ctrack agent`, `ProtectSystem=strict`, and `ExecStart="/opt/ctrack agent/ctrack-agent" run --service`.
  - `Launchd_agent_keeps_running`: plist contains `<key>KeepAlive</key>` with `<true/>` and the three program arguments as separate `<string>` elements.
- [ ] **Step 2:** Run — FAIL.
- [ ] **Step 3:** Implement the managers and CLI commands. `service install` on Windows without elevation prints `Run this from an administrator terminal.` and exits 5.
- [ ] **Step 4:** Run — PASS.
- [ ] **Step 5: Commit** "Agent: background service on Windows, Linux and macOS".

### Task 4: The Avalonia app

**Files:**
- Create: `src/Ctrack.ReceiptAgent.Desktop/` — `Ctrack.ReceiptAgent.Desktop.csproj` (`WinExe`, `AssemblyName` `ctrack-agent-gui`, references Core), `App.axaml(.cs)`, `MainWindow.axaml(.cs)`, `ViewModels/PairingViewModel.cs`, `ViewModels/MainViewModel.cs`, `AgentHost.cs` (runs the agent in-process for "while signed in"), `Assets/` (tray icons green/amber/red/grey, app icon), `Program.cs`
- Modify: `ctrack.slnx`, `Directory.Packages.props` (Avalonia, Avalonia.Desktop, Avalonia.Themes.Fluent, Avalonia.Headless.XUnit), `tests/Ctrack.Tests/Ctrack.Tests.csproj` (reference Desktop)
- Test: `tests/Ctrack.Tests/AgentDesktopTests.cs`

**Interfaces:**
- Consumes: Task 2 `AgentStatusFile`, `InstanceLock`; Task 3 `IServiceManager`, `ServiceManager`; Core `CtrackClient.PairAsync`, `AgentConfig`, `AgentLog`, `AgentRunner`, `LlamaModelHost`.
- Produces:
  - `PairingViewModel { string ServerUrl; string Code; string ComputerName; string? Error; Task<bool> PairAsync(CancellationToken) }` — `PairingViewModel.Validate(string url)` returns null or the CLI's message `Use the https:// address of your ctrack server.`; trims a trailing `/`.
  - `MainViewModel { Indicator Indicator; string IndicatorText; AgentStatus? Status; string RunMode; ServiceState Service; ObservableCollection<string> LogLines; ICommand Start, Stop, InstallService, RemoveService, OpenLogFolder, Unpair }` with `enum Indicator { Green, Amber, Red, Grey }`; refreshes every 2 seconds from `status.json` (and `IServiceManager.Query()` every 10 seconds); log view shows the last 500 lines of today's file and follows new ones.
  - Indicator rules: Green = live and `Connection == "connected"`; Amber = live and `connecting` or `offline` (text includes the next retry time); Red = not paired, or the last error is unauthorized; Grey = not live (stopped).
  - `AgentHost { Task StartAsync(); Task StopAsync(); bool IsRunning }` — takes the `InstanceLock`; when it can't, `Start` shows "The background service is already running this agent."
  - Elevation: `InstallService`/`RemoveService` on Windows relaunch `ctrack-agent.exe service install` via `ProcessStartInfo { Verb = "runas", UseShellExecute = true }`; on Linux via `pkexec`; macOS needs none.
  - Closing the window while `AgentHost.IsRunning` hides it to the tray; the tray menu has Open, Start/Stop, Quit.

- [ ] **Step 1: Write the failing tests** (`[AvaloniaFact]` for UI ones)
  - `Pairing_address_is_validated_like_the_cli`: `Validate("https://budget.example.com/")` → null and the stored value has no trailing slash; `Validate("http://budget.example.com")` and `Validate("budget.example.com")` → `Use the https:// address of your ctrack server.`; `Validate("http://localhost:5080")` → null.
  - `Indicator_follows_the_status_file`: write status files for connected/offline/stale/missing+unpaired → Green, Amber (text contains the retry time `HH:mm`), Grey, Red.
  - `Start_refuses_when_another_agent_holds_the_lock`: hold an `InstanceLock` on the folder; `AgentHost.StartAsync` leaves `IsRunning` false and the view model shows the service message.
  - `Main_window_shows_pairing_until_paired` (headless): with an empty `agent.json` the window's content is the pairing form; after setting a token and server URL it is the main view.
- [ ] **Step 2:** Run — FAIL.
- [ ] **Step 3:** Implement. Look: the web app's design system (white, green `#007a47`, Inter for text, Space Grotesk for headings; bundle the fonts as Avalonia assets), Fluent theme light.
- [ ] **Step 4:** Run — PASS.
- [ ] **Step 5: Commit** "Agent desktop app: pairing, status, log, run modes, tray".

### Task 5: Bundle, release, docs

**Files:**
- Modify: `.github/workflows/agent.yml` (publish `src/Ctrack.ReceiptAgent.Desktop` into the same `bundle/` folder; ad-hoc sign `ctrack-agent-gui` on macOS too; smoke test unchanged), `agent/README.txt` (start the app; CLI for headless; service), `docs/receipt-agent.md` (Setup with the app, Run modes, Background service per OS with the account/permissions, status.json), `docs/CHANGELOG.md`, CI `build-test` builds the Desktop project on Linux

- [ ] **Step 1:** Workflow and docs changes.
- [ ] **Step 2:** Push; CI `ci` and `agent` (all three bundles + smoke test) pass; each bundle contains both `ctrack-agent` and `ctrack-agent-gui` (add `test -x bundle/ctrack-agent-gui` (or `.exe`) to the Package step).
- [ ] **Step 3: Commit** "Agent 0.3.0: desktop app in the bundles; docs". Open the PR. Publishing 0.3.0 waits for the owner's go-ahead and a manual Windows check (pair, run while signed in, install and remove the service with UAC).
