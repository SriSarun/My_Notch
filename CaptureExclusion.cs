namespace MyNotch;

static class CaptureExclusion
{
    const uint WdaNone = 0x00000000;
    const uint WdaExcludeFromCapture = 0x00000011;
    const int ErrorNotSupported = 50;
    const int MinimumSupportedBuild = 19041;

    // WPF owns hidden helper HWNDs; only explicitly registered windows and active popups get affinity.
    static readonly HashSet<IntPtr> _windowHandles = new();
    static bool _enabled;

    public static void Initialize(bool enabled)
    {
        _enabled = enabled && SupportsExcludeFromCapture;
        if (enabled && !SupportsExcludeFromCapture)
            StartupDiagnostics.Log($"Screen-share hiding is unavailable on Windows build {Environment.OSVersion.Version.Build}; WDA_EXCLUDEFROMCAPTURE requires build {MinimumSupportedBuild}. Win32Error={ErrorNotSupported}.");
    }

    public static bool TrySetEnabled(bool enabled, out int error)
    {
        if (enabled && !SupportsExcludeFromCapture)
        {
            _enabled = false;
            ReapplyWindows(out _);
            error = ErrorNotSupported;
            StartupDiagnostics.Log($"Screen-share hiding was rejected: Windows build {Environment.OSVersion.Version.Build} does not support WDA_EXCLUDEFROMCAPTURE. Win32Error={error}.");
            return false;
        }

        _enabled = enabled;
        return ReapplyWindows(out error);
    }

    public static void RegisterWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        _windowHandles.Add(hwnd);
        Apply(hwnd, out _);
    }

    public static void UnregisterWindow(IntPtr hwnd)
    {
        if (!_windowHandles.Remove(hwnd) || !IsWindow(hwnd)) return;
        if (!SetWindowDisplayAffinity(hwnd, WdaNone))
        {
            int error = Marshal.GetLastWin32Error();
            StartupDiagnostics.Log($"Could not clear screen-share affinity while closing HWND=0x{hwnd.ToInt64():X}. Win32Error={error}.");
        }
    }

    public static void Reapply()
    {
        if (!ReapplyWindows(out int error))
            StartupDiagnostics.Log($"Could not reapply screen-share affinity to every active MyNotch window. Win32Error={error}.");
    }

    public static void Shutdown()
    {
        _enabled = false;
        ReapplyWindows(out _);
        _windowHandles.Clear();
    }

    static bool ReapplyWindows(out int error)
    {
        int firstError = 0;
        foreach (IntPtr hwnd in _windowHandles.ToArray())
        {
            if (!IsWindow(hwnd))
            {
                _windowHandles.Remove(hwnd);
                continue;
            }
            if (!Apply(hwnd, out int windowError) && firstError == 0)
                firstError = windowError;
        }
        error = firstError;
        return error == 0;
    }

    static bool Apply(IntPtr hwnd, out int error)
    {
        error = 0;
        if (!IsWindow(hwnd)) return true;

        uint affinity = _enabled ? WdaExcludeFromCapture : WdaNone;
        if (SetWindowDisplayAffinity(hwnd, affinity)) return true;

        error = Marshal.GetLastWin32Error();
        int clearError = 0;
        bool cleared = affinity == WdaNone || SetWindowDisplayAffinity(hwnd, WdaNone);
        if (!cleared) clearError = Marshal.GetLastWin32Error();
        StartupDiagnostics.Log(
            $"SetWindowDisplayAffinity failed for active HWND=0x{hwnd.ToInt64():X}, affinity=0x{affinity:X8}, Win32Error={error}; " +
            (cleared ? "capture affinity cleared to avoid a blank capture artifact." : $"clearing affinity also failed, Win32Error={clearError}."));
        return false;
    }

    static bool SupportsExcludeFromCapture =>
        Environment.OSVersion.Version.Build >= MinimumSupportedBuild;
}
