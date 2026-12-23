using System.Windows;
using System.Windows.Threading;
using SimplePhoto.Services;

namespace SimplePhoto;

public partial class App : Application
{
    // Only one SimplePhotoCatalog may run at a time (any version: they share the same database).
    const string MutexName = @"Local\SimplePhoto.SingleInstance";
    const string ActivateEventName = @"Local\SimplePhoto.Activate";
    static Mutex? _singleInstance;
    static EventWaitHandle? _activateSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstance = new Mutex(initiallyOwned: true, MutexName, out bool firstInstance);
        if (!firstInstance)
        {
            // Already running: ask that copy to come to the front, then quit quietly.
            try { EventWaitHandle.OpenExisting(ActivateEventName).Set(); } catch { /* it is closing */ }
            Shutdown();
            return;
        }
        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        var listener = new Thread(() =>
        {
            while (_activateSignal.WaitOne())
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (MainWindow is not { } w) return;
                    if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
                    w.Show();
                    w.Activate();
                    w.Topmost = true;  // reliably bring it in front of other windows
                    w.Topmost = false;
                    w.Focus();
                });
            }
        }) { IsBackground = true, Name = "SingleInstanceListener" };
        listener.Start();

        // Any unexpected error is logged and shown, instead of the app silently closing.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("Unhandled error", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Unobserved task error", args.Exception);
            args.SetObserved();
        };
        Log.Info("SimplePhotoCatalog started");
        base.OnStartup(e);
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unexpected error", e.Exception);
        MessageBox.Show(
            $"Something went wrong:\n\n{e.Exception.Message}\n\nSimplePhotoCatalog will keep running. Details were saved to:\n{Log.FilePath}",
            "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
