using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Macify.Core;

/// <summary>
/// Spacebar previews in File Explorer come from the free, open-source QuickLook app (QL-Win).
/// Macify finds it, starts it alongside itself, and can install it with winget.
/// </summary>
public static class QuickLook
{
    public static string? FindExe()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        return new[]
        {
            Path.Combine(local, "Programs", "QuickLook", "QuickLook.exe"),
            Path.Combine(pf, "QuickLook", "QuickLook.exe"),
            Path.Combine(pf86, "QuickLook", "QuickLook.exe"),
        }.FirstOrDefault(File.Exists);
    }

    static string? StoreAumid() =>
        AppCatalog.Apps.FirstOrDefault(a => a.IsStore && a.Id.Contains("QuickLook", StringComparison.OrdinalIgnoreCase))?.Id;

    public static bool IsInstalled => FindExe() != null || StoreAumid() != null;
    public static bool IsRunning => Process.GetProcessesByName("QuickLook").Length > 0;

    public static void EnsureRunning()
    {
        if (IsRunning) return;
        string? exe = FindExe();
        if (exe != null) AppCatalog.Launch(exe);
        else if (StoreAumid() is string id) AppCatalog.Launch(@"shell:AppsFolder\" + id);
    }

    public static void Install()
    {
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe",
                "/c winget install --id QL-Win.QuickLook -e --accept-source-agreements --accept-package-agreements & pause")
            { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Error("quicklook install", ex); }
    }
}
