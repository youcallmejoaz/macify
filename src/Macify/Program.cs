using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Macify.Core;

namespace Macify;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        using var mutex = new Mutex(true, "Macify.SingleInstance.v1", out bool first);
        using var openSettings = new EventWaitHandle(false, EventResetMode.AutoReset, "Macify.OpenSettings.v1");
        if (!first)
        {
            openSettings.Set(); // second launch → bring up Settings in the running copy
            return;
        }

        bool firstRun = !File.Exists(Path.Combine(Settings.Dir, "settings.json"));
        Settings.Load();

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Macify;component/Resources/Styles.xaml") });

        app.DispatcherUnhandledException += (_, e) => { Log.Error("ui", e.Exception); e.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error("fatal", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));
            Shell.Current?.EmergencyRestore();
        };
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error("task", e.Exception); e.SetObserved(); };
        app.SessionEnding += (_, _) => Shell.Current?.RestoreSystem();

        app.Startup += (_, _) =>
        {
            var shell = new Shell();
            shell.Start();
            ThreadPool.RegisterWaitForSingleObject(openSettings, (_, _) => app.Dispatcher.BeginInvoke(shell.OpenSettings), null, -1, false);
            if (firstRun || Array.Exists(args, a => a.Equals("--settings", StringComparison.OrdinalIgnoreCase)))
                app.Dispatcher.BeginInvoke(shell.OpenSettings, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        };
        app.Run();
    }
}
