namespace Ctrack.ReceiptAgent;

/// <summary>Whether a folder is a good place for the agent, and whether the installed service runs from it.</summary>
public static class ServiceFolder
{
    /// <summary>What to tell when the service was installed from another folder, or null.</summary>
    public static string? Elsewhere(string? installedIn, string agentDir, bool? windows = null)
    {
        static string Clean(string dir) => dir.TrimEnd('/', '\\');
        var comparison = windows ?? OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return installedIn is null || Clean(installedIn).Equals(Clean(agentDir), comparison) ? null
            : $"The service runs from {installedIn}. Remove it there first.";
    }

    /// <summary>Windows: what to tell when other accounts of the computer may be able to change the programs here, or null.</summary>
    public static string? Risk(string agentDir, string program = ServiceManager.Name) => OperatingSystem.IsWindows()
        ? Risk(agentDir, Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? "",
            [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)], program)
        : null;

    /// <param name="users">The folder that holds the user profiles, usually C:\Users.</param>
    internal static string? Risk(string agentDir, string users, IReadOnlyList<string> programFiles, string program = ServiceManager.Name)
    {
        static bool Below(string dir, string parent) => parent.Length > 0 && dir.StartsWith(parent.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase);
        // Any profile, not only this one: the service can be installed with another administrator's account.
        var safe = Below(agentDir, users) && !Below(agentDir + '\\', users.TrimEnd('\\') + @"\Public")
            || programFiles.Any(dir => Below(agentDir, dir));
        return safe ? null
            : $@"Other accounts of this computer may be able to change the programs in this folder. A safer place is %LOCALAPPDATA%\{program}.";
    }
}
