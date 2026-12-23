using System.Windows;
using DeskExtend.Core;

namespace DeskExtend;

public partial class App : Application
{
    Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, x) =>
        {
            Log.Write("Unexpected error: " + x.Exception);
            x.Handled = true;
            if (MainWindow is not { IsLoaded: true }) { MessageBox.Show("DeskExtend could not start.\n\n" + x.Exception.Message, "DeskExtend"); Shutdown(1); }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, x) => Log.Write("Fatal error: " + x.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, x) => { Log.Write("Background error: " + x.Exception); x.SetObserved(); };

        if (e.Args is ["--install", var target, var process])
        {
            try { Updater.FinishInstall(target, int.Parse(process)); }
            catch (Exception x)
            {
                Log.Write("Installing the update failed: " + x);
                MessageBox.Show("The update could not be installed. Open DeskExtend and try again.\n\n" + x.Message, "DeskExtend");
            }
            Shutdown();
            return;
        }

        if (e.Args is [ExtraScreen.InstallArgument])
        {
            int code = 0;
            try { ExtraScreen.Install(); }
            catch (Exception x) { Log.Write("Installing the extra screen failed: " + x); code = 1; }
            Shutdown(code);
            return;
        }

        // After an update the previous copy needs a moment to close.
        _single = new Mutex(false, "DeskExtend.SingleInstance");
        bool mine;
        try { mine = _single.WaitOne(e.Args.Contains("--updated") ? 15000 : 0); }
        catch (AbandonedMutexException) { mine = true; }
        if (!mine)
        {
            MessageBox.Show("DeskExtend is already open. Look for it in the taskbar.", "DeskExtend");
            Shutdown();
            return;
        }
        Log.Write($"DeskExtend {Updater.Current} started");
        new MainWindow().Show();
    }
}
