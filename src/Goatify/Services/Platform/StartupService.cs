using System.IO;
using Goatify.Infrastructure;
using Microsoft.Win32;

namespace Goatify.Services.Platform;

/// <summary>Registers or removes Goatify in the current user's Windows startup list.</summary>
public sealed class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Goatify";

    public bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
                return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value);
            }
            catch (Exception ex)
            {
                Log.Warn("Could not read startup registry entry", ex);
                return false;
            }
        }
    }

    public void SetEnabled(bool enabled, bool startMinimized = true)
    {
        try
        {
            if (enabled)
            {
                var exe = GetExecutablePath();
                if (exe == null)
                {
                    Log.Warn("Startup registration skipped: executable path is not suitable.");
                    return;
                }
                using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
                key?.SetValue(ValueName, BuildCommand(exe, startMinimized), RegistryValueKind.String);
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
                key?.DeleteValue(ValueName, false);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Could not update startup registry entry", ex);
        }
    }

    /// <summary>Makes the registry match the user's setting without throwing.</summary>
    public void Reconcile(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                if (IsEnabled) SetEnabled(false);
                return;
            }

            var exe = GetExecutablePath();
            if (exe == null) return;

            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            var current = key?.GetValue(ValueName) as string;
            var desired = BuildCommand(exe, true);
            if (!string.Equals(current, desired, StringComparison.OrdinalIgnoreCase))
            {
                SetEnabled(true, true);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Could not reconcile startup entry", ex);
        }
    }

    private static string? GetExecutablePath()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!File.Exists(path)) return null;

        var fileName = Path.GetFileName(path);
        if (fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("testhost.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("iisexpress.exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return path;
    }

    private static string BuildCommand(string executablePath, bool startMinimized)
        => $"\"{executablePath}\"" + (startMinimized ? " --minimized" : "");
}
