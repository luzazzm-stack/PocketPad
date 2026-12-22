namespace PocketPad.App;

public partial class App : System.Windows.Application
{
    private const string MutexName = "PocketPadForPC_SingleInstance";
    private const string ShowEventName = "PocketPadForPC_ShowWindow";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private Thread? _waiter;
    private volatile bool _shuttingDown;

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        // Single instance: double-clicking the icon while PocketPad is in the
        // tray must bring the existing window back, not silently do nothing
        // (a second copy could never bind the ports anyway).
        // Guarded: these are session-namespace objects carrying the creating
        // account's DACL. Setup can be elevated with a DIFFERENT admin account
        // than the one at the keyboard (over-the-shoulder UAC), so a later
        // launch under another account hits an object it cannot open and the
        // constructor throws UnauthorizedAccessException straight out of
        // OnStartup — an unhandled-exception dialog instead of an app.
        bool isFirst;
        try
        {
            _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out isFirst);
        }
        catch (UnauthorizedAccessException)
        {
            // Someone else's instance owns the name. Treat it as "not first"
            // and try to raise theirs rather than dying.
            isFirst = false;
        }
        if (!isFirst)
        {
            try
            {
                using var wake = EventWaitHandle.OpenExisting(ShowEventName);
                wake.Set(); // tell the running instance to show its window
            }
            catch (WaitHandleCannotBeOpenedException) { /* races app shutdown; nothing to do */ }
            catch (UnauthorizedAccessException)
            {
                // Running under another account: its window cannot be raised
                // from here. Say so, unless nobody asked for a window.
                if (!e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase)))
                    System.Windows.MessageBox.Show(
                        "PocketPad is already running under another Windows account.",
                        "PocketPad", System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Information);
            }
            Shutdown();
            return;
        }

        try
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        }
        catch (UnauthorizedAccessException)
        {
            // Same cross-account case; without the signal a second launch just
            // cannot raise this window, which beats refusing to start.
            _showEvent = null;
        }
        // "--tray": started by Windows at sign-in (installer's logon task). Run in the
        // tray only - phones (Wi-Fi or USB) can connect at once, no window in the way.
        bool trayOnly = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        var window = new MainWindow();
        if (window.StartupFailed)
        {
            // The ports were taken; the window has already explained that and
            // queued Shutdown(). Showing it, or starting the waiter, would only
            // put UI on screen on the way back out.
            return;
        }

        if (_showEvent is null)
        {
            // No cross-launch signal available, so a second launch cannot raise
            // this window — but the app itself works fine. Run without it.
            if (!trayOnly) window.Show();
            return;
        }

        // Waits forever, waking once per "please show yourself" signal.
        _waiter = new Thread(() =>
        {
            while (true)
            {
                try { _showEvent.WaitOne(); }
                catch (ObjectDisposedException) { return; }

                if (_shuttingDown) return;

                // The dispatcher can begin shutting down between the signal and
                // the call below — "Quit completely", or a startup bail-out. An
                // Invoke against it then throws on this background thread, where
                // nothing catches it, and an unhandled exception there takes the
                // whole process down with a crash dialog instead of exiting.
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                try
                {
                    Dispatcher.Invoke(window.ShowFromSecondLaunch);
                }
                catch (OperationCanceledException) { return; } // incl. TaskCanceledException
                catch (InvalidOperationException) { return; }  // dispatcher or window already gone
            }
        })
        { IsBackground = true, Name = "PocketPad.ShowSignal" };
        _waiter.Start();

        if (!trayOnly) window.Show();
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        // Wake the waiter and let it leave WaitOne() before the handle goes
        // away. Disposing a wait handle that a thread is blocked on is
        // documented as undefined behaviour and does not reliably surface as
        // the ObjectDisposedException the loop is written to expect.
        _shuttingDown = true;
        try { _showEvent?.Set(); } catch (ObjectDisposedException) { /* already gone */ }
        _waiter?.Join(TimeSpan.FromMilliseconds(250));

        _showEvent?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
