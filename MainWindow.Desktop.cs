namespace MyNotch;

using System.Windows.Interop;

// Desktop Window mode (taskbar-visible, resizable, snap/minimize/maximize), system tray icon,
// and the global hotkey conflict fallback. Notch overlay mode stays the default.
public partial class MainWindow
{
    public const int WmShowMyNotch = 0x0300 + 77;
    public const int WmTrayCallback = 0x0300 + 79;
    const uint TrayId = 1;
    const uint NimAdd = 0x0, NimDelete = 0x2;
    const uint NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4;
    const uint WmRButtonUp = 0x0205, WmLButtonDblClk = 0x0203;
    const uint SW_RESTORE = 9;
    const int DWMWA_CLOAKED = 14;
    static readonly IntPtr HWND_TOPMOST = new(-1);
    static readonly IntPtr HWND_NOTOPMOST = new(-2);
    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll")]
    static extern int RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    int _wmTaskbarCreated;
    uint _trayRetryTick;

    // "TaskbarCreated" is broadcast by Explorer after it (re)starts, e.g. early in a logon
    // when this app started before the tray was available. Re-register the tray icon then.
    void EnsureTaskbarHook()
    {
        if (_wmTaskbarCreated != 0) return;
        try { _wmTaskbarCreated = RegisterWindowMessage("TaskbarCreated"); }
        catch (Exception ex) { Trace.TraceError($"TaskbarCreated registration failed: {ex}"); }
    }

    // True when the window is not usable as-is: hidden, minimized, DWM-cloaked, or its visible
    // bounds are completely outside the virtual desktop (e.g. a monitor that was unplugged).
    bool IsWindowHiddenOrOffScreen()
    {
        try
        {
            if (!IsVisible || WindowState == WindowState.Minimized) return true;
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                if (IsIconic(hwnd)) return true;
                try
                {
                    if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                        return true;
                }
                catch (Exception ex) { Trace.TraceError($"DwmGetWindowAttribute failed: {ex}"); }
                if (!GetWindowRect(hwnd, out var r)) return true;
                double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
                double vr = vl + SystemParameters.VirtualScreenWidth, vb = vt + SystemParameters.VirtualScreenHeight;
                bool intersects = r.Right > vl && r.Left < vr && r.Bottom > vt && r.Top < vb;
                if (!intersects) return true;
            }
        }
        catch (Exception ex) { Trace.TraceError($"Window visibility check failed: {ex}"); }
        return false;
    }

    // Puts the window back on a monitor (centered on the primary screen if its saved position is
    // off-screen) and shows/activates it.
    void RestorePositionOnScreen()
    {
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        double screenW = SystemParameters.PrimaryScreenWidth, screenH = SystemParameters.PrimaryScreenHeight;
        double w = double.IsNaN(Width) || Width <= 0 ? 900 : Width;
        double h = double.IsNaN(Height) || Height <= 0 ? 640 : Height;
        double left = double.IsNaN(Left) ? double.NaN : Left;
        double top = double.IsNaN(Top) ? double.NaN : Top;
        bool off = double.IsNaN(left) || double.IsNaN(top)
                   || left + w <= vl || left >= vl + SystemParameters.VirtualScreenWidth
                   || top + h <= vt || top >= vt + SystemParameters.VirtualScreenHeight;
        if (off)
        {
            Left = Math.Max(vl, (screenW - w) / 2);
            Top = IsDesktopMode ? Math.Max(vt, (screenH - h) / 2) : vt;
        }
        ClampWindowPosition();
    }

    // ---------- Desktop window mode ----------

    bool _suppressStateSave;
    bool _chromeApplied;

    public bool IsDesktopMode => _st.WindowMode == "Desktop";

    void LayoutToggle_Click(object sender, RoutedEventArgs e) =>
        SetWindowMode(IsDesktopMode ? "Notch" : "Desktop", persist: true);

    void DesktopMode_Click(object sender, RoutedEventArgs e) =>
        SetWindowMode(IsDesktopMode ? "Notch" : "Desktop", persist: true);

    void SetWindowMode(string mode, bool persist)
    {
        string next = mode == "Desktop" ? "Desktop" : "Notch";
        _st.WindowMode = next;
        if (persist) _st.Save();

        // AllowsTransparency / WindowStyle are fixed at HWND creation, so the mode switch
        // recreates the window with the new chrome (the mutex and all state are kept).
        if (Application.Current is App app) app.ReloadMainWindow();
    }

    // The chrome is applied to the window instance exactly once.
    void ApplyWindowChromeOnce()
    {
        if (_chromeApplied) return;
        _chromeApplied = true;
        if (IsDesktopMode) EnterDesktopMode();
        else UpdateLayoutToggleUi();
    }

    // Called from the constructor so the window is created with the persisted mode's chrome.
    void ApplyInitialWindowChrome()
    {
        if (IsDesktopMode)
        {
            Width = 900;
            Height = 640;
            AllowsTransparency = false;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            ShowInTaskbar = true;
            Topmost = false;
        }
        else
        {
            AllowsTransparency = true;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
        }
    }

    // Applied after load: stretches the notch shell to fill the desktop window and restores
    // the persisted desktop geometry.
    void EnterDesktopMode()
    {
        _suppressStateSave = true;
        try
        {
            _open = true;
            DesktopBackdrop.Visibility = Visibility.Visible;

            if (Content is FrameworkElement root)
            {
                if (root is Panel panel) panel.Background = new SolidColorBrush(Color.FromRgb(0x0D, 0x0E, 0x11));
            }

            Notch.HorizontalAlignment = HorizontalAlignment.Stretch;
            Notch.VerticalAlignment = VerticalAlignment.Stretch;
            Notch.Margin = new Thickness(0);
            Notch.RenderTransformOrigin = new Point(0, 0);
            Notch.RenderTransform = new ScaleTransform(1, 1);
            Notch.Width = double.NaN;
            Notch.Height = double.NaN;
            // Stretch the inner content pane edge-to-edge so Desktop mode fills the whole window.
            Pane.Width = double.NaN;
            Pane.Height = double.NaN;
            Pane.HorizontalAlignment = HorizontalAlignment.Stretch;
            Pane.VerticalAlignment = VerticalAlignment.Stretch;
            Pane.Margin = new Thickness(12, 10, 12, 8);
            Pane.IsHitTestVisible = true;
            Pane.Opacity = 1;
            SetVisible(StatusBar, false);
            SetVisible(Eyes, false);
            SetVisible(MinimalIndicator, false);

            MinWidth = 560;
            MinHeight = 420;
            var area = SystemParameters.WorkArea;
            double maxW = Math.Max(MinWidth, area.Width);
            double maxH = Math.Max(MinHeight, area.Height);
            double w = Math.Clamp(_st.DesktopWidth ?? 900, MinWidth, maxW);
            double h = Math.Clamp(_st.DesktopHeight ?? 640, MinHeight, maxH);
            Width = w;
            Height = h;
            double left = _st.DesktopLeft ?? (area.Left + (area.Width - w) / 2);
            double top = _st.DesktopTop ?? (area.Top + (area.Height - h) / 2);
            Left = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - w));
            Top = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - h));
            if (_st.DesktopMaximized) WindowState = WindowState.Maximized;

            UpdateNotchGeometry();
        }
        finally
        {
            _suppressStateSave = false;
        }
    }

    void UpdateLayoutToggleUi()
    {
        if (LayoutToggleBtn != null)
        {
            LayoutToggleBtn.Content = "\uE7F4";
            LayoutToggleBtn.ToolTip = IsDesktopMode ? "Switch to Notch overlay mode" : "Switch to Desktop window mode";
        }
        if (DesktopModeBtn != null)
            DesktopModeBtn.Content = IsDesktopMode ? "Layout: Desktop window" : "Layout: Notch overlay";
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        OnDinoWindowStateChanged();
        // Auto-pause the Dino runner when the window is minimised.
        if (!IsDesktopMode || _suppressStateSave) return;
        if (WindowState == WindowState.Normal)
        {
            _st.DesktopLeft = Left;
            _st.DesktopTop = Top;
            _st.DesktopWidth = Width;
            _st.DesktopHeight = Height;
            _st.DesktopMaximized = false;
            _st.Save();
        }
        else if (WindowState == WindowState.Maximized)
        {
            _st.DesktopMaximized = true;
            _st.Save();
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        CaptureExclusion.Reapply();
        if (IsDesktopMode && !_suppressStateSave && WindowState == WindowState.Normal && sizeInfo.NewSize.Width > 0)
        {
            _st.DesktopWidth = Width;
            _st.DesktopHeight = Height;
        }
    }

    void Notch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (!e.Handled && _cur == DinoTabIndex && DinoGameHandleKeyDown(key, e.IsRepeat))
        {
            e.Handled = true;
            return;
        }
        if (IsDesktopMode && e.Key == Key.Escape)
        {
            SetWindowMode("Notch", persist: true);
            e.Handled = true;
        }
    }

    // Called by App before closing the previous window during a mode switch.
    internal void MarkClosingForReload() => _closingForReload = true;

    // ---------- System tray (Shell_NotifyIcon, no WinForms dependency) ----------

    bool _trayAdded;
    IntPtr _trayHIcon = IntPtr.Zero;
    ContextMenu? _trayMenu;
    bool _trayMenuOpen;

    void InitializeTray()
    {
        EnsureTaskbarHook();
        if (_trayAdded) return;
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (_trayHIcon == IntPtr.Zero) _trayHIcon = CreateTrayIconHandle();
            var data = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = hwnd,
                uID = TrayId,
                uFlags = NifMessage | NifIcon | NifTip,
                uCallbackMessage = WmTrayCallback,
                hIcon = _trayHIcon,
                szTip = "MyNotch"
            };
            if (Shell_NotifyIcon(NimAdd, ref data))
            {
                _trayAdded = true;
                return;
            }
            Trace.TraceError("System tray icon failed: Shell_NotifyIcon(NIM_ADD) returned false (Explorer tray not ready?)");
        }
        catch (Exception ex)
        {
            Trace.TraceError($"System tray icon failed: {ex}");
            _trayAdded = false;
        }
        // At logon Explorer's tray may not exist yet: retry every 2 seconds until it does.
        if (_trayRetryTick == 0)
        {
            _trayRetryTick = 1;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (_, _) =>
            {
                InitializeTray();
                if (_trayAdded) { timer.Stop(); _trayRetryTick = 0; }
            };
            timer.Start();
        }
    }

    // Draws the notch "••" mark into a 32x32 icon (32-bit DIB) so no .ico asset is required.
    IntPtr CreateTrayIconHandle()
    {
        const int size = 32;
        byte[] xor = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int i = (y * size + x) * 4;
                bool inside = (x - 16) * (x - 16) + (y - 16) * (y - 16) <= 14 * 14;
                if (inside) { xor[i] = 0xFF; xor[i + 1] = 0xFF; xor[i + 2] = 0xFF; xor[i + 3] = 0xFF; }
                bool dot = (x - 11) * (x - 11) + (y - 16) * (y - 16) <= 2 * 2
                           || (x - 21) * (x - 21) + (y - 16) * (y - 16) <= 2 * 2;
                if (dot && inside) { xor[i] = 0x0B; xor[i + 1] = 0x09; xor[i + 2] = 0x09; xor[i + 3] = 0xFF; }
            }
        byte[] and = new byte[size * size / 8];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                bool opaque = xor[(y * size + x) * 4 + 3] != 0;
                if (!opaque) and[(y * size + x) / 8] |= (byte)(0x80 >> (x % 8));
            }
        return CreateIcon(IntPtr.Zero, size, size, 1, 32, and, xor);
    }

    void Tray_HandleMessage(IntPtr lParam)
    {
        uint evt = (uint)(lParam.ToInt64() & 0xFFFF);
        if (evt == WmLButtonDblClk) ShowFromTray();
        else if (evt == WmRButtonUp) ShowTrayMenu();
    }

    void ShowTrayMenu()
    {
        if (_trayMenu == null)
        {
            _trayMenu = new ContextMenu();
            _trayMenu.Opened += StealthPopup_Opened;
            _trayMenu.Closed += StealthPopup_Closed;
            _trayMenu.Items.Add(MakeTrayItem("Open MyNotch", ShowFromTray));
            _trayMenu.Items.Add(new Separator());
            _trayMenu.Items.Add(MakeTrayItem("Clock", () => OpenDockTab(10)));
            _trayMenu.Items.Add(MakeTrayItem("Weather", () => OpenDockTab(6)));
            _trayMenu.Items.Add(MakeTrayItem("Focus & Time", () => OpenDockTab(4)));
            _trayMenu.Items.Add(new Separator());
            _trayMenu.Items.Add(MakeTrayItem("Notch overlay mode", () => SetWindowMode("Notch", persist: true)));
            _trayMenu.Items.Add(MakeTrayItem("Desktop window mode", () => SetWindowMode("Desktop", persist: true)));
            _trayMenu.Items.Add(new Separator());
            _trayMenu.Items.Add(MakeTrayItem("Settings", OpenSettingsWindow));
            _trayMenu.Items.Add(MakeTrayItem("Exit", ExitNotchApp));
            _trayMenu.Closed += (_, _) => _trayMenuOpen = false;
        }
        if (_trayMenuOpen) return;
        _trayMenuOpen = true;

        // A tray popup needs our window in the foreground to dismiss on outside click.
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        SetForegroundWindow(hwnd);

        _trayMenu.Background = Br("#0D0E11");
        _trayMenu.BorderBrush = Br("#1E2026");
        _trayMenu.Foreground = Br("#E6E7EE");
        _trayMenu.FontFamily = new FontFamily("Segoe UI");
        _trayMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        _trayMenu.IsOpen = true;
    }

    MenuItem MakeTrayItem(string header, Action onClick)
    {
        var item = new MenuItem { Header = header, Foreground = Br("#E6E7EE"), Background = Brushes.Transparent, Padding = new Thickness(10, 5, 14, 5) };
        item.Click += (_, _) =>
        {
            try { onClick(); }
            catch (Exception ex) { Trace.TraceError($"Tray action '{header}' failed: {ex}"); }
        };
        return item;
    }

    internal void ShowFromTray()
    {
        if (!IsVisible) Show();
        InitializeTray();
        if (IsWindowHiddenOrOffScreen()) RestorePositionOnScreen();
        // Reopening from the tray always restarts the Dino session at the READY gate.
        if (_cur == DinoTabIndex) OnDinoTabShown(true);
        if (IsDesktopMode)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            IntPtr h = new WindowInteropHelper(this).Handle;
            if (h != IntPtr.Zero) ShowWindow(h, (int)SW_RESTORE);
            Activate();
            BringToFront();
            return;
        }

        // If the notch is hidden (VisibilityMode=Hidden or off-screen saved position), bring it back.
        if (_st.VisibilityMode == "Hidden")
        {
            _st.VisibilityMode = "Always";
            _st.AutoHideFullscreen = false;
            _st.Save();
        }
        if (Notch.Visibility != Visibility.Visible) Notch.Visibility = Visibility.Visible;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Expand(true);
        // Notch mode is a topmost transparent window: re-assert topmost after a logon/other apps.
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            ShowWindow(hwnd, (int)SW_RESTORE);
        }
        Activate();
        BringToFront();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            Expand(true);
            Activate();
        }));
    }

    void BringToFront()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            SetForegroundWindow(hwnd);
            BringWindowToTop(hwnd);
            // Toggle topmost so a window launched from a background task (logon wrapper) is
            // allowed to come above the foreground window.
            if (!IsDesktopMode)
            {
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }
            else
            {
                SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
                SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
            }
        }
        catch (Exception ex) { Trace.TraceError($"BringToFront failed: {ex}"); }
    }

    void OpenDockTab(int index)
    {
        ShowFromTray();
        ShowTab(index);
    }

    void OpenSettingsWindow()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        OpenSettingsWindow_Click(this, new RoutedEventArgs());
    }

    void TrayHide_Click(object sender, RoutedEventArgs e)
    {
        if (IsDesktopMode)
        {
            WindowState = WindowState.Minimized;
            return;
        }
        Expand(false);
        if (!_st.TrayHintShown)
        {
            _st.TrayHintShown = true;
            _st.Save();
            ShowBanner("MyNotch", 4, "Still running in the system tray", "•");
        }
    }

    void DisposeTray()
    {
        if (_trayAdded)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                var data = new NOTIFYICONDATA { cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = hwnd, uID = TrayId };
                Shell_NotifyIcon(NimDelete, ref data);
            }
            catch (Exception ex) { Trace.TraceError($"System tray cleanup failed: {ex}"); }
            _trayAdded = false;
        }
        _trayMenu?.IsOpen = false;
        _trayMenu = null;
        if (_trayHIcon != IntPtr.Zero)
        {
            DestroyIcon(_trayHIcon);
            _trayHIcon = IntPtr.Zero;
        }
    }
}
