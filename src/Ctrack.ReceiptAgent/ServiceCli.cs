namespace Ctrack.ReceiptAgent;

/// <summary><c>ctrack-agent service install|uninstall|start|stop|status</c>.</summary>
internal static class ServiceCli
{
    public static int Run(string action, AgentConfig config, bool customConfig)
    {
        if (action is not ("install" or "uninstall" or "start" or "stop" or "status"))
        {
            Console.Error.WriteLine("Usage: ctrack-agent service install|uninstall|start|stop|status");
            return 2;
        }
        // With sudo the installing user is SUDO_USER, not root.
        var user = Environment.GetEnvironmentVariable("SUDO_USER") is { Length: > 0 } sudo ? sudo : Environment.UserName;
        var manager = ServiceManager.ForCurrentOs(user);
        if (action == "status")
        {
            Console.WriteLine($"Service: {Describe(manager.Query())}");
            return 0;
        }
        if (manager.NeedsElevation && !Environment.IsPrivilegedProcess)
        {
            Console.Error.WriteLine(OperatingSystem.IsWindows() ? "Run this from an administrator terminal." : "Run this with sudo.");
            return 5;
        }
        if (action == "install") return Install(manager, config, customConfig, user);

        if (manager.Query() == ServiceState.NotInstalled)
        {
            Console.WriteLine("The service is not installed.");
            return action == "uninstall" ? 0 : 1;
        }
        var commands = action switch { "uninstall" => manager.UninstallCommands(), "start" => [manager.Start()], _ => [manager.Stop()] };
        if (!RunAll(commands)) return 1;
        Console.WriteLine(action switch { "uninstall" => "Service removed.", "start" => "Service started.", _ => "Service stopped." });
        return 0;
    }

    private static int Install(IServiceManager manager, AgentConfig config, bool customConfig, string user)
    {
        // The service always uses the folder of the program it runs.
        if (customConfig) { Console.Error.WriteLine("The service uses agent.json next to ctrack-agent; leave out --config."); return 2; }
        var exe = Environment.ProcessPath!;
        if (!RunAll(manager.InstallCommands(exe, Path.GetDirectoryName(exe)!))) return 1;
        if (OperatingSystem.IsWindows()) Console.WriteLine("Service installed. Start it with: ctrack-agent service start");
        else Console.WriteLine($"Service installed and started; it runs as {user}.");
        if (config.Token.Length == 0) Console.WriteLine("This agent is not paired yet: run ctrack-agent pair before it can work.");
        return 0;
    }

    private static string Describe(ServiceState state) => state switch
    {
        ServiceState.NotInstalled => "not installed",
        ServiceState.Stopped => "stopped",
        ServiceState.Running => "running",
        _ => "unknown",
    };

    /// <summary>Runs the steps in order and stops at the first that fails, showing what the program said.</summary>
    private static bool RunAll(IReadOnlyList<ServiceCommand> commands)
    {
        foreach (var command in commands)
        {
            var result = ServiceManager.Run(command);
            if (result.ExitCode == 0) continue;
            // Already in the wanted state (also the stop before a removal).
            if (command.FileName == "sc.exe" && result.ExitCode is WindowsServiceManager.AlreadyRunning or WindowsServiceManager.NotRunning) continue;
            Console.Error.WriteLine($"{command.FileName} {string.Join(' ', command.Arguments)} failed ({result.ExitCode}):");
            Console.Error.WriteLine(result.Output.Trim());
            return false;
        }
        return true;
    }
}
