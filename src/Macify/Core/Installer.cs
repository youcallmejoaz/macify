using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Win32;

namespace Macify.Core;

/// <summary>
/// Keeps Macify at one fixed place (%LocalAppData%\Programs\Macify) so the "start at login" entry never points at a
/// Downloads folder or a temp folder inside a zip. Running a new download replaces the installed copy (update).
/// </summary>
public static class Installer
{
    public const string MutexName = "Macify.SingleInstance.v1";
    public const string QuitEventName = "Macify.Quit.v1";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Macify");
    public static string InstalledExe => Path.Combine(InstallDir, "Macify.exe");
    static string CurrentExe => Environment.ProcessPath ?? "";

    public static bool IsRunningInstalled =>
        string.Equals(Path.GetFullPath(CurrentExe), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);

    /// <summary>Copy this exe to the install folder (closing a running copy first) and start it from there.
    /// Returns true if the installed copy was started and this process should exit.</summary>
    public static bool InstallAndRelaunch(string[] args)
    {
        try
        {
            Directory.CreateDirectory(InstallDir);
            bool same = SameFile(CurrentExe, InstalledExe);
            if (same && Mutex.TryOpenExisting(MutexName, out var running))
            {
                // already installed and running: just bring up its Settings, like opening the app again
                running.Dispose();
                try { using var open = EventWaitHandle.OpenExisting("Macify.OpenSettings.v1"); open.Set(); } catch { }
                return true;
            }
            if (!same)
            {
                StopRunningCopy();
                string tmp = InstalledExe + ".new";
                File.Copy(CurrentExe, tmp, true);
                for (int i = 0; ; i++)
                {
                    try { File.Move(tmp, InstalledExe, true); break; }
                    catch (IOException) when (i < 20) { Thread.Sleep(250); } // old copy still shutting down
                }
            }
            CreateStartMenuShortcut();
            var passArgs = args.Where(a => !a.Equals("--installed", StringComparison.OrdinalIgnoreCase)).Append("--installed").Append("--settings");
            Process.Start(new ProcessStartInfo(InstalledExe, string.Join(" ", passArgs)) { UseShellExecute = false, WorkingDirectory = InstallDir });
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("install", ex);
            return false; // keep running from where we are rather than not at all
        }
    }

    static bool SameFile(string a, string b)
    {
        try
        {
            if (!File.Exists(b)) return false;
            var fa = new FileInfo(a); var fb = new FileInfo(b);
            return fa.Length == fb.Length && fa.LastWriteTimeUtc == fb.LastWriteTimeUtc;
        }
        catch { return false; }
    }

    /// <summary>Ask a running Macify to quit, and wait until it has.</summary>
    static void StopRunningCopy()
    {
        if (!Mutex.TryOpenExisting(MutexName, out var m)) return;
        m.Dispose();
        try { using var quit = EventWaitHandle.OpenExisting(QuitEventName); quit.Set(); } catch { }
        for (int i = 0; i < 40 && Mutex.TryOpenExisting(MutexName, out var still); i++) { still.Dispose(); Thread.Sleep(250); }
    }

    static void CreateStartMenuShortcut()
    {
        try
        {
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            string lnk = Path.Combine(dir, "Macify.lnk");
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return;
            dynamic sh = Activator.CreateInstance(t)!;
            dynamic sc = sh.CreateShortcut(lnk);
            sc.TargetPath = InstalledExe;
            sc.WorkingDirectory = InstallDir;
            sc.Description = "Macify";
            sc.Save();
        }
        catch (Exception ex) { Log.Error("shortcut", ex); }
    }

    /// <summary>Register (or remove) the login entry. Also clears a "disabled" mark left in Task Manager's Startup apps,
    /// because the Macify toggle is the switch that counts.</summary>
    public static void SetStartAtLogin(bool on)
    {
        SetInstantStartup(on && Settings.Current.InstantStartup);
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey, true);
            string exe = IsRunningInstalled || !File.Exists(InstalledExe) ? CurrentExe : InstalledExe;
            string want = $"\"{exe}\" --startup";
            if (on)
            {
                if (k.GetValue("Macify") as string != want) k.SetValue("Macify", want);
                using var a = Registry.CurrentUser.CreateSubKey(ApprovedKey, true);
                if (a.GetValue("Macify") is byte[] b && b.Length > 0 && (b[0] & 1) == 1)
                    a.SetValue("Macify", new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
            }
            else
            {
                if (k.GetValue("Macify") != null) k.DeleteValue("Macify");
            }
        }
        catch (Exception ex) { Log.Error("startup", ex); }
    }

    const string SerializeKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize";

    /// <summary>Windows holds back login apps for several seconds after the desktop appears. This per-user switch
    /// (no admin) lets them start straight away, so the Dock and menu bar are there as soon as the desktop is.
    /// It applies to this user's other startup apps too.</summary>
    public static void SetInstantStartup(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(SerializeKey, true);
            if (on)
            {
                if (k.GetValue("StartupDelayInMSec") is not int v || v != 0) k.SetValue("StartupDelayInMSec", 0, RegistryValueKind.DWord);
                if (k.GetValue("WaitForIdleState") is not int w || w != 0) k.SetValue("WaitForIdleState", 0, RegistryValueKind.DWord);
            }
            else
            {
                if (k.GetValue("StartupDelayInMSec") != null) k.DeleteValue("StartupDelayInMSec");
                if (k.GetValue("WaitForIdleState") != null) k.DeleteValue("WaitForIdleState");
            }
        }
        catch (Exception ex) { Log.Error("instant startup", ex); }
    }

    // ------------------------------------------------------------------ crash recovery
    static string CrashFile => Path.Combine(Settings.Dir, "crashes.txt");

    /// <summary>After a fatal crash, start a fresh copy, unless it has crashed 3 times in 10 minutes (crash loop).</summary>
    public static void RestartAfterCrash()
    {
        try
        {
            var now = DateTime.UtcNow;
            var recent = (File.Exists(CrashFile) ? File.ReadAllLines(CrashFile) : Array.Empty<string>())
                .Select(l => DateTime.TryParse(l, null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d : DateTime.MinValue)
                .Where(d => now - d < TimeSpan.FromMinutes(10)).Append(now).ToList();
            File.WriteAllLines(CrashFile, recent.Select(d => d.ToString("o")));
            if (recent.Count > 3) { Log.Info("crash loop: not restarting"); return; }
            Process.Start(new ProcessStartInfo(CurrentExe, "--restarted") { UseShellExecute = false });
        }
        catch { }
    }
}
