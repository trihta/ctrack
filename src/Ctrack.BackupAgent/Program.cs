using System.Runtime.InteropServices;
using System.Text.Json;
using Ctrack.BackupAgent;
using Ctrack.ReceiptAgent;
using Ctrack.Versions;

// Talerino backup: saves copies of your Talerino data in a folder of this computer. Folder, schedule and how many copies are kept
// are set in Talerino.
//   ctrack-backup pair <server-url> <code> [--name "Home PC"]   link this computer to your account
//   ctrack-backup run                                           make the copies while this runs (default)
//   ctrack-backup allow-share \\nas\backup                     Windows: confirm a folder on another computer
//   ctrack-backup status                                        show what is set and which copies there are
//   ctrack-backup service install [<folder>]                    run in the background without anyone signed in
//   ctrack-backup service allow <folder>                        let the service write to another folder
//   ctrack-backup service uninstall|start|stop|status
//   ctrack-backup --version                                     the number of this build
// "run --service" is how the installed service starts the program.

if (args is ["--version" or "version"]) { Console.WriteLine($"Talerino Agent - Backup, {Build.Name(Build.Text)}"); return 0; }

var argList = args.ToList();
string? name = null;
var nameIndex = argList.IndexOf("--name");
if (nameIndex >= 0 && nameIndex + 1 < argList.Count) { name = argList[nameIndex + 1]; argList.RemoveRange(nameIndex, 2); }
var asService = argList.Remove("--service");
var command = argList.Count > 0 ? argList[0] : "run";
// Next to the program. (Run by "dotnet", as in tests, that is another folder than the process's.)
var directory = Environment.GetEnvironmentVariable("CTRACK_BACKUP_HOME") is { Length: > 0 } home ? home : Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

var cts = new CancellationTokenSource(); // not disposed: the handlers below can run after Main has returned
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
using var sigterm = OperatingSystem.IsWindows() ? null
    : PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => { signal.Cancel = true; cts.Cancel(); });

BackupConfig config;
try { config = BackupConfig.Load(directory); }
catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
{
    if (command is "run" or "pair" or "status" or "allow-share")
    {
        // Never quotes the file: the token is in it.
        var text = $"{BackupConfig.FileName} cannot be read. Delete it and pair this computer again.";
        Console.Error.WriteLine(text);
        if (asService) using (var log = new AgentLog(Console.Out, Path.Combine(directory, "logs"))) log.WriteLine(text);
        return 2;
    }
    config = new BackupConfig();
}

try
{
    switch (command)
    {
        case "pair": return await PairAsync();
        case "status": return await StatusAsync();
        case "allow-share": return AllowShare(argList.ElementAtOrDefault(1));
        case "service": return await ServiceAsync(argList.ElementAtOrDefault(1) ?? "", argList.ElementAtOrDefault(2));
        case "run":
            return asService && OperatingSystem.IsWindows() ? await WindowsServiceHost.RunAsync(RunAsync, ServiceSpec.Backup.Name) : await RunAsync(cts.Token);
        default:
            Console.Error.WriteLine($"Unknown command '{command}'. Commands: pair, run, status, allow-share, service.");
            return 2;
    }
}
catch (OperationCanceledException) when (cts.IsCancellationRequested) { return 0; }
catch (TokenRefusedException ex) { Console.Error.WriteLine(ex.Message); return 3; }
catch (Exception ex) when (Expected(ex)) { Console.Error.WriteLine(ex.Message); return 1; }

static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException or BackupFailedException or WrongBuildException;

async Task<int> PairAsync()
{
    if (argList.Count < 3) { Console.Error.WriteLine("Usage: ctrack-backup pair <server-url> <code> [--name \"Home PC\"]"); return 2; }
    if (ServerAddress.Problem(argList[1]) is { } problem) { Console.Error.WriteLine(problem); return 2; }
    if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess && InstallingUser() is not "root" and var person)
    {
        Console.Error.WriteLine($"Run this without sudo, as {person}."); // root's file could not be read by the service
        return 2;
    }
    using var held = InstanceLock.TryAcquire(directory, "backup.lock");
    if (held is null) { Console.Error.WriteLine("Stop the backup program first: it would go on with the old pairing."); return 4; }
    config.Save(directory); // before the code is used: it works once, and would be lost if the token couldn't be kept
    using var client = BackupClient.For(argList[1], null);
    var token = await client.PairAsync(argList[2], name ?? Environment.MachineName, cts.Token);
    // Another account's or the server's copies may be in the folder: they get another mark, and stay.
    (config.ServerUrl, config.Token, config.Mark) = (ServerAddress.Clean(argList[1]), token, BackupConfig.NewMark());
    config.Save(directory);
    new BackupState().Save(directory);
    Console.WriteLine("Paired. Now choose the folder and schedule in Talerino, Backups.");
    Console.WriteLine($"Then start it with `ctrack-backup run`, or keep it in the background: {ServiceManager.Hint("install", program: ServiceSpec.Backup.Name)}.");
    return 0;
}

int AllowShare(string? share)
{
    if (share is null || !share.StartsWith(@"\\", StringComparison.Ordinal) || share.Split('\\', StringSplitOptions.RemoveEmptyEntries) is not [not ("?" or "."), _, ..])
    {
        Console.Error.WriteLine(@"Usage: ctrack-backup allow-share \\nas\backup");
        return 2;
    }
    using var held = InstanceLock.TryAcquire(directory, "backup.lock");
    if (held is null) { Console.Error.WriteLine("Stop the backup program first."); return 4; }
    config.Shares = [.. config.Shares.Append(share.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase)];
    config.Save(directory);
    Console.WriteLine($"Copies may go to {share}.");
    return 0;
}

async Task<int> StatusAsync()
{
    Console.WriteLine($"Program: {Build.Name(Build.Text)}");
    Console.WriteLine($"Server:  {(config.Paired ? config.ServerUrl : "(not paired)")}");
    if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Console.WriteLine($"Service: {Manager(null).Query()}");
    if (!config.Paired) return 0;
    using var client = BackupClient.For(config.ServerUrl, config.Token);
    var s = await client.HeartbeatAsync(new { state = "status" }, cts.Token);
    Console.WriteLine($"Saves:   {(s.System ? "the whole server, encrypted" : "your data")}");
    Console.WriteLine($"Folder:  {s.Folder ?? "(not chosen yet)"}");
    Console.WriteLine($"Planned: every {s.Every} at {s.At}{(s.Paused ? ", paused" : "")}; keeps the newest {s.KeepLast} and one a month for {s.KeepMonths} months");
    if (s.Folder is not null && config.FolderProblem(s.Folder) is { } wrong) Console.WriteLine($"Problem: {wrong}");
    else if (s.Folder is not null && Directory.Exists(CopyStore.FolderIn(s.Folder)))
        foreach (var (copy, _) in new CopyStore(s.Folder, config.Mark).Copies().OrderByDescending(c => c.At)) Console.WriteLine($"  {copy}");
    return 0;
}

static string InstallingUser() => ServiceManager.InstallingUser(Environment.GetEnvironmentVariable, Environment.UserName);

IServiceManager Manager(string? folder) => ServiceManager.ForCurrentOs(InstallingUser(), ServiceSpec.Backup, folder is null ? null : CopyStore.FolderIn(folder));

async Task<int> ServiceAsync(string action, string? folder)
{
    const string program = "ctrack-backup";
    if (action is not ("install" or "allow" or "uninstall" or "start" or "stop" or "status") || action == "allow" && folder is null)
    {
        Console.Error.WriteLine("Usage: ctrack-backup service install [<folder>] | allow <folder> | uninstall | start | stop | status");
        return 2;
    }
    var manager = Manager(null);
    var state = manager.Query();
    if (action == "status") { Console.WriteLine($"Service: {state}{(manager.InstalledIn() is { } from ? $", runs from {from}" : "")}"); return 0; }
    if (!Environment.IsPrivilegedProcess)
    {
        Console.Error.WriteLine(OperatingSystem.IsWindows() ? "Run this from an administrator terminal." : "Run this with sudo.");
        return 5;
    }
    var exe = Environment.ProcessPath!;
    if (action is "install" or "allow" or "start" && ServiceFolder.Elsewhere(manager.InstalledIn(), directory) is { } elsewhere) { Console.Error.WriteLine(elsewhere); return 1; }
    if (action != "install" && state == ServiceState.NotInstalled) { Console.WriteLine("The service is not installed."); return action == "uninstall" ? 0 : 1; }

    string? error;
    if (action is "install" or "allow")
    {
        if (action == "install" && !config.Paired) { Console.Error.WriteLine("Pair this computer first: ctrack-backup pair <server-url> <code>"); return 2; }
        // The service may write to this one folder only, so it has to be known now.
        if (folder is null)
        {
            using var client = BackupClient.For(config.ServerUrl, config.Token);
            folder = (await client.HeartbeatAsync(new { state = "installing" }, cts.Token)).Folder;
        }
        if (folder is null) { Console.Error.WriteLine("Select the folder in Talerino first (Backups), or name it: ctrack-backup service install <folder>"); return 2; }
        // Before anything looks at it: the name may be the server's, and opening a share signs this computer in there.
        if (config.FolderProblem(argList.ElementAtOrDefault(2) is null ? folder : Path.GetFullPath(folder)) is { } wrong) { Console.Error.WriteLine(wrong); return 1; }
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (OperatingSystem.IsWindows() && folder.StartsWith(@"\\", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("The service cannot reach folders on other computers. Select a folder of this one, or use `ctrack-backup run`.");
            return 1;
        }
        if (!Directory.Exists(folder)) { Console.Error.WriteLine($"The folder {folder} is not there. Create it first."); return 1; }
        // Rights would be given to what a link points to.
        if (new DirectoryInfo(CopyStore.FolderIn(folder)).LinkTarget is not null) { Console.Error.WriteLine($"{CopyStore.FolderIn(folder)} is a link. Remove it first."); return 1; }
        manager = Manager(folder);
        error = action == "install"
            ? ServiceManager.RunInstall(manager.InstallCommands(exe, directory), program: program) ?? (OperatingSystem.IsWindows() ? ServiceManager.RunAll([manager.Start()]) : null)
            : ServiceManager.RunAll(manager.AllowCommands(exe, directory));
    }
    else
    {
        error = action == "uninstall" ? ServiceManager.RunUninstall(manager) : ServiceManager.RunAll([action == "start" ? manager.Start() : manager.Stop()]);
    }
    if (error is not null) { Console.Error.WriteLine(error); return 1; }
    Console.WriteLine(action switch
    {
        "install" => $"Service installed and started. It may write to {CopyStore.FolderIn(folder!)} only; after choosing another folder in Talerino, run `service allow <folder>`.",
        "allow" => $"The service may write to {CopyStore.FolderIn(folder!)}.",
        "uninstall" => "Service removed. The copies stay.",
        "start" => "Service started.",
        _ => "Service stopped.",
    });
    if (action == "install" && ServiceFolder.Risk(directory, program) is { } risk) Console.WriteLine($"Warning: {risk}");
    return 0;
}

async Task<int> RunAsync(CancellationToken ct)
{
    using var log = new AgentLog(Console.Out, Path.Combine(directory, "logs"));
    try
    {
        if (!config.Paired) { log.WriteLine("This computer is not paired yet. Get a code in Talerino, Backups, then: ctrack-backup pair https://your-ctrack-server <code>"); return 2; }
        using var instance = InstanceLock.TryAcquire(directory, "backup.lock");
        if (instance is null) { log.WriteLine("The backup program is already running in this folder."); return 4; }
        log.WriteLine($"Talerino Agent - Backup, {Build.Name(Build.Text)}, for {config.ServerUrl}");
        using var client = BackupClient.For(config.ServerUrl, config.Token);
        await new BackupRunner(client, config, directory, log).RunAsync(ct);
        return 0;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 0; }
    catch (TokenRefusedException ex) { log.WriteLine(ex.Message); return 3; }
    catch (Exception ex) when (Expected(ex)) { log.WriteLine(ex.Message); return 1; }
    catch (Exception ex) when (asService) { log.WriteLine($"error ({ex.GetType().Name})"); return 1; }
}
