using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Ctrack.ReceiptAgent;
using Microsoft.Win32;

namespace Ctrack.BankAgent;

/// <summary>
/// Starts the program when the person signs in to the computer, as that person. Not a service: a service is another account, and the key is
/// for the person's own.
/// </summary>
public static class Startup
{
    private const string Name = "ctrack-bank", RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string UnitFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "systemd", "user", Name + ".service");

    public static string Unit(string exe) => $"""
        [Unit]
        Description=cTrack Agent - Bank
        After=network-online.target

        [Service]
        ExecStart="{exe.Replace("%", "%%").Replace("\"", "\\\"")}" run
        Restart=on-failure
        RestartSec=60
        RestartPreventExitStatus=2 3 4
        NoNewPrivileges=true

        [Install]
        WantedBy=default.target

        """.Replace("\r", "");

    /// <summary>What went wrong, or null.</summary>
    public static string? Install(string exe)
    {
        if (OperatingSystem.IsWindows())
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey)) key.SetValue(Name, $"\"{exe}\" run --background");
            Process.Start(new ProcessStartInfo(exe, ["run", "--background"]) { UseShellExecute = false, CreateNoWindow = true })?.Dispose();
            return null;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(UnitFile)!);
        File.WriteAllText(UnitFile, Unit(exe));
        return Systemctl("daemon-reload") ?? Systemctl("enable", Name) ?? Systemctl("restart", Name);
    }

    public static string? Uninstall()
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(Name, throwOnMissingValue: false);
            return null;
        }
        if (!File.Exists(UnitFile)) return null;
        var wrong = Systemctl("disable", "--now", Name);
        File.Delete(UnitFile);
        return wrong ?? Systemctl("daemon-reload");
    }

    public static bool Installed
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return File.Exists(UnitFile);
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) is not null;
        }
    }

    private static string? Systemctl(params string[] args)
    {
        try
        {
            using var p = Process.Start(HiddenProgram.Info("systemctl", ["--user", .. args]))!;
            var text = p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? null : $"systemctl --user {args[0]} failed: {text.Trim()}";
        }
        catch (System.ComponentModel.Win32Exception) { return "systemd isn't there. Start `ctrack-bank run` in another way when you sign in."; }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll")] private static extern bool FreeConsole();

    /// <summary>Windows gives a program that starts at sign-in a window. This closes it.</summary>
    public static void HideWindow() { if (OperatingSystem.IsWindows()) FreeConsole(); }
}
