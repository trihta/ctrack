namespace Ctrack.ReceiptAgent;

/// <summary>Whether a folder is a good place for the agent, and whether the installed service runs from it.</summary>
public static class ServiceFolder
{
    /// <summary>What to tell when the service was installed from another folder, or null.</summary>
    public static string? Elsewhere(string? installedIn, string agentDir, bool? windows = null) => null;

    /// <summary>Windows: what to tell when other accounts of the computer may be able to change the programs here, or null.</summary>
    public static string? Risk(string agentDir) => OperatingSystem.IsWindows()
        ? Risk(agentDir, Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? "",
            [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)])
        : null;

    /// <param name="users">The folder that holds the user profiles, usually C:\Users.</param>
    internal static string? Risk(string agentDir, string users, IReadOnlyList<string> programFiles) => null;
}
