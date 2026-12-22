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
        var user = ServiceManager.InstallingUser(Environment.GetEnvironmentVariable, Environment.UserName);
        var manager = ServiceManager.ForCurrentOs(user);
        if (action == "status")
        {
            Console.WriteLine($"Service: {Describe(manager.Query())}{(manager.InstalledIn() is { } folder ? $", runs from {folder}" : "")}");
            return 0;
        }
        if (manager.NeedsElevation && !Environment.IsPrivilegedProcess)
        {
            Console.Error.WriteLine(OperatingSystem.IsWindows() ? "Run this from an administrator terminal." : "Run this with sudo.");
            return 5;
        }
        // Two folders, one service: starting or installing it here would be about the other folder's agent.
        if (action is "install" or "start" && ServiceFolder.Elsewhere(manager.InstalledIn(), Path.GetDirectoryName(Environment.ProcessPath!)!) is { } elsewhere)
        {
            Console.Error.WriteLine(elsewhere);
            return 1;
        }
        if (action == "install") return Install(manager, config, customConfig, user);

        if (manager.Query() == ServiceState.NotInstalled)
        {
            Console.WriteLine("The service is not installed.");
            return action == "uninstall" ? 0 : 1;
        }
        var commands = action switch { "uninstall" => manager.UninstallCommands(), "start" => [manager.Start()], _ => [manager.Stop()] };
        if (Failed(ServiceManager.RunAll(commands))) return 1;
        Console.WriteLine(action switch { "uninstall" => "Service removed.", "start" => "Service started.", _ => "Service stopped." });
        return 0;
    }

    private static int Install(IServiceManager manager, AgentConfig config, bool customConfig, string user)
    {
        // The service always uses the folder of the program it runs.
        if (customConfig) { Console.Error.WriteLine("The service uses agent.json next to ctrack-agent; leave out --config."); return 2; }
        var exe = Environment.ProcessPath!;
        if (Failed(ServiceManager.RunInstall(manager.InstallCommands(exe, Path.GetDirectoryName(exe)!)))) return 1;
        if (OperatingSystem.IsWindows()) Console.WriteLine($"Service installed. Start it with {ServiceManager.Hint("start")}.");
        else Console.WriteLine($"Service installed and started; it runs as {user}.");
        if (ServiceFolder.Risk(Path.GetDirectoryName(exe)!) is { } risk) Console.WriteLine($"Warning: {risk}");
        if (config.Token.Length == 0) Console.WriteLine($"This agent is not paired yet: run `ctrack-agent pair`, then {ServiceManager.Hint("start")}.");
        return 0;
    }

    private static string Describe(ServiceState state) => state switch
    {
        ServiceState.NotInstalled => "not installed",
        ServiceState.Stopped => "stopped",
        ServiceState.Running => "running",
        _ => "unknown",
    };

    private static bool Failed(string? error)
    {
        if (error is not null) Console.Error.WriteLine(error);
        return error is not null;
    }
}
