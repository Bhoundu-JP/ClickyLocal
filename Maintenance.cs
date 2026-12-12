using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace ClickyLocal;

// Temporary-file cleanup and startup apps. Both change the PC, so the caller asks first.
// Follows the tools in Open Ultron, src/ultron/server/pc_control.py (Apache 2.0).
public static class Maintenance
{
    // Files changed in the last day may be in use by an open program, so they are left alone.
    static IEnumerable<FileInfo> OldTempFiles()
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var cutoff = DateTime.Now.AddDays(-1);
        return new DirectoryInfo(Path.GetTempPath()).EnumerateFiles("*", options).Where(f => f.LastWriteTime < cutoff);
    }

    public static (int files, long bytes) TempSize()
    {
        int files = 0; long bytes = 0;
        foreach (var f in OldTempFiles()) { files++; try { bytes += f.Length; } catch (IOException) { } }
        return (files, bytes);
    }

    public static string CleanTemp()
    {
        int removed = 0; long bytes = 0;
        foreach (var f in OldTempFiles())
        {
            try { long size = f.Length; f.Delete(); removed++; bytes += size; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return $"Deleted {removed} temporary files and freed {bytes / 1048576.0:0} MB.";
    }

    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Switched-off entries are parked here, so they can be switched on again.
    const string Parked = @"Software\ClickyLocal\DisabledStartup";

    public static string StartupList()
    {
        static List<string> Names(string key)
        {
            using var k = Registry.CurrentUser.OpenSubKey(key);
            return k?.GetValueNames().Where(n => n.Length > 0).ToList() ?? new();
        }
        var on = Names(Run); var off = Names(Parked);
        return (on.Count == 0 ? "No startup apps for your account." : "Starting with Windows: " + string.Join(", ", on) + ".")
             + (off.Count > 0 ? " Switched off: " + string.Join(", ", off) + "." : "");
    }

    public static string SetStartup(string name, bool enabled)
    {
        using var from = Registry.CurrentUser.CreateSubKey(enabled ? Parked : Run);
        using var to = Registry.CurrentUser.CreateSubKey(enabled ? Run : Parked);
        var match = from.GetValueNames().FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (match == null) return $"I can't find \"{name}\" among the apps that are {(enabled ? "switched off" : "starting with Windows")}.";
        to.SetValue(match, from.GetValue(match, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!, from.GetValueKind(match));
        from.DeleteValue(match);
        return $"{match} will {(enabled ? "start" : "no longer start")} with Windows.";
    }
}
