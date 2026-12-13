using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Macify.Core;

namespace Macify;

public static class Program
{
    static bool Has(string[] args, string flag) => Array.Exists(args, a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

    [STAThread]
    public static void Main(string[] args)
    {
        // Run from a fixed place so "start at login" always finds the exe (a download or zip temp folder can vanish).
        if (!Installer.IsRunningInstalled && !Has(args, "--portable") && Installer.InstallAndRelaunch(args)) return;

        // A copy that is restarting (after a crash, update or install) waits for the old one to let go.
        bool waitForOld = Has(args, "--restarted") || Has(args, "--installed");
        var mutex = new Mutex(false, Installer.MutexName);
        bool owned;
        try { owned = mutex.WaitOne(waitForOld ? 15000 : 0); }
        catch (AbandonedMutexException) { owned = true; } // previous copy crashed while holding it

        using var openSettings = new EventWaitHandle(false, EventResetMode.AutoReset, "Macify.OpenSettings.v1");
        if (!owned)
        {
            openSettings.Set(); // second launch → bring up Settings in the running copy
            return;
        }
        using var quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.QuitEventName);

        bool firstRun = !File.Exists(Path.Combine(Settings.Dir, "settings.json"));
        Settings.Load();

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Macify;component/Resources/Styles.xaml") });

        app.DispatcherUnhandledException += (_, e) => { Log.Error("ui", e.Exception); e.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error("fatal", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));
            Shell.Current?.EmergencyRestore();
            if (e.IsTerminating)
            {
                try { mutex.ReleaseMutex(); } catch { }
                Installer.RestartAfterCrash();
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error("task", e.Exception); e.SetObserved(); };
        app.SessionEnding += (_, _) => Shell.Current?.RestoreSystem();

        app.Startup += (_, _) =>
        {
            var shell = new Shell();
            shell.Start();
            ThreadPool.RegisterWaitForSingleObject(openSettings, (_, _) => app.Dispatcher.BeginInvoke(shell.OpenSettings), null, -1, false);
            ThreadPool.RegisterWaitForSingleObject(quitSignal, (_, _) => app.Dispatcher.BeginInvoke(shell.Quit), null, -1, true);
            bool atLogin = Has(args, "--startup") || Has(args, "--restarted");
            if (!atLogin && (firstRun || Has(args, "--settings")))
                app.Dispatcher.BeginInvoke(shell.OpenSettings, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        };
        app.Run();
        try { mutex.ReleaseMutex(); } catch { }
        mutex.Dispose();
    }
}
