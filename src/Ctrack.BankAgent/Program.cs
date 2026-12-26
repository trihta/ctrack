using System.Runtime.InteropServices;
using Ctrack.BankAgent;
using Ctrack.Banking;
using Ctrack.Plugins;
using Ctrack.ReceiptAgent;
using Ctrack.Versions;

// Talerino bank: keeps the key to your bank on this computer. Talerino asks, this program reads the bank and answers. The server never gets the key.
//   ctrack-bank pair <server-url> <code> [--name "Home PC"]   make a key and link this computer to your account
//   ctrack-bank run                                           answer while this runs (default)
//   ctrack-bank start on|off                                  start by itself when you sign in to this computer
//   ctrack-bank status                                        show how it is set
//   ctrack-bank forget                                        end the approvals at the bank and delete the key
//   ctrack-bank --version                                     the number of this build

if (args is ["--version" or "version"]) { Console.WriteLine($"Talerino Agent - Bank, {Build.Name(Build.Text)}"); return 0; }

var argList = args.ToList();
string? name = null;
var at = argList.IndexOf("--name");
if (at >= 0 && at + 1 < argList.Count) { name = argList[at + 1]; argList.RemoveRange(at, 2); }
if (argList.Remove("--background")) { Startup.HideWindow(); Console.SetOut(TextWriter.Null); Console.SetError(TextWriter.Null); }
var command = argList.Count > 0 ? argList[0] : "run";
var home = Home.OfThisPerson();

var cts = new CancellationTokenSource(); // not disposed: the handlers below can run after Main has returned
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
using var sigterm = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, s => { s.Cancel = true; cts.Cancel(); });

try
{
    switch (command)
    {
        case "pair": return await PairAsync();
        case "run": return await RunAsync();
        case "start": return Start(argList.ElementAtOrDefault(1));
        case "status":
            var here = home.Load();
            Console.WriteLine($"Program: {Build.Name(Build.Text)}\nServer:  {here?.Server ?? "(not paired)"}\nKey:     {(here is null ? "none" : home.Folder)}\nStarts:  {(Startup.Installed ? "automatically, when you sign in" : "only by hand")}");
            return 0;
        case "forget": return await ForgetAsync();
        default: Console.Error.WriteLine($"Unknown command '{command}'. Commands: pair, run, start on|off, status, forget."); return 2;
    }
}
catch (OperationCanceledException) when (cts.IsCancellationRequested) { return 0; }
catch (DisconnectedException e) { Startup.Uninstall(); Console.Error.WriteLine($"{e.Message} The key was kept. To connect again: ctrack-bank pair, with a new code. To delete the key: ctrack-bank forget."); return 3; }
catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException or WrongBuildException) { Console.Error.WriteLine(e.Message); return 1; }

async Task<int> PairAsync()
{
    if (argList.Count < 3) { Console.Error.WriteLine("Usage: ctrack-bank pair <server-url> <code> [--name \"Home PC\"]"); return 2; }
    if (ServerAddress.Problem(argList[1]) is { } problem) { Console.Error.WriteLine(problem); return 2; }
    // Root's files could not be read by the person, and the administrator is not the person.
    if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess) { Console.Error.WriteLine("Run this without sudo, as yourself."); return 2; }
    Console.WriteLine(home.Paired ? "Connecting with the key that is on this computer." : "Making your key. This takes a few seconds.");
    var server = ServerAddress.Clean(argList[1]);
    using var client = BankClient.For(server, null);
    await Runner.PairAsync(client, home, server, argList[2], name ?? Environment.MachineName, cts.Token);
    Console.WriteLine("Paired. The key is on this computer only, for your account only.");
    if (Startup.Install(Environment.ProcessPath!) is { } wrong) Console.WriteLine($"{wrong}\nAutomatic start is not set up. To start the program manually: ctrack-bank run");
    else Console.WriteLine("The program is running and starts automatically when you sign in to this computer (to turn this off: ctrack-bank start off).");
    Console.WriteLine("Go on in Talerino, Finance, Bank.");
    return 0;
}

int Start(string? how)
{
    if (how is not ("on" or "off")) { Console.Error.WriteLine("Usage: ctrack-bank start on|off"); return 2; }
    if (how == "on" && !home.Paired) { Console.Error.WriteLine("Pair this computer first."); return 2; }
    if ((how == "on" ? Startup.Install(Environment.ProcessPath!) : Startup.Uninstall()) is { } wrong) { Console.Error.WriteLine(wrong); return 1; }
    Console.WriteLine(how == "on" ? "The program starts automatically when you sign in." : "The program no longer starts automatically. The current session continues until you sign out.");
    return 0;
}

async Task<int> ForgetAsync()
{
    using var held = InstanceLock.TryAcquire(home.Folder, "bank.lock");
    if (held is null) { Console.Error.WriteLine("The program is running. Remove your data of the plugin Bank in Talerino, or stop the program, then try again."); return 4; }
    Pairing? p = null;
    try { p = home.Load(); } catch (InvalidOperationException) { /* it cannot be opened: then it can only be deleted */ }
    if (p is not null && await Runner.PluginOf(home, p, EnableBanking.Way(), _ => { }).EndAsync(new Storage(p.Box, p.Part)) is false)
        Console.WriteLine("The end of the approval could not be confirmed. It ends on its expiry date. To end it now, delete the application in your Enable Banking account.");
    home.Forget();
    Startup.Uninstall();
    Console.WriteLine("The key is deleted. Your entries in Talerino stay.");
    return 0;
}

async Task<int> RunAsync()
{
    if (home.Load() is not { Token.Length: > 0 } p) { Console.Error.WriteLine("This computer is not paired yet. Turn on the Bank plugin in Talerino, select your own computer and create a code."); return 2; }
    using var log = new AgentLog(Console.Out, Path.Combine(home.Folder, "logs"));
    using var held = InstanceLock.TryAcquire(home.Folder, "bank.lock");
    if (held is null) { Console.Error.WriteLine("It runs already."); return 4; }
    log.WriteLine($"Talerino Agent - Bank, {Build.Name(Build.Text)}, for {p.Server}");
    using var client = BankClient.For(p.Server, p.Token);
    try { await new Runner(client, Runner.PluginOf(home, p, EnableBanking.Way(), log.WriteLine), log).RunAsync(cts.Token); return 0; }
    catch (Exception e) when (e is not (OperationCanceledException or DisconnectedException)) { log.WriteLine($"Stopped: {e.GetType().Name}"); throw; }
}
