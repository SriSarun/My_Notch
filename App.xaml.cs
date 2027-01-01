namespace MyNotch;

using System.Diagnostics;
using System.Runtime.InteropServices;

public partial class App : Application
{
    Mutex? _singleInstanceMutex;

    // Broadcast so a second launch (shortcut, tray restart, updater relaunch, start-mynotch.ps1)
    // brings the running instance's window forward instead of just exiting silently.
    // WmShowMyNotch is defined in MainWindow.Desktop.cs; a second instance may not have loaded
    // that type yet, so the constant is mirrored here.
    const int WmShowMyNotch = 0x0300 + 77;
    static readonly IntPtr HwndBroadcast = new(0xFFFF);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int dwProcessId);

    protected override void OnStartup(StartupEventArgs e)
    {
        bool showRequested = e.Args.Any(a =>
            string.Equals(a, "--show", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "/show", StringComparison.OrdinalIgnoreCase));

        try
        {
            var mutex = new Mutex(initiallyOwned: true, "Local\\MyNotch.SingleInstance", out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                StartupDiagnostics.Log($"Second instance launched (exe=\"{Environment.ProcessPath}\", show={showRequested}); signaling running instance.");
                // Let the running instance take the foreground when it restores its window.
                AllowSetForegroundWindow(-1);
                PostMessage(HwndBroadcast, WmShowMyNotch, IntPtr.Zero, IntPtr.Zero);
                Shutdown();
                return;
            }

            _singleInstanceMutex = mutex;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            Trace.TraceError($"Could not create the MyNotch single-instance mutex: {ex}");
            MessageBox.Show(
                $"MyNotch could not verify that another instance is not running. {ex.Message}",
                "MyNotch",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown();
            return;
        }

        // Keep the app alive even if the main window is hidden/closed for a moment (tray icon
        // must stay usable). MainWindow handles explicit exit itself.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Never let an unhandled startup exception silently kill the process before the window
        // and tray exist; log it so a boot failure is diagnosable.
        DispatcherUnhandledException += (_, args) =>
        {
            Trace.TraceError($"Unhandled UI exception: {args.Exception}");
            Settings.LogStartupError("unhandled UI exception", args.Exception);
            args.Handled = true;
        };

        base.OnStartup(e);
        CaptureExclusion.Initialize(Settings.Load().Invisible);
        ShowMainWindow(showRequested);
    }

    MainWindow? _mainWindow;

    internal void ShowMainWindow(bool showRequested = false)
    {
        _mainWindow = new MainWindow();
        MainWindow = _mainWindow;
        _mainWindow.Show();
        if (showRequested) _mainWindow.ShowFromTray();
    }

    // AllowsTransparency/WindowStyle can only be set before a window is shown, so a mode
    // switch (Notch overlay <-> Desktop window) recreates the main window with the new chrome.
    internal void ReloadMainWindow()
    {
        MainWindow? old = _mainWindow;
        // Release global hotkeys on the old window BEFORE the new window calls RegisterHotKey,
        // otherwise switching Desktop <-> Notch triggers a false "Alt+Shift+Space busy" toast.
        old?.UnregisterHotkeysForReload();
        ShowMainWindow();
        CaptureExclusion.Reapply();
        if (old != null)
        {
            old.MarkClosingForReload();
            old.Close();
        }
    }

    internal void RequestShutdown() => Shutdown();

    protected override void OnExit(ExitEventArgs e)
    {
        if (_singleInstanceMutex is { } mutex)
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException ex)
            {
                Trace.TraceError($"Could not release the MyNotch single-instance mutex: {ex}");
            }
            finally
            {
                mutex.Dispose();
                _singleInstanceMutex = null;
            }
        }

        CaptureExclusion.Shutdown();
        base.OnExit(e);
    }
}
