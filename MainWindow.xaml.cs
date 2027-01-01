namespace MyNotch;

public partial class MainWindow : Window
{
    Settings _st;
    readonly DateTime _startupUtc = DateTime.UtcNow;
    GlobalSystemMediaTransportControlsSessionManager? _mgr;
    bool _open, _pinned, _busy, _saver, _suppress, _playing;
    bool _notchGeometryUpdateQueued;
    bool _positionGestureActive, _positionGestureMoved, _positionGestureStartedOpen, _openedByHover;
    int _cur, _tick, _barColorTick;
    double _lastW = 180;
    double _positionGestureStartLeft, _positionGestureStartTop;
    Point _positionGestureStartScreen;
    bool _cursorInitialized;
    bool _appliedInvisible;
    POINT _lastCursor, _idleLookTarget;
    DateTime _lastCursorMovementUtc, _nextIdleLookUtc;
    string _statusKey = "";
    readonly Random _rnd = new();
    Rectangle[] _bars = Array.Empty<Rectangle>();
    Grid[] _tabs = Array.Empty<Grid>();
    Button?[] _tabBtns = Array.Empty<Button?>();
    DispatcherTimer _fast = null!;
    DispatcherTimer? _slow;
    HwndSource? _clipboardSource;
    IntPtr _clipboardWindowHandle;
    bool _clipboardListenerRegistered;
    readonly Dictionary<FrameworkElement, IntPtr> _activePopupHandles = new();
    IntPtr _captureAffinityHandle;
    ulong _pi, _pk, _pu;
    string? _bannerIcon, _bannerTitle, _bannerSub;
    DateTime _bannerUntil;
    bool _greetingActive;
    DispatcherTimer? _greetTimer;
    DispatcherTimer? _greetDelayTimer;
    Storyboard? _greetStoryboard;
    readonly CubicEase _greetEase = new() { EasingMode = EasingMode.EaseOut };
    // Startup presentation: the compact eyes pill shows for 10 s after launch, then the S-curve
    // widens to show the time-based greeting for a few seconds before it settles back.
    const double GreetingDelaySeconds = 10.0;
    const double GreetingHoldSeconds = 4.0;
    const double GreetingFadeSeconds = 0.35;
    const double GreetingExpandSeconds = 0.32;
    static readonly TimeSpan GreetingDelayInterval = TimeSpan.FromSeconds(GreetingDelaySeconds);
    double _greetingWidth;
    // Time + Battery pill: shown for a few seconds after launch and periodically; same animation

    // path as the greeting (opacity storyboard + one DispatcherTimer driving the holds).
    bool _timeBatteryActive;
    bool _timeBatteryQueued;
    bool _pillRotationArmed;
    bool _pillDismissedLocally;
    double _timeBatteryWidth;
    int _timeBatteryState = -1;
    int _pillRotateTicks;
    Storyboard? _timeBatteryStoryboard;
    DispatcherTimer? _pillTimer;
    DispatcherTimer? _pillRotateTimer;
    const double TimeBatteryHoldSeconds = 4.5;
    const double PillRotateMinutes = 3;
    const double PillBatteryIconWidth = 17;
    const double PillBatteryIconGap = 5;
    const double PillBoltWidth = 11;
    const double PillBoltGap = 4;
    const double PillDividerWidth = 1;
    const double PillSidePad = 18;
    const double PillTimeColumnWidth = 84;
    const double PillBatteryColumnWidth = 56;
    // Greeting pill geometry: the S-curve ears stay locked to the compact pill's size and the
    // pill only grows in the middle (width) to fit the text plus balanced horizontal padding.
    const double GreetingPadLeft = 32;
    const double GreetingPadRight = 32;
    const double GreetingFontSize = 25;
    double _greetingEarWidth = 10;

    static readonly string[] Themes =
    {
        "#FFFFFF", "#5AD18F", "#F0B35A", "#FF7C9C", "#AA8BFF", "#4DD0E1",
        "#FF6B6B", "#FF9257", "#B8E986", "#45C6A7", "#788BFF", "#D9D9E3"
    };
    static readonly string[] EyeColors = { "#FFFFFF", "#FFB347", "#3C9C7D", "#FFFFFF" };
    static readonly Color[] MusicColors =
    {
        Color.FromRgb(255, 45, 117), Color.FromRgb(149, 76, 233), Color.FromRgb(0, 201, 255),
        Color.FromRgb(0, 232, 148), Color.FromRgb(255, 207, 64), Color.FromRgb(255, 112, 67)
    };
    static readonly double[] Scales = { 0.8, 0.9, 1.0 };
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string AppName = "MyNotch";

    static SolidColorBrush Br(string hex) => new((Color)ColorConverter.ConvertFromString(hex));

    public MainWindow()
    {
        _st = Settings.Load();
        InitializeComponent();
        UpdateInvisibleControls();
        ApplyInitialWindowChrome();
        _alarmAudio.MediaOpened += AlarmAudio_MediaOpened;
        _alarmAudio.MediaEnded += AlarmAudio_MediaEnded;
        _alarmAudio.MediaFailed += AlarmAudio_MediaFailed;
        Notch.PreviewKeyUp += (_, e) =>
        {
            Key k = e.Key == Key.System ? e.SystemKey : e.Key;
            DinoGameHandleKeyUp(k);
        };
        // Auto-pause the game when the window loses activation (another app is focused).
        Deactivated += (_, _) => OnDinoWindowDeactivated();
    }

    void DinoTick(object? sender, EventArgs e)
    {
        UpdateEyes();
        UpdateBars();
    }

    // Game-loop tick: one per rendered frame (CompositionTarget.Rendering). The 60 ms HUD
    // timer no longer drives the game, so the simulation never double-ticks per frame.
    void DinoFrameTick(object? sender, EventArgs e)
    {
        UpdateDinoGame();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _captureAffinityHandle = new WindowInteropHelper(this).Handle;
        CaptureExclusion.RegisterWindow(_captureAffinityHandle);
        AttachClipboardListener();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        CaptureExclusion.Reapply();
    }

    protected override void OnClosed(EventArgs e)
    {
        CompositionTarget.Rendering -= DinoFrameTick;
        StopDinoWork();
        StopTranslateWork();
        StopAlarmAudio(closePlayer: true);
        StopClipVideoPlayback();
        ShutdownAiHub();
        CaptureExclusion.UnregisterWindow(_captureAffinityHandle);
        FlushNotesSave();
        FlushTranslateSave();
        DisposeTray();
        StopBackgroundWorkers();
        DetachClipboardListener();
        base.OnClosed(e);
    }

    // ShutdownMode is OnExplicitShutdown (needed so a mode switch can close the old window
    // after showing the new one). A user-initiated close (X on the desktop window, Alt+F4)
    // must still exit the app instead of leaving a window-less process running.
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        if (_closingForReload || _exiting) return;
        e.Cancel = true;
        ExitNotchApp();
    }

    bool _closingForReload;
    bool _exiting;

    // Stops timers/workers owned by this window instance (also used when a mode switch
    // recreates the window and closes the previous one).
    void StopBackgroundWorkers()
    {
        _fast?.Stop();
        _slow?.Stop();
        _pillTimer?.Stop();
        _pillTimer = null;
        StopStartupGreeting();
        HideTimeBattery();
        _pillRotateTimer?.Stop();
        _pillRotateTimer = null;
        _pillRotationArmed = false;
        _briTimer?.Stop();
        StopBluetoothWatcher();
        if (_brightnessWorker is { } worker)
        {
            try
            {
                if (!worker.HasExited)
                {
                    worker.StandardInput.Close();
                    if (!worker.WaitForExit(500)) worker.Kill();
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                Trace.TraceError($"Could not stop the brightness worker cleanly: {ex}");
            }
            finally
            {
                worker.Dispose();
                _brightnessWorker = null;
            }
        }
    }

    void AttachClipboardListener()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (_clipboardSource != null) _clipboardSource.RemoveHook(WndProc);
        if (_clipboardListenerRegistered && _clipboardWindowHandle != IntPtr.Zero)
            RemoveClipboardFormatListener(_clipboardWindowHandle);

        _clipboardWindowHandle = hwnd;
        _clipboardSource = HwndSource.FromHwnd(hwnd);
        _clipboardSource?.AddHook(WndProc);
        _clipboardListenerRegistered = AddClipboardFormatListener(hwnd);
        if (!_clipboardListenerRegistered)
            Settings.LogClipboardError("listener registration", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
    }

    void DetachClipboardListener()
    {
        if (_clipboardListenerRegistered && _clipboardWindowHandle != IntPtr.Zero)
            RemoveClipboardFormatListener(_clipboardWindowHandle);
        _clipboardSource?.RemoveHook(WndProc);
        _clipboardSource = null;
        _clipboardWindowHandle = IntPtr.Zero;
        _clipboardListenerRegistered = false;
    }

    void StealthPopup_Opened(object? sender, EventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => RegisterActivePopup(element)));
    }

    void StealthPopup_Closed(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement element && _activePopupHandles.Remove(element, out IntPtr hwnd))
            CaptureExclusion.UnregisterWindow(hwnd);
    }

    void RegisterActivePopup(FrameworkElement element)
    {
        Visual? visual;
        if (element is System.Windows.Controls.Primitives.Popup popup)
        {
            if (!popup.IsOpen) return;
            visual = popup.Child as Visual;
        }
        else if (element is ContextMenu contextMenu)
        {
            if (!contextMenu.IsOpen) return;
            visual = contextMenu;
        }
        else if (element is ToolTip toolTip)
        {
            if (!toolTip.IsOpen) return;
            visual = toolTip;
        }
        else return;

        if (visual == null || PresentationSource.FromVisual(visual) is not HwndSource source) return;

        if (_activePopupHandles.TryGetValue(element, out IntPtr oldHandle) && oldHandle != source.Handle)
            CaptureExclusion.UnregisterWindow(oldHandle);
        _activePopupHandles[element] = source.Handle;
        CaptureExclusion.RegisterWindow(source.Handle);
    }

    async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // Record the launched exe path, build stamp and the persisted startup state so every
        // launch/reboot can be traced back to the exact binary and data files it loaded.
        StartupDiagnostics.LogStartup();
        LogStartupReloadStatus();
        bool settingsReloaded = Settings.ReloadFromDisk(_st);
        StartupDiagnostics.Log(settingsReloaded
            ? $"Settings reload: OK ({_st.City}, theme={_st.Theme}, style={_st.NotchStyle}, events={_st.Events.Count})"
            : "Settings reload: FAILED (using settings loaded at window construction)");
        // The current day's holiday alert slots are already persisted in settings.json; only the
        // first run of a new day should initialize them (EnsureHolidayAlertSchedule does that).
        InitializeHolidayAlertSchedule();
        if (!_st.ThemeDefaultMigrated)
        {
            _st.Theme = 0;
            _st.ThemeDefaultMigrated = true;
            _st.Save();
        }
        Left = _st.NotchLeft ?? (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = _st.NotchTop ?? 0;
        // If the saved notch position is off-screen (e.g. monitor unplugged or resolution changed
        // between shutdown and boot), pull the window back onto the primary display.
        ClampWindowPosition();
        if (Left + Width <= SystemParameters.VirtualScreenLeft || Left >= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth ||
            Top + Height <= SystemParameters.VirtualScreenTop || Top >= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight)
        {
            Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
            Top = SystemParameters.VirtualScreenTop;
        }
        _bars = new[] { Bar0, Bar1, Bar2, Bar3, Bar4, Bar5 };
        _tabs = new[] { TabHome, TabClip, TabNotes, TabFiles, TabTime, TabTools, TabInfo, TabSettings, TabSystem, TabUnits, TabClock, TabTranslate, TabDino, TabAi };
        _tabBtns = new Button?[] { T0, T1, T2, T3, T4, T5, T6, null, T8, T9, T10, T11, T12, T13 };

        InitializeNotes();
        InitializeTranslate();
        CityBox.Text = _st.City;
        WeatherCityName.Text = string.IsNullOrWhiteSpace(_st.City) ? "Choose a city" : _st.City;
        WeatherUnitBtn.Content = _st.WeatherFahrenheit ? "°F" : "°C";
        SetWeatherView(0);
        // Do not overwrite persisted settings from the startup task check here: StartupBtn reflects
        // IsStartup(), and an explicit Startup toggle saves through SetStartupRegistration + Save.
        _st.AutoHideFullscreen = _st.VisibilityMode == "Smart";
        _st.Theme = Math.Clamp(_st.Theme, 0, Themes.Length - 1);
        if (_st.NotchStyle is not ("Notch" or "Island" or "Line"))
            _st.NotchStyle = "Notch";
        bool pinnedClipsChanged = false;
        foreach (var p in _st.Pinned)
        {
            ClipItem? item = RestorePinnedClip(p);
            if (item != null)
            {
                _clips.Add(item);
                pinnedClipsChanged |= !string.Equals(p, SerializePinnedClip(item), StringComparison.Ordinal);
                if (item.Kind is "Image" or "Video") _ = WarmClipMediaAsync(item);
            }
            else pinnedClipsChanged = true;
        }
        if (pinnedClipsChanged) SavePinned();
        RefreshClips();
        UpdateClipSearchPlaceholder();
        QueueClipboardCapture(seed: true);
        RefreshLaunch();
        InitializeReminders();
        RefreshEvents();
        RefreshShelf();
        InitializeUnits();
        InitializeWorldClockChoices();
        ApplyTheme();
        ApplyEyes();
        ApplyScale();
        ApplyNotchStyle();
        ApplyInvisible();
        ApplyEdgeLight();
        _lastW = CollapsedWidth;
        Notch.Width = _lastW;
        Notch.Height = CollapsedHeight;
        UpdateNotchGeometry();
        RefreshCollapsed();
        InitializeTray();
        StartStartupGreeting();
        StartPillRotation();
        UpdateLayoutToggleUi();
        ApplyWindowChromeOnce();
        StartupBtn.Content = IsStartup() ? "Startup: On" : "Startup: Off";
        // The 60 Hz visual timer only drives the ambient HUD animations. The Dino loop runs on
        // CompositionTarget.Rendering (one tick per frame) so the runner is smooth while the
        // game tab is active; UpdateDinoGame only renders while the tab is visible.
        _fast = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _fast.Tick += DinoTick;
        _fast.Start();
        InitializeDino();
        CompositionTarget.Rendering += DinoFrameTick;
        UpdateClock();

        _slow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _slow.Tick += async (_, _) => await SlowTick();
        _slow.Start();

        RegisterHotkey();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            PollVolume();
            _ = LoadWeather();
            StartExtras();
            _ = EnsureHolidaysLoaded();
        }));
        try { _mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); }
        catch { }
        await RefreshMedia();
    }

    // ---------- Hotkey (Alt+Space) ----------
    internal void UnregisterHotkeysForReload()
    {
        var h = new WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero) return;
        for (int id = 1; id <= 4; id++)
            UnregisterHotKey(h, id);
    }

    void RegisterHotkey()
    {
        var h = new WindowInteropHelper(this).Handle;
        bool ok1 = RegisterHotKey(h, 1, 0x0001, 0x20);
        if (!ok1) ShowToast("⚠️", "Alt+Space", "used by another app", 5);
        bool ok2 = RegisterHotKey(h, 2, 0x0001 | 0x0004, 0x20);
        if (!ok2)
        {
            ShowToast("⚠️", "Alt+Shift+Space", "used by another app", 5);
            // Conflict fallback: Ctrl+Alt+Shift+Space (and Win+Shift+Space as a second try).
            if (RegisterHotKey(h, 3, 0x0001 | 0x0002 | 0x0004, 0x20))
                ShowToast("⚠️", "Alt+Shift+Space busy", "Using Ctrl+Alt+Shift+Space", 6);
            else if (RegisterHotKey(h, 4, 0x0008 | 0x0004, 0x20))
                ShowToast("⚠️", "Alt+Shift+Space busy", "Using Win+Shift+Space", 6);
            else
                ShowToast("⚠️", "Global hotkeys busy", "Use the system tray icon", 6);
        }
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == 0x031D)
        {
            QueueClipboardCapture();
        }
        else if (msg == WmTrayCallback)
        {
            handled = true;
            Tray_HandleMessage(l);
        }
        else if (msg == WmShowMyNotch)
        {
            // A second launch signalled the running instance; bring this window forward.
            handled = true;
            ShowFromTray();
        }
        else if (_wmTaskbarCreated != 0 && msg == _wmTaskbarCreated)
        {
            // Explorer restarted (or the tray appeared after we started at logon): re-add the icon.
            _trayAdded = false;
            InitializeTray();
        }
        else if (msg == 0x0312 && w.ToInt32() == 1)
        {
            handled = true;
            new LauncherWindow().Show();
        }
        else if (msg == 0x0312 && w.ToInt32() is 2 or 3 or 4)
        {
            handled = true;
            RestoreFromHotkey();
        }
        return IntPtr.Zero;
    }

    void RestoreFromHotkey()
    {
        if (IsDesktopMode)
        {
            ShowFromTray();
            return;
        }
        if (_st.VisibilityMode == "Hidden")
        {
            _st.VisibilityMode = "Always";
            _st.AutoHideFullscreen = false;
            _st.Save();
            Notch.Visibility = Visibility.Visible;
        }
        Notch.Visibility = Visibility.Visible;
        Expand(true);
    }

    // ---------- Slow tick (every second) ----------
    async Task SlowTick()
    {
        _tick++;
        UpdateClock();
        UpdateSystem();
        await SystemTick();
        if (!_liveHolidaysLoaded && DateTime.UtcNow >= _nextHolidayRetryUtc)
            _ = EnsureHolidaysLoaded();
        CheckFullscreen();
        TimerTick();
        CheckEvents();
        CheckAlarms();
        PollClipboard();
        await RefreshMedia();
        if (_tick % 2 == 0) ScanDownloads();
        if (_open && (_cur == 0 || _cur == 8)) PollVolume();
        if (_cur == 10) UpdateWorldClockPage();

        if (_bannerTitle != null && DateTime.Now > _bannerUntil) { _bannerIcon = _bannerTitle = _bannerSub = null; }
        if (_pillRotateTimer != null)
        {
            if (_open || IsDesktopMode || _st.VisibilityMode is "Hidden" or "Minimal") _pillRotateTicks = 0;
            else _pillRotateTicks++;
            if (_pillRotateTicks >= (int)(PillRotateMinutes * 60)) MaybeRotateTimeBatteryPill();
        }
        if (_timeBatteryActive) UpdateTimeBatteryPill();
        RefreshCollapsed();
        if (_tick % 300 == 0 && !string.IsNullOrWhiteSpace(_st.City)) await LoadWeather();
    }

    // ---------- Expand and collapse ----------
    void Header_DragMove(object sender, MouseButtonEventArgs e) => BeginPositionGesture(e, fromHeader: true);

    void Position_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _positionGestureActive) return;

        var source = e.OriginalSource as DependencyObject;
        if (IsDescendantOf(source, HeaderDragArea)) return;
        // Let controls in the panel receive their own mouse input. Capturing the
        // mouse here prevents ComboBoxes from opening their popup (and can also
        // swallow clicks on other controls if the visual tree crosses a template).
        if (IsDescendantOf(source, Pane) || IsInsideInteractiveControl(source)) return;

        BeginPositionGesture(e, fromHeader: false);
    }

    void BeginPositionGesture(MouseButtonEventArgs e, bool fromHeader)
    {
        if (IsDesktopMode)
        {
            if (fromHeader && e.LeftButton == MouseButtonState.Pressed)
            {
                // Native window drag in desktop mode.
                try { DragMove(); } catch (InvalidOperationException) { }
                e.Handled = true;
            }
            return;
        }
        if (_positionGestureActive || e.LeftButton != MouseButtonState.Pressed) return;

        _positionGestureActive = true;
        _positionGestureMoved = false;
        _positionGestureStartedOpen = fromHeader || (_open && !_openedByHover);
        _positionGestureStartScreen = Notch.PointToScreen(e.GetPosition(Notch));
        _positionGestureStartLeft = Left;
        _positionGestureStartTop = Top;
        if (!Notch.CaptureMouse())
        {
            _positionGestureActive = false;
            return;
        }
        e.Handled = true;
    }

    void Position_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_positionGestureActive || e.LeftButton != MouseButtonState.Pressed) return;

        Point currentScreen = Notch.PointToScreen(e.GetPosition(Notch));
        DpiScale dpi = VisualTreeHelper.GetDpi(Notch);
        double deltaX = (currentScreen.X - _positionGestureStartScreen.X) / dpi.DpiScaleX;
        double deltaY = (currentScreen.Y - _positionGestureStartScreen.Y) / dpi.DpiScaleY;
        if (!_positionGestureMoved && deltaX * deltaX + deltaY * deltaY <= 16) return;

        _positionGestureMoved = true;
        MoveWindowToGesturePosition(deltaX, deltaY, (Keyboard.Modifiers & ModifierKeys.Alt) != 0);
        e.Handled = true;
    }

    void MoveWindowToGesturePosition(double deltaX, double deltaY, bool allowVertical)
    {
        double minLeft = SystemParameters.VirtualScreenLeft;
        double minTop = SystemParameters.VirtualScreenTop;
        double maxLeft = Math.Max(minLeft, minLeft + SystemParameters.VirtualScreenWidth - Width);
        double maxTop = Math.Max(minTop, minTop + SystemParameters.VirtualScreenHeight - Height);
        double targetLeft = _positionGestureStartLeft + deltaX;
        double centerLeft = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        if (Math.Abs(targetLeft - centerLeft) <= 12) targetLeft = centerLeft;

        Left = Math.Clamp(targetLeft, minLeft, maxLeft);
        double targetTop = allowVertical ? _positionGestureStartTop + deltaY : 0;
        Top = Math.Clamp(targetTop, minTop, maxTop);
    }

    void Position_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_positionGestureActive || e.ChangedButton != MouseButton.Left) return;

        bool moved = _positionGestureMoved;
        bool wasOpen = _positionGestureStartedOpen;
        _positionGestureActive = false;
        if (Notch.IsMouseCaptured) Notch.ReleaseMouseCapture();

        if (moved) SaveNotchPosition();
        else
        {
            _openedByHover = false;
            Expand(!wasOpen);
        }
        e.Handled = true;
    }

    void Position_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_positionGestureActive) return;
        bool moved = _positionGestureMoved;
        _positionGestureActive = false;
        if (moved) SaveNotchPosition();
    }

    void SaveNotchPosition()
    {
        _st.NotchLeft = Left;
        _st.NotchTop = Top;
        _st.Save();
    }

    void ResetNotchPosition()
    {
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = 0;
        ClampWindowPosition();
        SaveNotchPosition();
    }

    static bool IsDescendantOf(DependencyObject? element, DependencyObject ancestor)
    {
        while (element != null)
        {
            if (ReferenceEquals(element, ancestor)) return true;
            element = element is Visual
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }
        return false;
    }

    static bool IsInsideInteractiveControl(DependencyObject? element)
    {
        while (element != null)
        {
            if (element is Control) return true;
            element = element is Visual
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }
        return false;
    }

    void ClampWindowPosition()
    {
        double screenLeft = SystemParameters.VirtualScreenLeft;
        double screenTop = SystemParameters.VirtualScreenTop;
        Left = Math.Clamp(Left, screenLeft, Math.Max(screenLeft, screenLeft + SystemParameters.VirtualScreenWidth - Width));
        Top = Math.Clamp(Top, screenTop, Math.Max(screenTop, screenTop + SystemParameters.VirtualScreenHeight - Height));
    }

    void Notch_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_open || _positionGestureActive || IsDesktopMode) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_open || _positionGestureActive || !Notch.IsMouseOver) return;
            _openedByHover = true;
            Expand(true);
        }), DispatcherPriority.Background);
    }

    bool IsAnyClockComboOpen => ClockCityCombo?.IsDropDownOpen == true || ClockCompareFromCombo?.IsDropDownOpen == true || ClockCompareToCombo?.IsDropDownOpen == true
        || TranslateSourceCombo?.IsDropDownOpen == true || TranslateTargetCombo?.IsDropDownOpen == true;

    void Notch_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_positionGestureActive || IsDesktopMode) return;
        _openedByHover = false;
        if (_pinned || _busy || IsAnyClockComboOpen || Notch.IsKeyboardFocusWithin) return;
        Expand(false);
    }

    void Notch_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!Notch.IsMouseOver && !IsAnyClockComboOpen && !Notch.IsKeyboardFocusWithin && !_pinned && !_busy) Expand(false);
        }), DispatcherPriority.Background);
    }

    double CollapsedWidth
    {
        get
        {
            int len = (_bannerTitle?.Length ?? 0) + (_bannerSub?.Length ?? 0);
            if (len == 0 && _timerRunning)
                len = (_timerPaused ? (TimerModeName + " paused").Length : TimerModeName.Length) + FormatRemaining().Length;
            if (len == 0 && !string.IsNullOrEmpty(_dl)) len = _dl.Length;
            if (len == 0 && _greetingActive && _greetingWidth > 0)
                return Math.Max(_st.NotchWidth, _greetingWidth);
            if (len == 0 && _timeBatteryActive && _timeBatteryWidth > 0)
                return Math.Max(_st.NotchWidth, _timeBatteryWidth);
            if (len == 0) return _st.NotchWidth;

            double estimated = 104 + len * 8.2;
            if (StatusBar != null && StatusBar.Visibility == Visibility.Visible)
            {
                StatusBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                estimated = Math.Max(estimated, StatusBar.DesiredSize.Width + 56);
            }
            return Math.Clamp(estimated, _st.NotchWidth, 620);
        }
    }

    double CollapsedHeight => _st.VisibilityMode == "Minimal" ? 8 : _st.NotchHeight;

    TimeSpan AnimationDuration => !_st.EnableAnimations || _saver
        ? TimeSpan.Zero
        : TimeSpan.FromMilliseconds(_st.AnimationSpeed == 1 ? 150 : 220);

    double ExpandedNotchHeight => Pane.Height + Pane.Margin.Top + 6;

    void Expand(bool open)
    {
        if (IsDesktopMode) return; // the desktop window is always expanded
        if (!open)
        {
            StopClipVideoPlayback();
            // Closing/hiding the notch ends the Dino session: the next open lands on READY.
            if (_cur == DinoTabIndex) ResetDinoToReady();
        }
        _open = open;
        if (open) _statusKey = "";
        var dur = AnimationDuration;
        IEasingFunction ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        _lastW = open ? 760 : CollapsedWidth;
        double targetH = open ? ExpandedNotchHeight : (_st.NotchStyle == "Line" && _statusKey == "" ? Math.Min(8, CollapsedHeight) : CollapsedHeight);

        Notch.BeginAnimation(WidthProperty, new DoubleAnimation(_lastW, dur) { EasingFunction = ease });
        Notch.BeginAnimation(HeightProperty, new DoubleAnimation(targetH, dur) { EasingFunction = ease });
        Pane.BeginAnimation(OpacityProperty, new DoubleAnimation(open ? 1 : 0, dur));
        Eyes.BeginAnimation(OpacityProperty, new DoubleAnimation(open ? 0 : 1, dur));
        StatusBar.BeginAnimation(OpacityProperty, new DoubleAnimation(open ? 0 : 1, dur));
        if (open)
        {
            // Take over from any collapsed pill; the explicit status key keeps Expand's own
            // width/height target consistent with the pill being dismissed.
            DismissCollapsedPills();
            _timeBatteryQueued = false;
            _statusKey = "";
        }
        Pane.IsHitTestVisible = open;
        // Keep collapsed-only chrome out of the expanded card (no toast/status/eye overlay flicker).
        if (open)
        {
            SetVisible(StatusBar, false);
            SetVisible(TimeBatteryPill, false);
            SetVisible(Eyes, false);
            SetVisible(MinimalIndicator, false);
        }
        UpdateNotchGeometry();
        if (open && _cur == 0) _ = InitBrightness();
    }

    // Closed notch shows: Toast Pill, Timer, Download, else Eyes
    void RefreshCollapsed()
    {
        string icon = "", title = "", sub = "";
        if (_bannerTitle != null && DateTime.Now < _bannerUntil)
        {
            icon = _st.ShowToastIcons ? (_bannerIcon ?? "") : "";
            title = _bannerTitle;
            sub = _bannerSub ?? "";
        }
        else if (_timerRunning)
        {
            // Same canonical timer state as the Focus timer card (frozen while paused).
            icon = "⏱";
            title = _timerPaused ? $"{TimerModeName} paused" : TimerModeName;
            sub = FormatRemaining();
        }
        else if (!string.IsNullOrEmpty(_dl))
        {
            icon = "⬇"; title = "Downloading"; sub = _dl.Replace("Downloading ", "");
        }
        else if (_st.MusicInNotch && _playing)
        {
            icon = "♪"; title = SongText.Text; sub = ArtistText.Text;
        }

        string key = $"{icon}|{title}|{sub}|{GreetingText.Text}";
        if (key != _statusKey)
        {
            _statusKey = key;
            StatusIcon.Text = icon;
            SetVisible(StatusIcon, !string.IsNullOrEmpty(icon));
            StatusTitle.Text = title;
            SetVisible(StatusSeparator, !string.IsNullOrEmpty(sub));
            StatusSub.Text = sub;
            SetVisible(StatusSub, !string.IsNullOrEmpty(sub));
        }
        if (IsDesktopMode)
        {
            // No collapsed chrome inside the desktop window.
            HideGreeting();
            HideTimeBattery();
            SetVisible(Eyes, false);
            SetVisible(TimeBatteryPill, false);
            SetVisible(StatusBar, false);
            SetVisible(MinimalIndicator, false);
            return;
        }
        bool hasToast = !string.IsNullOrEmpty(title) && !_open;
        if (hasToast) { DismissCollapsedPills(); _timeBatteryQueued = false; }
        bool greetingVisible = _greetingActive && !hasToast;
        bool showEyes = !hasToast && _st.EyesEnabled && _st.VisibilityMode != "Minimal";
        // While the startup greeting is visible it carries its own eyes, so the idle eyes stay hidden
        // (avoids duplicated eyes when the user turns the idle eyes off). Same for the Time + Battery pill.
        SetVisible(Eyes, showEyes && !greetingVisible && !_timeBatteryActive);
        SetVisible(Greeting, greetingVisible && !_open);
        SetVisible(TimeBatteryPill, _timeBatteryActive && !_open);
        SetVisible(StatusBar, hasToast);
        SetVisible(MinimalIndicator, !hasToast && _st.VisibilityMode == "Minimal");

        // Greeting width is morphed by AnimateGreetingWidth; only follow the sizes of the other
        // collapsed pills here so a mid-morph greeting width is never snapped back.
        if (!_open && !_pillDismissedLocally && !greetingVisible && Math.Abs(CollapsedWidth - _lastW) > 1)
        {
            _lastW = CollapsedWidth;
            var dur = AnimationDuration;
            Notch.BeginAnimation(WidthProperty, new DoubleAnimation(_lastW, dur) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
    }

    // ---------- Startup greeting ----------

    static string GreetingFor(DateTime now) => now.Hour switch
    {
        >= 5 and < 12 => "Good morning",
        >= 12 and < 17 => "Good afternoon",
        >= 17 and < 21 => "Good evening",
        _ => "Good night"
    };

    // Brief welcome next to the eyes in the collapsed pill after launch. Skips silently when the
    // notch is not in its idle eyes state (toast/timer already showing, desktop mode, hidden, etc.).
    void OnGreetStoryboardCompleted(object? sender, EventArgs e)
    {
        // Completed is raised on the dispatcher, not the storyboard, so match the active one by
        // identity; a new greeting may have replaced it before this one finished.
        if (_greetStoryboard != null && ReferenceEquals(sender, _greetStoryboard)) ResetGreetingOpacity();
    }

    // Drops the current collapsed pill (greeting / Time + Battery) so another one can take over.
    void DismissCollapsedPills()
    {
        _pillDismissedLocally = true;
        try
        {
            HideGreeting();
            HideTimeBattery();
        }
        finally
        {
            _pillDismissedLocally = false;
        }
    }

    // Shows the startup greeting sequence: the compact S-curve eyes pill stays for 10 s after
    // launch, then the pill widens to show the time-based greeting for a few seconds and
    // smoothly restores the compact eyes pill afterwards.
    void StartStartupGreeting()
    {
        if (IsDesktopMode || _open || _st.VisibilityMode is "Hidden" or "Minimal") return;
        if (!IsCollapsedPillFree()) return;

        StopStartupGreeting();
        // Hold the first greeting for a short moment so the eyes pill is visible on launch
        // before the S-curve widens for the greeting.
        _greetDelayTimer = new DispatcherTimer { Interval = GreetingDelayInterval };
        _greetDelayTimer.Tick += (_, _) =>
        {
            _greetDelayTimer?.Stop();
            _greetDelayTimer = null;
            if (!IsCollapsedPillFree()) return;
            ShowStartupGreeting();
        };
        _greetDelayTimer.Start();
    }

    // Expands the S-curve width and shows the time-based greeting.
    void ShowStartupGreeting()
    {
        ResetFinishedGreeting();
        _timeBatteryQueued = false;
        _greetingActive = true;
        // Lock the ear geometry to the compact pill's ear size so the ears never distort when the
        // middle widens; only the centre span (width) changes for the greeting.
        _greetingEarWidth = CompactEarWidth();
        string message = GreetingFor(DateTime.Now);
        GreetingText.Text = message;
        Greeting.Visibility = Visibility.Visible;
        _greetingWidth = MeasureGreetingWidth(message);
        Greeting.Opacity = 0;
        _statusKey = "";
        RefreshCollapsed();
        // Widen the S-curve from the compact eyes pill to the greeting pill (the greeting
        // text itself fades in below, once the width is mostly there).
        AnimateGreetingWidth(expand: true);
        SetVisible(Eyes, false);
        if (!_st.EnableAnimations || _saver)
        {
            Greeting.Opacity = 1;
            _greetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(GreetingHoldSeconds) };
            _greetTimer.Tick += (_, _) => EndStartupGreeting();
            _greetTimer.Start();
            return;
        }

        // Animate only Opacity on the static greeting panel (no layout/hit-test changes each frame).
        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(0.30))
        {
            BeginTime = TimeSpan.FromSeconds(GreetingExpandSeconds * 0.6),
            EasingFunction = _greetEase,
            FillBehavior = FillBehavior.HoldEnd
        };
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(GreetingFadeSeconds))
        {
            BeginTime = TimeSpan.FromSeconds(GreetingHoldSeconds),
            EasingFunction = _greetEase,
            FillBehavior = FillBehavior.HoldEnd
        };
        Storyboard.SetTarget(fadeIn, Greeting);
        Storyboard.SetTargetProperty(fadeIn, new PropertyPath(OpacityProperty));
        Storyboard.SetTarget(fadeOut, Greeting);
        Storyboard.SetTargetProperty(fadeOut, new PropertyPath(OpacityProperty));
        _greetStoryboard = new Storyboard();
        _greetStoryboard.Children.Add(fadeIn);
        _greetStoryboard.Children.Add(fadeOut);
        _greetStoryboard.Completed += OnGreetStoryboardCompleted;
        _greetStoryboard.Begin();

        _greetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(GreetingHoldSeconds + GreetingFadeSeconds) };
        _greetTimer.Tick += (_, _) => EndStartupGreeting();
        _greetTimer.Start();
    }

    // Smoothly morphs the collapsed S-curve pill between the compact eyes width and the wide
    // greeting width. UpdateNotchGeometry rebuilds the S-curve path for every frame of the
    // width animation via Notch_SizeChanged.
    void AnimateGreetingWidth(bool expand)
    {
        if (_open || IsDesktopMode) return;
        double target = expand
            ? Math.Max(_st.NotchWidth, _greetingWidth)
            : _st.NotchWidth;
        _lastW = target;
        if (!_st.EnableAnimations || _saver)
        {
            Notch.BeginAnimation(WidthProperty, null);
            Notch.Width = target;
            UpdateNotchGeometry();
            return;
        }
        var dur = TimeSpan.FromSeconds(GreetingExpandSeconds);
        var ease = new CubicEase { EasingMode = expand ? EasingMode.EaseOut : EasingMode.EaseInOut };
        Notch.BeginAnimation(WidthProperty, new DoubleAnimation(target, dur) { EasingFunction = ease });
    }

    // Measures the greeting text at its real typography and adds equal left/right padding so the
    // text sits dead-centre in the expanded S-curve pill without clipping or tight edges.
    double MeasureGreetingWidth(string message)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        GreetingText.FontSize = GreetingFontSize;
        var typeface = new Typeface(GreetingText.FontFamily, GreetingText.FontStyle,
            GreetingText.FontWeight, GreetingText.FontStretch);
        var formatted = new FormattedText(message, System.Globalization.CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, typeface, GreetingFontSize, Brushes.White, dpi);
        double width = GreetingPadLeft + formatted.WidthIncludingTrailingWhitespace + GreetingPadRight;
        // Never narrower than the compact eyes pill, never wider than the expanded card.
        return Math.Ceiling(Math.Clamp(width, _st.NotchWidth, 760));
    }

    // The compact pill's S-curve ear width at rest (same rule as UpdateNotchGeometry for the
    // collapsed height), based on the configured compact width rather than the expanded one.
    double CompactEarWidth() => Math.Min(10, Math.Max(0, _st.NotchWidth) * 0.08);

    void EndStartupGreeting(bool showTimeBatteryAfter = false)
    {
        if (!_greetingActive) return;
        // When the hold timer fires, leave the fade-out storyboard running so the pill
        // collapses smoothly; only detach it afterwards. The width morph back to the
        // compact eyes pill runs via AnimateGreetingWidth (UpdateNotchGeometry rebuilds
        // the S-curve from the animated width via Notch_SizeChanged).
        _greetTimer?.Stop();
        _greetTimer = null;
        Greeting.Visibility = Visibility.Collapsed;
        _statusKey = "";
        if (_greetStoryboard != null)
        {
            // The storyboard finishes the fade-out on its own; its Completion handler removes
            // the animated Opacity so the panel collapses cleanly.
            _greetStoryboard = null;
        }
        else
        {
            ResetGreetingOpacity();
        }
        EndStartupGreetingCollapse();
    }

    // Restores the compact eyes pill after a finished greeting (smooth width morph), unless the
    // user already expanded the panel or another pill (Focus timer, toast, download, music) has
    // taken over the collapsed pill.
    void EndStartupGreetingCollapse()
    {
        // Leave any other state (expanded panel, toast, Focus timer, download, music) alone;
        // never override it with the compact eyes pill.
        if (!IsCollapsedPillFree()) return;
        _greetingActive = false;
        _greetingWidth = 0;
        RefreshCollapsed();
        AnimateGreetingWidth(expand: false);
        // Keep the S-curve geometry growing/shrinking with the animated width for this morph.
        _ = Dispatcher.BeginInvoke(new Action(UpdateNotchGeometry), DispatcherPriority.Render);
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsCollapsedPillFree() && !_greetingActive && !_timeBatteryActive) UpdateNotchGeometry();
        }), DispatcherPriority.ContextIdle);
    }

    // Removes the storyboard's animated Opacity so the collapsed panel returns to rest.
    void ResetGreetingOpacity()
    {
        Greeting.BeginAnimation(OpacityProperty, null);
        Greeting.Opacity = 0;
    }

    // Immediately drops the greeting (e.g. when the notch expands or a toast takes over).
    void HideGreeting()
    {
        if (_greetDelayTimer != null)
        {
            _greetDelayTimer.Stop();
            _greetDelayTimer = null;
        }
        if (_greetTimer != null)
        {
            _greetTimer.Stop();
            _greetTimer = null;
        }
        _greetingActive = false;
        // Stop the storyboard's clock (rather than BeginAnimation(fadeIn)) so a fade-out that is
        // still running right after EndStartupGreeting is not cut short; its Completion handler
        // detaches the animated Opacity afterwards.
        _greetStoryboard?.Stop();
        _greetStoryboard = null;
        Greeting.Opacity = 0;
        _greetingWidth = 0;
        SetVisible(Greeting, false);
        AnimateCollapsedWidth();
    }

    // Clears any finished greeting state (not mid-show) so a fresh greeting can start, without
    // stopping the delay timer that is currently invoking the greeting.
    void ResetFinishedGreeting()
    {
        if (_greetTimer != null)
        {
            _greetTimer.Stop();
            _greetTimer = null;
        }
        _greetingActive = false;
        _greetStoryboard?.Stop();
        _greetStoryboard = null;
        Greeting.BeginAnimation(OpacityProperty, null);
        Greeting.Opacity = 0;
        _greetingWidth = 0;
        SetVisible(Greeting, false);
    }

    // Compact the pill back to the current collapsed width (eyes, or the next queued pill) when a
    // pill is dismissed early (expand, toast, desktop mode) so no wide pill is left behind.
    void AnimateCollapsedWidth()
    {
        if (_open || IsDesktopMode || Math.Abs(CollapsedWidth - _lastW) <= 1) return;
        _lastW = CollapsedWidth;
        var dur = AnimationDuration;
        Notch.BeginAnimation(WidthProperty, new DoubleAnimation(_lastW, dur) { EasingFunction = _greetEase });
    }

    void StopStartupGreeting()
    {
        _timeBatteryQueued = false;
        HideGreeting();
    }

    // ---------- Time + Battery pill ----------

    // True when the collapsed pill is in its idle eyes state, so the Time + Battery pill can
    // take over without overriding a toast, Focus timer, download or music pill.
    bool IsCollapsedPillFree()
    {
        if (IsDesktopMode || _open || _st.VisibilityMode is "Hidden" or "Minimal") return false;
        if (_bannerTitle != null && DateTime.Now < _bannerUntil) return false;
        if (_timerRunning) return false;
        if (!string.IsNullOrEmpty(_dl)) return false;
        if (_st.MusicInNotch && _playing) return false;
        return true;
    }

    // Single DispatcherTimer driving the periodic Time + Battery rotation; the 1 s slow tick
    // counts ticks and fires the pill only when the notch is idle.
    void StartPillRotation()
    {
        _pillRotateTimer?.Stop();
        _pillRotateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pillRotateTicks = 0;
        _pillRotateTimer.Start();
        _pillRotationArmed = true;
    }

    void MaybeRotateTimeBatteryPill()
    {
        if (!_pillRotationArmed) return;
        _pillRotationArmed = false;
        _pillRotateTicks = 0;
        if (!_st.TimeBatteryPillEnabled) return;
        if (_greetingActive || _timeBatteryActive || _timeBatteryQueued) return;
        if (!IsCollapsedPillFree()) return;
        StartTimeBattery();
    }

    // Shows the Time + Battery pill in place of the idle eyes for a few seconds.
    void StartTimeBattery()
    {
        if (!_st.TimeBatteryPillEnabled || !IsCollapsedPillFree()) return;
        if (_greetingActive || _timeBatteryActive) return;

        DismissCollapsedPills();
        _pillTimer?.Stop();
        _pillTimer = null;
        // Re-arm the periodic rotation for after this pill ends.
        _pillRotationArmed = _pillRotateTimer != null;
        _timeBatteryActive = true;
        _timeBatteryState = -1;
        UpdateTimeBatteryPill();
        _timeBatteryWidth = MeasurePillWidth();
        _statusKey = "";
        RefreshCollapsed();

        TimeBatteryPill.BeginAnimation(OpacityProperty, null);
        TimeBatteryPill.Opacity = 0;
        if (!_st.EnableAnimations || _saver)
        {
            TimeBatteryPill.Opacity = 1;
            _pillTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(TimeBatteryHoldSeconds) };
            _pillTimer.Tick += (_, _) => EndTimeBattery();
            _pillTimer.Start();
            return;
        }

        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(0.3))
        {
            EasingFunction = _greetEase,
            FillBehavior = FillBehavior.HoldEnd
        };
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(GreetingFadeSeconds))
        {
            BeginTime = TimeSpan.FromSeconds(TimeBatteryHoldSeconds),
            EasingFunction = _greetEase,
            FillBehavior = FillBehavior.HoldEnd
        };
        Storyboard.SetTarget(fadeIn, TimeBatteryPill);
        Storyboard.SetTargetProperty(fadeIn, new PropertyPath(OpacityProperty));
        Storyboard.SetTarget(fadeOut, TimeBatteryPill);
        Storyboard.SetTargetProperty(fadeOut, new PropertyPath(OpacityProperty));
        _timeBatteryStoryboard = new Storyboard();
        _timeBatteryStoryboard.Children.Add(fadeIn);
        _timeBatteryStoryboard.Children.Add(fadeOut);
        _timeBatteryStoryboard.Completed += OnTimeBatteryStoryboardCompleted;
        _timeBatteryStoryboard.Begin();

        _pillTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(TimeBatteryHoldSeconds + GreetingFadeSeconds) };
        _pillTimer.Tick += (_, _) => EndTimeBattery();
        _pillTimer.Start();
    }

    void EndTimeBattery()
    {
        if (!_timeBatteryActive) return;
        _timeBatteryActive = false;
        _pillTimer?.Stop();
        _pillTimer = null;
        SetVisible(TimeBatteryPill, false);
        _statusKey = "";
        RefreshCollapsed();
        ResetTimeBatteryOpacity();
        _pillRotateTicks = 0;
        _pillRotationArmed = _pillRotateTimer != null;
    }

    void OnTimeBatteryStoryboardCompleted(object? sender, EventArgs e)
    {
        if (_timeBatteryStoryboard != null && ReferenceEquals(sender, _timeBatteryStoryboard)) ResetTimeBatteryOpacity();
    }

    // Removes the storyboard's animated Opacity so the hidden pill returns to rest.
    void ResetTimeBatteryOpacity()
    {
        TimeBatteryPill.BeginAnimation(OpacityProperty, null);
        TimeBatteryPill.Opacity = 0;
    }

    // Immediately drops the Time + Battery pill (expand, toast, desktop mode, manual takeover).
    void HideTimeBattery()
    {
        if (_pillTimer != null)
        {
            _pillTimer.Stop();
            _pillTimer = null;
        }
        _timeBatteryStoryboard?.Stop();
        _timeBatteryStoryboard = null;
        if (_timeBatteryActive)
        {
            _timeBatteryActive = false;
            TimeBatteryPill.Opacity = 0;
            _timeBatteryWidth = 0;
            SetVisible(TimeBatteryPill, false);
            _statusKey = "";
            AnimateCollapsedWidth();
        }
        _pillRotateTicks = 0;
        if (_pillRotateTimer != null) _pillRotationArmed = true;
    }

    // Refreshes the local time, battery fill and charging indicator inside the pill.
    void UpdateTimeBatteryPill()
    {
        string time = DateTime.Now.ToString("h:mm tt", CultureInfo.InvariantCulture);
        int percent = -1;
        bool onAc = false;
        if (GetSystemPowerStatus(out var status))
        {
            if (status.Percent != 255) percent = Math.Clamp((int)status.Percent, 0, 100);
            onAc = status.AC == 1;
        }
        int fillLevel = percent < 0 ? 100 : (int)(Math.Round(percent / 5.0) * 5);
        bool charging = percent >= 0 && onAc;
        int state = (percent < 0 ? -2 : percent) * 4 + (charging ? 2 : 0) + (onAc ? 1 : 0);

        if (PillTimeText.Text != time) PillTimeText.Text = time;
        if (state != _timeBatteryState)
        {
            _timeBatteryState = state;
            string batteryText = percent < 0 ? "AC" : percent.ToString(CultureInfo.InvariantCulture);
            if (PillBatteryText.Text != batteryText) PillBatteryText.Text = batteryText;
            bool low = percent >= 0 && percent <= 20 && !onAc;
            var fillBrush = Br(low ? "#FF6B6B" : charging ? "#9AE6B4" : "#F2F2F3");
            PillBatteryFill.Background = fillBrush;
            PillBatteryFill.Visibility = percent < 0 ? Visibility.Collapsed : Visibility.Visible;
            double fillWidth = Math.Max(0, (PillBatteryIconWidth - 4.4) * Math.Clamp(fillLevel / 100.0, 0.0, 1.0));
            PillBatteryFill.Width = fillWidth;
            SetVisible(PillChargeBolt, charging && percent < 100);
        }
    }

    // Measures the pill at its real typography (time column + divider + battery icon/percent/bolt)
    // and adds balanced side padding so the S-curve notch fits it with zero clipping.
    double MeasurePillWidth()
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var culture = CultureInfo.InvariantCulture;
        var timeTypeface = new Typeface(PillTimeText.FontFamily, PillTimeText.FontStyle, PillTimeText.FontWeight, PillTimeText.FontStretch);
        var batteryTypeface = new Typeface(PillBatteryText.FontFamily, PillBatteryText.FontStyle, PillBatteryText.FontWeight, PillBatteryText.FontStretch);
        string time = DateTime.Now.ToString("h:mm tt", culture);
        int percent = 100;
        bool charging = false;
        if (GetSystemPowerStatus(out var status))
        {
            if (status.Percent != 255) percent = Math.Clamp((int)status.Percent, 0, 100);
            charging = status.Percent != 255 && status.AC == 1 && percent < 100;
        }
        var timeFormatted = new FormattedText(time, culture, FlowDirection.LeftToRight, timeTypeface, PillTimeText.FontSize, Brushes.White, dpi);
        string batteryLabel = percent < 0 ? "AC" : percent.ToString(culture);
        var batteryFormatted = new FormattedText(batteryLabel, culture, FlowDirection.LeftToRight, batteryTypeface, PillBatteryText.FontSize, Brushes.White, dpi);
        double timeColumn = Math.Max(PillTimeColumnWidth, Math.Ceiling(timeFormatted.WidthIncludingTrailingWhitespace) + 10);
        double batteryColumn = PillBatteryIconWidth + PillBatteryIconGap + Math.Ceiling(batteryFormatted.WidthIncludingTrailingWhitespace) + 4
            + (charging ? PillBoltGap + PillBoltWidth : 0);
        double width = PillSidePad + timeColumn + 16 + PillDividerWidth + 16 + batteryColumn + PillSidePad;
        return Math.Ceiling(Math.Clamp(width, _st.NotchWidth, 760));
    }

    void ShowBanner(string text, int seconds = 4) => ShowToast("", text, "", seconds);
    void ShowBanner(string title, int seconds, string subtitle, string icon) => ShowToast(icon, title, subtitle, seconds);

    void ShowToast(string icon, string title, string subtitle = "", int seconds = 4)
    {
        _bannerIcon = icon;
        _bannerTitle = title;
        _bannerSub = subtitle;
        _bannerUntil = DateTime.Now.AddSeconds(seconds);
        RefreshCollapsed();
    }

    // Only writes Visibility when it actually changes, avoiding redundant layout/compositor work.
    static void SetVisible(UIElement element, bool visible)
    {
        Visibility target = visible ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility != target) element.Visibility = target;
    }

    // ---------- Tabs ----------
    void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out var i)) ShowTab(i);
    }

    void DockTab_Click(object sender, RoutedEventArgs e)
    {
        Tab_Click(sender, e);
        // The dock buttons take keyboard focus on click; when the Game tab opens, hand focus
        // straight to the game surface so Space/Up/Enter/P work immediately without a click.
        if (_cur == DinoTabIndex && _open && DinoGameSurface != null)
            DinoGameSurface.Focus();
    }

    void HeaderSnipping_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-screenclip:") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowBanner("Could not open Snipping Tool: " + ex.Message, 5);
        }
    }

    void HeaderClose_Click(object sender, RoutedEventArgs e)
    {
        if (IsDesktopMode) { WindowState = WindowState.Minimized; return; }
        Expand(false);
    }

    void OpenSettingsWindow_Click(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_st, settings =>
        {
            ApplySettings(settings);
        }, ResetNotchPosition, ExitNotchApp, StartNotifications);
        window.Owner = this;
        window.ShowDialog();
    }

    void ShowTab(int i)
    {
        if (i != 1) StopClipVideoPlayback();
        int previous = _cur;
        _cur = i;
        string[] titles = { "Home", "Clipboard", "Notes", "Files & Apps", "Focus & Time", "Tools", "Weather", "Quick Settings", "System", "Units", "Clock", "Translate", "Dino Runner", "AI Hub" };
        HeaderTitleText.Text = titles[i];
        HeaderTitleSeparator.Text = i == 2
            ? $" | {_notes.Count} {(_notes.Count == 1 ? "note" : "notes")}"
            : " | ";
        for (int k = 0; k < _tabs.Length; k++)
        {
            _tabs[k].Visibility = k == i ? Visibility.Visible : Visibility.Collapsed;
            if (_tabBtns[k] is { } button)
            {
                button.Background = k == i ? (Brush)Resources["Accent"] : Br("#1C1E28");
                button.Foreground = k == i ? Brushes.Black : Br("#E6E7EE");
            }
        }
        if (i == 0)
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => _ = InitBrightness()));
        if (i == 6)
        {
            if (!_weatherLoaded && !_weatherLoading && !string.IsNullOrWhiteSpace(_st.City)) _ = LoadWeather();
        }
        if (i == 9)
        {
            UpdateUnits();
            _ = LoadRates();
        }
        if (i == 10) { BuildWorldClockRows(); UpdateWorldClockPage(); }
        if (i == 11) OnTranslateTabShown();
        if (previous == DinoTabIndex && i != DinoTabIndex) OnDinoTabShown(false);
        if (i == DinoTabIndex)
        {
            // Re-entering the tab always starts from the READY gate, even if the same tab was
            // already current (e.g. re-shown after a hide or via the dock button).
            OnDinoTabShown(true);
            // Keep keyboard handling strictly in the game surface while the Game tab is active.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (_cur == DinoTabIndex && _open && DinoGameSurface != null && !DinoGameSurface.IsKeyboardFocusWithin)
                    DinoGameSurface.Focus();
            }));
        }
        if (i == AiHubTabIndex) _ = EnsureAiHubInitializedAsync();
        if (i == 4)
        {
            _ = EnsureHolidaysLoaded();
            RefreshEvents(reloadFromDisk: true);
        }
    }

    // Logs the persisted data files MyNotch will load during startup (path, size, modified time,
    // parse status) so startup.log shows exactly what was reloaded on this launch / reboot.
    void LogStartupReloadStatus()
    {
        string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch");
        void LogFile(string name, Func<string> summarize)
        {
            string path = Path.Combine(appData, name);
            if (!File.Exists(path))
            {
                StartupDiagnostics.Log($"Reload {name}: missing (defaults will be used)");
                return;
            }
            try
            {
                var info = new FileInfo(path);
                StartupDiagnostics.Log($"Reload {name}: found ({info.Length} bytes, modified {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}) {summarize()}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                StartupDiagnostics.Log($"Reload {name}: FAILED ({ex.GetType().Name}: {ex.Message})");
            }
        }

        LogFile("settings.json", () =>
        {
            var fresh = Settings.Load();
            return $"parsed (city={fresh.City}, theme={fresh.Theme}, events={fresh.Events.Count})";
        });
        LogFile("reminders.json", () =>
        {
            var list = JsonSerializer.Deserialize<List<EventItem>>(File.ReadAllText(Path.Combine(appData, "reminders.json")));
            return $"parsed ({list?.Count ?? 0} reminders)";
        });
        LogFile("notes.json", () => "present (notes)");
        LogFile("weather-cache.json", () => "present (weather cache)");
    }

    void Pin_Click(object sender, RoutedEventArgs e) => SetPinned(!_pinned);

    /// <summary>
    /// Sets the top-bar Pin state and reflects it on the Pin button (tooltip, colour, background).
    /// Used by the button and by the Dino runner, which auto-pins the notch while a run is live.
    /// </summary>
    void SetPinned(bool pinned)
    {
        bool changed = _pinned != pinned;
        _pinned = pinned;
        PinBtn.ToolTip = _pinned ? "Unpin notch" : "Pin notch";
        PinBtn.Foreground = _pinned ? Brushes.White : Br("#D4D4D8");
        PinBtn.Background = _pinned ? Br("#242630") : Brushes.Transparent;
        // The icon glyph gets the same accent so the active pinned state reads at a glance.
        if (PinBtn.Content is TextBlock pinGlyph) pinGlyph.Foreground = _pinned ? Br("#FFFFFF") : Br("#D4D4D8");
        if (changed && !_pinned) Expand(false);
    }

    // ---------- Eyes ----------
    void UpdateEyes()
    {
        if (_open || !_st.EyesEnabled || !Eyes.IsVisible) return;
        if (!GetCursorPos(out var cur)) return;

        var now = DateTime.UtcNow;
        bool moved = !_cursorInitialized
            || Math.Abs((long)cur.X - _lastCursor.X) >= 2
            || Math.Abs((long)cur.Y - _lastCursor.Y) >= 2;
        if (moved)
        {
            _cursorInitialized = true;
            _lastCursor = cur;
            _lastCursorMovementUtc = now;
            _nextIdleLookUtc = now.AddSeconds(30);
            _idleLookTarget = cur;
        }

        var target = cur;
        if (now - _lastCursorMovementUtc >= TimeSpan.FromSeconds(30))
        {
            if (now >= _nextIdleLookUtc)
            {
                _idleLookTarget = RandomEyeTarget();
                _nextIdleLookUtc = now.AddSeconds(_rnd.Next(2, 5));
            }
            target = _idleLookTarget;
        }

        MovePupil(LeftEye, LeftPupil, target);
        MovePupil(RightEye, RightPupil, target);
    }

    POINT RandomEyeTarget()
    {
        var left = LeftEye.PointToScreen(new Point(LeftEye.ActualWidth / 2, LeftEye.ActualHeight / 2));
        var right = RightEye.PointToScreen(new Point(RightEye.ActualWidth / 2, RightEye.ActualHeight / 2));
        double angle = _rnd.NextDouble() * Math.PI * 2;
        double distance = 160 + _rnd.NextDouble() * 180;
        return new POINT
        {
            X = (int)Math.Round((left.X + right.X) / 2 + Math.Cos(angle) * distance),
            Y = (int)Math.Round((left.Y + right.Y) / 2 + Math.Sin(angle) * distance)
        };
    }

    static void MovePupil(Ellipse eye, Ellipse pupil, POINT cur)
    {
        if (!eye.IsLoaded || pupil.RenderTransform is not TranslateTransform t) return;
        var c = eye.PointToScreen(new Point(eye.ActualWidth / 2, eye.ActualHeight / 2));
        double dx = cur.X - c.X, dy = cur.Y - c.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 1) { t.X = 0; t.Y = 0; return; }
        double k = Math.Min(1, dist / 200);
        t.X = dx / dist * eye.ActualWidth * 0.19 * k;
        t.Y = dy / dist * eye.ActualHeight * 0.18 * k;
    }

    void ApplyEyes()
    {
        var b = Br(EyeColors[_st.EyeStyle % EyeColors.Length]);
        LeftEye.Fill = b;
        RightEye.Fill = b;
        double sizeScale = Math.Clamp(Math.Sqrt((_st.NotchWidth / 180) * (_st.NotchHeight / 34)), 0.75, 1.6);
        double eyeWidth = (_st.EyeStyle == 3 ? 24 : 16) * sizeScale;
        double eyeHeight = Math.Min((_st.EyeStyle == 3 ? 20 : 18) * sizeScale, Math.Max(0, CollapsedHeight - 8));
        LeftEyeContainer.Width = RightEyeContainer.Width = eyeWidth;
        LeftEyeContainer.Height = RightEyeContainer.Height = eyeHeight;
        LeftEyeContainer.Margin = new Thickness(0, 0, 12 * sizeScale, 0);
        Eyes.Margin = new Thickness(0);
        LeftEye.Width = RightEye.Width = eyeWidth;
        LeftEye.Height = RightEye.Height = eyeHeight;
        LeftPupil.Width = RightPupil.Width = (_st.EyeStyle == 3 ? 10 : 8) * sizeScale;
        LeftPupil.Height = RightPupil.Height = (_st.EyeStyle == 2 ? 15 : 11) * sizeScale;
        LeftPupil.Fill = RightPupil.Fill = _st.EyeStyle == 1 ? Br("#5A3512") : Brushes.Black;
        RefreshCollapsed();
    }

    // ---------- Visualizer ----------
    void UpdateBars()
    {
        if (!_open || _cur != 8) return;
        MusicVisualizer.Visibility = _playing ? Visibility.Visible : Visibility.Collapsed;
        foreach (var b in _bars) b.Height = _playing && !_saver ? 4 + _rnd.Next(0, 36) : 4;
        if (_playing && !_saver && ++_barColorTick >= 8)
        {
            _barColorTick = 0;
            foreach (var bar in _bars)
            {
                int colorIndex = _rnd.Next(MusicColors.Length);
                if (bar.Fill is SolidColorBrush current && current.Color == MusicColors[colorIndex])
                    colorIndex = (colorIndex + 1) % MusicColors.Length;
                bar.Fill = new SolidColorBrush(MusicColors[colorIndex]);
            }
        }
        else if (!_playing || _saver)
            _barColorTick = 0;
    }

    // ---------- Clock, battery, system ----------
    void UpdateClock()
    {
        HeaderSubText.Text = $"{DateTime.Now:dddd, d MMM}  ·  {DateTime.Now:HH:mm}";
        if (IsLoaded && ClockLocalTimeText != null)
        {
            // Change-only text updates; no card rebuild or Visibility toggles here (prevents flicker).
            UpdateLocalTimeCard(DateTimeOffset.Now);
        }
        if (GetSystemPowerStatus(out var s))
        {
            HeaderBatteryText.Text = s.Percent == 255 ? "AC" : $"{s.Percent}%";
            HeaderBatteryIcon.Background = s.AC == 1 ? Br("#22C55E") : Br("#44444A");
            bool saver = s.Percent != 255 && s.Percent <= 20 && s.AC == 0;
            if (saver != _saver)
            {
                _saver = saver;
                _fast.Interval = TimeSpan.FromMilliseconds(saver ? 300 : 60);
                ApplyEdgeLight();
                SaverText.Text = saver ? "Battery saver is ON (animations reduced)."
                                       : "Battery saver turns on automatically at 20% or lower when unplugged.";
            }
        }
    }

    static ulong U(FT f) => ((ulong)f.Hi << 32) | f.Lo;

    static DoubleCollection GaugeDash(double percent)
    {
        const double circumferenceInStrokeWidths = 24.1;
        double filled = Math.Clamp(percent, 0, 100) / 100 * circumferenceInStrokeWidths;
        return new DoubleCollection
        {
            Math.Max(0.01, filled),
            Math.Max(0.01, circumferenceInStrokeWidths - filled)
        };
    }

    void UpdateSystem()
    {
        GetSystemTimes(out var i, out var k, out var u);
        ulong id = U(i), ke = U(k), us = U(u);
        ulong dIdle = id - _pi, dTot = (ke - _pk) + (us - _pu);
        _pi = id; _pk = ke; _pu = us;
        double cpu = dTot == 0 ? 0 : (1.0 - (double)dIdle / dTot) * 100;
        var m = new MEMSTATUS { Length = (uint)Marshal.SizeOf<MEMSTATUS>() };
        GlobalMemoryStatusEx(ref m);
        _cpuNow = cpu;
        _ramNow = m.TotalPhys > 0
            ? Math.Clamp((double)(m.TotalPhys - m.AvailPhys) * 100 / m.TotalPhys, 0, 100)
            : m.Load;
        SysCpuPct.Text = $"{cpu:F0}%";
        SysRamPct.Text = $"{_ramNow:F0}%";
        CpuPct.Text = $"{cpu:F0}%";
        RamPct.Text = $"{_ramNow:F0}%";
        CpuGauge.StrokeDashArray = GaugeDash(cpu);
        RamGauge.StrokeDashArray = GaugeDash(m.Load);
        DiskPct.Text = _diskNow < 0 ? "—" : $"{_diskNow:F0}%";
        DiskGauge.StrokeDashArray = GaugeDash(Math.Max(0, _diskNow));
    }

    // ---------- Hide in full screen ----------
    void CheckFullscreen()
    {
        if (_busy) return;
        bool full = false;
        var h = GetForegroundWindow();
        if (h != IntPtr.Zero && h != GetDesktopWindow() && h != GetShellWindow())
        {
            GetWindowThreadProcessId(h, out var pid);
            var sb = new StringBuilder(64);
            GetClassName(h, sb, 64);
            var cls = sb.ToString();
            if (pid != Environment.ProcessId && cls != "WorkerW" && cls != "Progman" && GetWindowRect(h, out var r))
                full = r.Left <= 0 && r.Top <= 0 && (r.Right - r.Left) >= GetSystemMetrics(0) && (r.Bottom - r.Top) >= GetSystemMetrics(1);
        }
        Notch.Visibility = IsDesktopMode ? Visibility.Visible
            : (_st.VisibilityMode == "Hidden" || (_st.AutoHideFullscreen && full)) ? Visibility.Hidden : Visibility.Visible;
        if (IsDesktopMode) return;
        if (_st.VisibilityMode == "Minimal" && full && _open)
            Expand(false);
        if (!_open)
            Notch.Height = CollapsedHeight;
    }

    // ---------- Music ----------
    async Task RefreshMedia()
    {
        if (_mgr == null) return;
        var s = _mgr.GetCurrentSession();
        if (s == null)
        {
            SongText.Text = "Nothing playing"; ArtistText.Text = "";
            _playing = false; PlayBtn.Content = "▶ Play";
            RefreshCollapsed();
            return;
        }
        try
        {
            var p = await s.TryGetMediaPropertiesAsync();
            SongText.Text = string.IsNullOrEmpty(p.Title) ? "Unknown" : p.Title;
            ArtistText.Text = p.Artist;
            _playing = s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            PlayBtn.Content = _playing ? "⏸ Pause" : "▶ Play";
            RefreshCollapsed();
        }
        catch { }
    }

    async void Prev_Click(object sender, RoutedEventArgs e) { var s = _mgr?.GetCurrentSession(); if (s != null) await s.TrySkipPreviousAsync(); }
    async void Play_Click(object sender, RoutedEventArgs e) { var s = _mgr?.GetCurrentSession(); if (s != null) await s.TryTogglePlayPauseAsync(); }
    async void Next_Click(object sender, RoutedEventArgs e) { var s = _mgr?.GetCurrentSession(); if (s != null) await s.TrySkipNextAsync(); }

    // ---------- Settings ----------
    void ApplyTheme()
    {
        _st.Theme = Math.Clamp(_st.Theme, 0, Themes.Length - 1);
        Resources["Accent"] = Br(Themes[_st.Theme]);
        var accent = (Brush)Resources["Accent"];
        foreach (var bar in _bars) bar.Fill = accent;
        ShowTab(_cur);
    }

    void ApplyScale()
    {
        if (IsDesktopMode) return; // the desktop window keeps the user's size
        double s = Math.Clamp(_st.NotchScale, 0.7, 1.3);
        Notch.RenderTransform = new ScaleTransform(s, s);
        Width = Math.Max(800, 760 * s + 40);
        Height = Math.Max(450, ExpandedNotchHeight * s + 20);
        ClampWindowPosition();
    }

    void ApplyNotchStyle()
    {
        if (IsDesktopMode) return;
        Notch.Margin = _st.NotchStyle == "Island" ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        UpdateNotchGeometry();
    }

    void Notch_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_notchGeometryUpdateQueued) return;
        _notchGeometryUpdateQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _notchGeometryUpdateQueued = false;
            UpdateNotchGeometry();
        }), DispatcherPriority.Render);
    }

    void UpdateNotchGeometry()
    {
        double width = Notch.ActualWidth;
        double height = Notch.ActualHeight;
        if (width <= 0 || height <= 0) return;

        // During the greeting expansion the ears stay locked to the compact pill's ear size;
        // the pill grows only in the middle, so the ears are never stretched or lost.
        bool greetingPill = _greetingActive && height <= CollapsedHeight + 1;
        double earWidth = greetingPill
            ? _greetingEarWidth
            : Math.Min(_open ? 16 : 10, width * 0.08);
        double bottomRadius = Math.Min(30, Math.Min(height, Math.Max(0, (width - 2 * earWidth) / 2)));
        double earHeight = Math.Min(Math.Min(height, 12), Math.Max(0, height - bottomRadius));
        PathGeometry geometry = BuildNotchGeometry(width, height, earWidth, earHeight, bottomRadius, _open);
        NotchContent.Clip = geometry;
        EdgeLightBorder.Clip = geometry;
        NotchBg.Data = geometry;
    }

    static PathGeometry BuildNotchGeometry(double width, double height, double earWidth, double earHeight, double bottomRadius, bool expanded)
    {
        if (width <= 0 || height <= 0) return new PathGeometry();

        earWidth = Math.Clamp(earWidth, 0, width * 0.5);
        bottomRadius = Math.Clamp(bottomRadius, 0, Math.Min(height, Math.Max(0, (width - 2 * earWidth) * 0.5)));
        earHeight = Math.Clamp(earHeight, 0, Math.Max(0, height - bottomRadius));
        double bottomY = height - bottomRadius;
        double topControlX = earWidth * (expanded ? 0.70 : 0.65);
        double sideControlY = earHeight * (expanded ? 0.30 : 0.35);
        const double k = 0.55228475;

        var figure = new PathFigure
        {
            StartPoint = new Point(0, 0),
            IsClosed = true,
            IsFilled = true
        };
        figure.Segments.Add(new BezierSegment(
            new Point(topControlX, 0),
            new Point(earWidth, sideControlY),
            new Point(earWidth, earHeight),
            isStroked: true) { IsSmoothJoin = true });
        figure.Segments.Add(new LineSegment(new Point(earWidth, bottomY), isStroked: true));
        figure.Segments.Add(new BezierSegment(
            new Point(earWidth, bottomY + bottomRadius * k),
            new Point(earWidth + bottomRadius * (1 - k), height),
            new Point(earWidth + bottomRadius, height),
            isStroked: true) { IsSmoothJoin = true });
        figure.Segments.Add(new LineSegment(new Point(width - earWidth - bottomRadius, height), isStroked: true));
        figure.Segments.Add(new BezierSegment(
            new Point(width - earWidth - bottomRadius * (1 - k), height),
            new Point(width - earWidth, bottomY + bottomRadius * k),
            new Point(width - earWidth, bottomY),
            isStroked: true) { IsSmoothJoin = true });
        figure.Segments.Add(new LineSegment(new Point(width - earWidth, earHeight), isStroked: true));
        figure.Segments.Add(new BezierSegment(
            new Point(width - earWidth, sideControlY),
            new Point(width - topControlX, 0),
            new Point(width, 0),
            isStroked: true) { IsSmoothJoin = true });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }

    bool ApplyInvisible()
    {
        bool requested = _st.Invisible;
        if (!CaptureExclusion.TrySetEnabled(requested, out int error))
        {
            _st.Invisible = _appliedInvisible;
            CaptureExclusion.TrySetEnabled(_appliedInvisible, out _);
            _st.Save();
            UpdateInvisibleControls();
            StartupDiagnostics.Log($"Screen-share hide toggle failed; Win32Error={error}. Reverted to {_st.Invisible}.");
            ShowBanner("Screen-share hiding failed", 6, $"Windows error {error}; setting reverted", "🛡");
            return false;
        }

        _appliedInvisible = requested;
        UpdateInvisibleControls();
        return true;
    }

    void UpdateInvisibleControls()
    {
        string state = _st.Invisible ? "On" : "Off";
        InvisBtn.Content = "Screen-share hide: " + state;
        ScreenShareBtn.ToolTip = "Hide from screenshots and screen sharing: " + state;
        ScreenShareBtn.Foreground = _st.Invisible ? Br("#FBBF24") : Br("#D4D4D8");
        ScreenShareBtn.Background = _st.Invisible ? Br("#3B321D") : Brushes.Transparent;
    }

    void ApplyEdgeLight()
    {
        EdgeLightBorder.BeginAnimation(OpacityProperty, null);
        EdgeLightBorder.BorderBrush = (Brush)Resources["Accent"];
        if (!_st.EdgeLightEnabled)
        {
            EdgeLightBorder.Opacity = 0;
            return;
        }

        if (!_st.EnableAnimations || _saver)
        {
            EdgeLightBorder.Opacity = 0.65;
            return;
        }

        double low = _st.EdgeLightStyle == 2 ? 0.2 : 0.05;
        double high = _st.EdgeLightStyle == 2 ? 0.55 : 0.95;
        var pulse = new DoubleAnimation(low, high,
            TimeSpan.FromMilliseconds(_st.EdgeLightStyle == 1 ? 1100 : 750))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        EdgeLightBorder.BeginAnimation(OpacityProperty, pulse);
    }

    void ApplySettings(Settings settings)
    {
        if (IsStartup() != settings.Startup)
            SetStartupRegistration(settings.Startup);

        string oldCity = _st.City;
        // SettingsWindow edits the live Settings instance; re-read the persisted values into it
        // (updating collections in place) so a reload never swaps the reference used by controls.
        if (!Settings.ReloadFromDisk(_st)) _st = settings;
        _st.Save();
        ApplyTheme();
        ApplyEyes();
        ApplyScale();
        ApplyNotchStyle();
        ApplyInvisible();
        ApplyEdgeLight();
        AnimBtn.Content = "Animations: " + (_st.EnableAnimations ? "On" : "Off");
        StartPillRotation();
        StartupBtn.Content = IsStartup() ? "Startup: On" : "Startup: Off";
        CityBox.Text = _st.City;
        WeatherCityName.Text = string.IsNullOrWhiteSpace(_st.City) ? "Choose a city" : _st.City;
        WeatherUnitBtn.Content = _st.WeatherFahrenheit ? "°F" : "°C";
        if (!string.Equals(oldCity, _st.City, StringComparison.OrdinalIgnoreCase))
        {
            _weatherLoaded = false;
            _weatherSnapshot = null;
            _ = LoadWeather();
        }
        if (!_open && !IsDesktopMode)
        {
            _lastW = CollapsedWidth;
            Notch.Width = _lastW;
            Notch.Height = CollapsedHeight;
        }
        RefreshCollapsed();
        CheckFullscreen();
    }

    void StyleNotch_Click(object sender, RoutedEventArgs e) { _st.NotchStyle = "Notch"; _st.Save(); ApplyNotchStyle(); ShowToast("✨", "Style", "Notch (Ears)", 2); }
    void StyleIsland_Click(object sender, RoutedEventArgs e) { _st.NotchStyle = "Island"; _st.Save(); ApplyNotchStyle(); ShowToast("✨", "Style", "Island Pill", 2); }
    void StyleLine_Click(object sender, RoutedEventArgs e) { _st.NotchStyle = "Line"; _st.Save(); ApplyNotchStyle(); ShowToast("✨", "Style", "Slim Line", 2); }

    void Theme_Click(object sender, RoutedEventArgs e) { _st.Theme = (_st.Theme + 1) % Themes.Length; _st.Save(); ApplyTheme(); }
    void Eyes_Click(object sender, RoutedEventArgs e) { _st.EyeStyle = (_st.EyeStyle + 1) % EyeColors.Length; _st.Save(); ApplyEyes(); }
    void Size_Click(object sender, RoutedEventArgs e)
    {
        _st.ScaleIndex = (_st.ScaleIndex + 1) % Scales.Length;
        _st.NotchScale = Scales[_st.ScaleIndex];
        _st.Save();
        ApplyScale();
    }
    void Invis_Click(object sender, RoutedEventArgs e) { _st.Invisible = !_st.Invisible; _st.Save(); ApplyInvisible(); }
    void PeriodicPill_Click(object sender, RoutedEventArgs e)
    {
        _st.TimeBatteryPillEnabled = !_st.TimeBatteryPillEnabled;
        _st.Save();
        PeriodicPillBtn.Content = "Time & battery pill: " + (_st.TimeBatteryPillEnabled ? "On" : "Off");
        if (!_st.TimeBatteryPillEnabled) HideTimeBattery();
        StartPillRotation();
    }
    void Anim_Click(object sender, RoutedEventArgs e)
    {
        _st.EnableAnimations = !_st.EnableAnimations;
        _st.AnimationSpeed = _st.EnableAnimations ? 1 : 0;
        _st.Save();
        AnimBtn.Content = "Animations: " + (_st.EnableAnimations ? "On" : "Off");
        ApplyEdgeLight();
    }

    // Startup is on when either the "MyNotch AutoStart" scheduled task (the primary mechanism)
    // is registered and enabled, or the legacy HKCU Run value exists.
    internal static bool IsStartup()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            if (k?.GetValue(AppName) != null) return true;
        }
        catch (Exception ex) { Trace.TraceError($"Could not read the startup registry key: {ex}"); }
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = "/Query /TN \"MyNotch AutoStart\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return false;
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(8000)) { try { p.Kill(); } catch { } return false; }
            if (p.ExitCode != 0) return false;
            return !output.Contains("Disabled", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) { Trace.TraceError($"Could not query the startup task: {ex}"); }
        return false;
    }

    static void SetStartupRegistration(bool enabled)
    {
        if (enabled)
        {
            // Re-register the scheduled task via the same script the installer uses.
            // If the script is not available, fall back to the HKCU Run key.
            if (!TryRunStartupScript("register-startup.ps1"))
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, true)
                    ?? throw new InvalidOperationException("The Windows startup registry key is unavailable.");
                key.SetValue(AppName, "\"" + Environment.ProcessPath + "\"");
            }
            return;
        }
        TryRunStartupScript("unregister-startup.ps1");
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, true);
        run?.DeleteValue(AppName, false);
    }

    // Runs scripts\register-startup.ps1 / unregister-startup.ps1 from the install folder
    // (%LOCALAPPDATA%\MyNotch\app) or the install folder's parent, hidden. Returns false when
    // the script is not present (e.g. dev run from bin\Debug).
    static bool TryRunStartupScript(string scriptName)
    {
        try
        {
            string installDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyNotch", "app");
            string? installScript = Path.Combine(installDir, "scripts", scriptName);
            if (!File.Exists(installScript))
            {
                string sib = Path.Combine(installDir, scriptName);
                installScript = File.Exists(sib) ? sib
                    : Path.Combine(installDir, "..", "..", "scripts", scriptName);
            }
            if (!File.Exists(installScript)) return false;
            string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = ps,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{installScript}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (p == null) return false;
            if (!p.WaitForExit(15000)) return false;
            return p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Startup script '{scriptName}' failed: {ex}");
            return false;
        }
    }

    void Startup_Click(object sender, RoutedEventArgs e)
    {
        bool on = !IsStartup();
        try
        {
            SetStartupRegistration(on);
            _st.Startup = on;
            _st.Save();
            StartupBtn.Content = on ? "Startup: On" : "Startup: Off";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not update Windows startup. " + ex.Message,
                "MyNotch", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    void Exit_Click(object sender, RoutedEventArgs e)
    {
        ExitNotchApp();
    }

    // =====================================================
    // Dino runner tab hooks
    // =====================================================
    const int DinoTabIndex = 12;
}
