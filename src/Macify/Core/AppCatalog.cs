using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Macify.Core;

public sealed class CatalogApp
{
    public string Name { get; init; } = "";
    /// <summary>The AppsFolder id (AUMID for Store apps, known-folder path for desktop apps).</summary>
    public string Id { get; init; } = "";
    public string Launch => @"shell:AppsFolder\" + Id;
    public string? ExePath { get; init; }
    public bool IsStore => Id.Contains('!');
}

/// <summary>Every app in the Start menu ("shell:AppsFolder"), including Store apps.</summary>
public static class AppCatalog
{
    static List<CatalogApp> _apps = new();
    static Dictionary<string, CatalogApp> _byExe = new(StringComparer.OrdinalIgnoreCase);
    static Dictionary<string, CatalogApp> _byId = new(StringComparer.OrdinalIgnoreCase);
    static bool _loading;
    public static event Action? Loaded;
    static DateTime _loaded = DateTime.MinValue;
    public static IReadOnlyList<CatalogApp> Apps => _apps;

    public static bool IsLoaded => _loaded != DateTime.MinValue;

    /// <summary>Reads the Start-menu app list on a low-priority background thread.</summary>
    public static Task RefreshAsync()
    {
        var tcs = new TaskCompletionSource();
        if (_loading) { tcs.TrySetResult(); return tcs.Task; }
        _loading = true;
        var t = new System.Threading.Thread(() =>
        {
            try
            {
                var apps = Enumerate();
                var byExe = new Dictionary<string, CatalogApp>(StringComparer.OrdinalIgnoreCase);
                var byId = new Dictionary<string, CatalogApp>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in apps)
                {
                    if (a.ExePath != null) byExe.TryAdd(a.ExePath, a);
                    byId.TryAdd(a.Id, a);
                }
                _apps = apps; _byExe = byExe; _byId = byId;
                _loaded = DateTime.Now;
            }
            catch (Exception ex) { Log.Error("app catalog", ex); }
            _loading = false;
            tcs.TrySetResult();
            try { System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Loaded?.Invoke()); } catch { }
        });
        t.SetApartmentState(System.Threading.ApartmentState.STA);
        t.IsBackground = true;
        t.Priority = System.Threading.ThreadPriority.BelowNormal;
        t.Start();
        return tcs.Task;
    }

    public static void RefreshIfStale()
    {
        if ((DateTime.Now - _loaded).TotalMinutes > 10) _ = RefreshAsync();
    }

    static List<CatalogApp> Enumerate()
    {
        var result = new List<CatalogApp>();
        Type? t = Type.GetTypeFromProgID("Shell.Application");
        if (t == null) return result;
        dynamic shell = Activator.CreateInstance(t)!;
        dynamic folder = shell.NameSpace("shell:AppsFolder");
        if (folder == null) return result;
        foreach (dynamic item in folder.Items())
        {
            try
            {
                string name = item.Name;
                string id = item.Path;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id)) continue;
                if (id.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                string lower = name.ToLowerInvariant();
                if (lower.Contains("uninstall") || lower.EndsWith(" readme") || lower.Contains("documentation")) continue;
                result.Add(new CatalogApp { Name = name, Id = id, ExePath = ResolveExe(id) });
            }
            catch { }
        }
        return result.GroupBy(a => a.Name + "|" + a.Id).Select(g => g.First()).OrderBy(a => a.Name).ToList();
    }

    static readonly Regex KnownFolderPath = new(@"^\{([0-9A-Fa-f\-]{36})\}\\(.+)$");

    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>"{GUID}\Google\Chrome\Application\chrome.exe" -> "C:\Program Files\Google\Chrome\Application\chrome.exe".</summary>
    public static string? ResolveExe(string id)
    {
        try
        {
            if (File.Exists(id) && id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return id;
            var m = KnownFolderPath.Match(id);
            if (!m.Success) return null;
            if (SHGetKnownFolderPath(Guid.Parse(m.Groups[1].Value), 0, IntPtr.Zero, out IntPtr p) != 0) return null;
            string root = Marshal.PtrToStringUni(p)!;
            Marshal.FreeCoTaskMem(p);
            string full = Path.Combine(root, m.Groups[2].Value);
            return File.Exists(full) ? full : null;
        }
        catch { return null; }
    }

    public static CatalogApp? FindByExe(string exe) => exe != null && _byExe.TryGetValue(exe, out var a) ? a : null;

    public static CatalogApp? FindByAumid(string aumid) => aumid != null && _byId.TryGetValue(aumid, out var a) ? a : null;

    public static void Launch(string target, string? args = null)
    {
        try
        {
            if (target.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
            else
            {
                var psi = new ProcessStartInfo(target) { UseShellExecute = true, Arguments = args ?? "" };
                // many apps expect to start in their own folder, not Macify's
                if (System.IO.Path.IsPathRooted(target) && System.IO.File.Exists(target))
                    psi.WorkingDirectory = System.IO.Path.GetDirectoryName(target) ?? "";
                Process.Start(psi);
            }
        }
        catch (Exception ex) { Log.Error("launch " + target, ex); }
    }

    public static void Open(string uriOrPath)
    {
        try { Process.Start(new ProcessStartInfo(uriOrPath) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("open " + uriOrPath, ex); }
    }

    public static void Reveal(string path)
    {
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { }
    }
}
