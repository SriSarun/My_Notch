namespace MyNotch;

using System.Diagnostics;

public partial class App : Application
{
    Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            var mutex = new Mutex(initiallyOwned: true, "Local\\MyNotch.SingleInstance", out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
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

        base.OnStartup(e);
    }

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

        base.OnExit(e);
    }
}
