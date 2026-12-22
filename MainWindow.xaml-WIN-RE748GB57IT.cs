namespace MyNotch;

public partial class MainWindow : Window
{
    Settings _st = Settings.Load();
    readonly DateTime _startupUtc = DateTime.UtcNow;
    GlobalSystemMediaTransportControlsSessionManager? _mgr;
    bool _open, _pinned, _busy, _saver, _suppress, _playing;
    int _cur, _tick;
    double _lastW = 180;
    bool _cursorInitialized;
    POINT _lastCursor, _idleLookTarget;
    DateTime _lastCursorMovementUtc, _nextIdleLookUtc;
    string _statusKey = "";
    readonly Random _rnd = new();
    Rectangle[] _bars = Array.Empty<Rectangle>();
    Grid[] _tabs = Array.Empty<Grid>();
    Button?[] _tabBtns = Array.Empty<Button?>();
    DispatcherTimer _fast = null!;
    ulong _pi, _pk, _pu;
    string? _bannerIcon, _bannerTitle, _bannerSub;
    DateTime _bannerUntil;

    static readonly string[] Themes =
    {
        "#FFFFFF", "#5AD18F", "#F0B35A", "#FF7C9C", "#AA8BFF", "#4DD0E1",
        "#FF6B6B", "#FF9257", "#B8E986", "#45C6A7", "#788BFF", "#D9D9E3"
    };
    static readonly string[] EyeColors = { "#FFFFFF", "#FFB347", "#3C9C7D", "#FFFFFF" };
    static readonly double[] Scales = { 0.8, 0.9, 1.0 };
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string AppName = "MyNotch";

    static SolidColorBrush Br(string hex) => new((Color)ColorConverter.ConvertFromString(hex));

    public MainWindow()
    {
        InitializeComponent();
    }

    async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        NormalizeHolidayAlertState();
        Left = _st.NotchLeft ?? (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = _st.NotchTop ?? 0;
        _bars = new[] { Bar0, Bar1, Bar2, Bar3, Bar4, Bar5 };
        _tabs = new[] { TabHome, TabClip, TabNotes, TabFiles, TabTime, TabTools, TabInfo, TabSettings, TabSystem, TabUnits, TabClock };
        _tabBtns = new Button?[] { T0, T1, T2, T3, T4, T5, T6, null, T8, T9, T10 };

        NotesBox.Text = _st.Notes;
        CityBox.Text = _st.City;
        WeatherCityName.Text = string.IsNullOrWhiteSpace(_st.City) ? "Choose a city" : _st.City;
        WeatherUnitBtn.Content = _st.WeatherFahrenheit ? "°F" : "°C";
        SetWeatherView(0);
        _lastClipboardSequence = GetClipboardSequenceNumber();
        _st.Startup = IsStartup();
        _st.AutoHideFullscreen = _st.VisibilityMode == "Smart";
        _st.Theme = Math.Clamp(_st.Theme, 0, Themes.Length - 1);
        if (string.IsNullOrWhiteSpace(_st.NotchStyle))
            _st.NotchStyle = "Notch";
        if (_st.NotchStyle == "Line" && _statusKey == "")
            _st.NotchStyle = "Notch";
        foreach (var p in _st.Pinned) _clips.Add(new ClipItem { Text = p, Pinned = true });
        RefreshClips();
        RefreshLaunch();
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
        _ = EnsureHolidaysLoaded();
        _lastW = CollapsedWidth;
        Notch.Width = _lastW;
        Notch.Height = CollapsedHeight;
        UpdateNotchGeometry();
        RefreshCollapsed();
        StartupBtn.Content = IsStartup() ? "Startup: On" : "Startup: Off";
        ShowTab(0);
        PollVolume();
        _ = LoadWeather();

        _fast = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _fast.Tick += (_, _) => { UpdateEyes(); UpdateBars(); };
        _fast.Start();
        UpdateClock();

        var slow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        slow.Tick += async (_, _) => await SlowTick();
        slow.Start();

        RegisterHotkey();
        StartExtras();
        try { _mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); }
        catch { }
        await RefreshMedia();
    }

    // ---------- Hotkey (Alt+Space) ----------
    void RegisterHotkey()
    {
        var h = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(h)?.AddHook(WndProc);
        if (!RegisterHotKey(h, 1, 0x0001, 0x20))
            ShowToast("⚠️", "Alt+Space", "used by another app", 5);
        if (!RegisterHotKey(h, 2, 0x0001 | 0x0004, 0x20))
            ShowToast("⚠️", "Alt+Shift+Space", "used by another app", 5);
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == 0x0312 && w.ToInt32() == 1)
        {
            handled = true;
            new LauncherWindow().Show();
        }
        else if (msg == 0x0312 && w.ToInt32() == 2)
        {
            handled = true;
            if (_st.VisibilityMode == "Hidden")
            {
                _st.VisibilityMode = "Always";
                _st.AutoHideFullscreen = false;
                _st.Save();
                Notch.Visibility = Visibility.Visible;
            }
            Expand(true);
        }
        return IntPtr.Zero;
    }

    // ---------- Slow tick (every second) ----------
    async Task SlowTick()
    {
        _tick++;
        UpdateClock();
        UpdateSystem();
        await SystemTick();
        CheckFullscreen();
        TimerTick();
        CheckEvents();
        if (!_holidaysLoaded) _ = EnsureHolidaysLoaded();
        PollClipboard();
        await RefreshMedia();
        if (_tick % 2 == 0) ScanDownloads();
        if (_open && (_cur == 0 || _cur == 8)) PollVolume();
        if (_cur == 6) UpdateWorld();
        if (_cur == 10) UpdateWorldClockPage();
        if (_open && _cur == 5 && _tick % 2 == 0) await PingOnce();
        if (_bannerTitle != null && DateTime.Now > _bannerUntil) { _bannerIcon = _bannerTitle = _bannerSub = null; }
        RefreshCollapsed();
        if (_tick % 300 == 0 && !string.IsNullOrWhiteSpace(_st.City)) await LoadWeather();
    }

    // ---------- Expand and collapse ----------
    void Header_DragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        SaveWindowPosition();
    }

    void Notch_DragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        SaveWindowPosition();
    }

    void SaveWindowPosition()
    {
        ClampWindowPosition();
        _st.NotchLeft = Left;
        _st.NotchTop = Top;
        _st.Save();
    }

    void ClampWindowPosition()
    {
        double screenLeft = SystemParameters.VirtualScreenLeft;
        double screenTop = SystemParameters.VirtualScreenTop;
        Left = Math.Clamp(Left, screenLeft, Math.Max(screenLeft, screenLeft + SystemParameters.VirtualScreenWidth - Width));
        Top = Math.Clamp(Top, screenTop, Math.Max(screenTop, screenTop + SystemParameters.VirtualScreenHeight - Height));
    }

    void Notch_MouseEnter(object sender, MouseEventArgs e) { if (!_open) Expand(true); }

    void Notch_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_pinned || _busy || Notch.IsKeyboardFocusWithin) return;
        Expand(false);
    }

    void Notch_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!Notch.IsMouseOver && !Notch.IsKeyboardFocusWithin && !_pinned && !_busy) Expand(false);
        }), DispatcherPriority.Background);
    }

    double CollapsedWidth
    {
        get
        {
            int len = (_bannerTitle?.Length ?? 0) + (_bannerSub?.Length ?? 0);
            if (len == 0 && _timerRunning) len = 11;
            if (len == 0 && !string.IsNullOrEmpty(_dl)) len = _dl.Length;
            return len == 0 ? _st.NotchWidth : Math.Clamp(92 + len * 7.8, _st.NotchWidth, 440);
        }
    }

    double CollapsedHeight => _st.VisibilityMode == "Minimal" ? 8 : _st.NotchHeight;

    TimeSpan AnimationDuration => !_st.EnableAnimations || _saver
        ? TimeSpan.Zero
        : TimeSpan.FromMilliseconds(_st.AnimationSpeed == 1 ? 150 : 220);

    void Expand(bool open)
    {
        _open = open;
        var dur = AnimationDuration;
        IEasingFunction ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        _lastW = open ? 720 : CollapsedWidth;
        double targetH = open ? 404 : (_st.NotchStyle == "Line" && _statusKey == "" ? Math.Min(8, CollapsedHeight) : CollapsedHeight);

        Notch.BeginAnimation(WidthProperty, new DoubleAnimation(_lastW, dur) { EasingFunction = ease });
        Notch.BeginAnimation(HeightProperty, new DoubleAnimation(targetH, dur) { EasingFunction = ease });
        Pane.BeginAnimation(OpacityProperty, new DoubleAnimation(open ? 1 : 0, dur));
        Eyes.BeginAnimation(OpacityProperty, new DoubleAnimation(open ? 0 : 1, dur));
        StatusBar.BeginAnimation(OpacityProperty, new DoubleAnimation(open ? 0 : 1, dur));
        Pane.IsHitTestVisible = open;
        UpdateNotchGeometry();
        LeftNotchEar.Visibility = Visibility.Collapsed;
        RightNotchEar.Visibility = Visibility.Collapsed;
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
            icon = "⏱"; title = "Timer"; sub = FormatRemaining();
        }
        else if (!string.IsNullOrEmpty(_dl))
        {
            icon = "⬇"; title = "Downloading"; sub = _dl.Replace("Downloading ", "");
        }
        else if (_st.MusicInNotch && _playing)
        {
            icon = "♪"; title = SongText.Text; sub = ArtistText.Text;
        }

        string key = $"{icon}|{title}|{sub}";
        if (key != _statusKey)
        {
            _statusKey = key;
            StatusIcon.Text = icon;
            StatusIcon.Visibility = string.IsNullOrEmpty(icon) ? Visibility.Collapsed : Visibility.Visible;
            StatusTitle.Text = title;
            StatusSeparator.Visibility = string.IsNullOrEmpty(sub) ? Visibility.Collapsed : Visibility.Visible;
            StatusSub.Text = sub;
            StatusSub.Visibility = string.IsNullOrEmpty(sub) ? Visibility.Collapsed : Visibility.Visible;
        }
        bool hasToast = !string.IsNullOrEmpty(title);
        Eyes.Visibility = hasToast || !_st.EyesEnabled || _st.VisibilityMode == "Minimal"
            ? Visibility.Collapsed : Visibility.Visible;
        StatusBar.Visibility = hasToast ? Visibility.Visible : Visibility.Collapsed;
        MinimalIndicator.Visibility = !hasToast && _st.VisibilityMode == "Minimal"
            ? Visibility.Visible : Visibility.Collapsed;

        if (!_open && Math.Abs(CollapsedWidth - _lastW) > 1)
        {
            _lastW = CollapsedWidth;
            var dur = AnimationDuration;
            Notch.BeginAnimation(WidthProperty, new DoubleAnimation(_lastW, dur) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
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

    // ---------- Tabs ----------
    void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out var i)) ShowTab(i);
    }

    void DockTab_Click(object sender, RoutedEventArgs e) => Tab_Click(sender, e);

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

    void HeaderClose_Click(object sender, RoutedEventArgs e) => Expand(false);

    void OpenSettingsWindow_Click(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_st, settings =>
        {
            ApplySettings(settings);
        }, Application.Current.Shutdown, StartNotifications);
        window.Owner = this;
        window.ShowDialog();
    }

    void ShowTab(int i)
    {
        _cur = i;
        string[] titles = { "Home", "Clipboard", "Notes", "Files & Apps", "Focus & Time", "Tools", "Weather", "Quick Settings", "System", "Units", "Clock" };
        HeaderTitleText.Text = titles[i];
        for (int k = 0; k < _tabs.Length; k++)
        {
            _tabs[k].Visibility = k == i ? Visibility.Visible : Visibility.Collapsed;
            if (_tabBtns[k] is { } button)
            {
                button.Background = k == i ? Br("#FFFFFF") : Br("#111215");
                button.Foreground = k == i ? Br("#09090B") : Br("#A1A1AA");
            }
        }
        if (i == 0) _ = InitBrightness();
        if (i == 6)
        {
            UpdateWorld();
            if (!_weatherLoaded && !_weatherLoading && !string.IsNullOrWhiteSpace(_st.City)) _ = LoadWeather();
        }
        if (i == 9)
        {
            UpdateUnits();
            if (_rates == null || DateTime.Now - _ratesUpdatedAt > TimeSpan.FromHours(6))
                _ = LoadRates();
        }
        if (i == 10) { BuildWorldClockRows(); UpdateWorldClockPage(); }
    }

    void Pin_Click(object sender, RoutedEventArgs e)
    {
        _pinned = !_pinned;
        PinBtn.ToolTip = _pinned ? "Unpin notch" : "Pin notch";
        PinBtn.Foreground = _pinned ? Brushes.White : Br("#D4D4D8");
        PinBtn.Background = _pinned ? Br("#242630") : Brushes.Transparent;
        if (!_pinned) Expand(false);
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
        double eyeHeight = (_st.EyeStyle == 3 ? 24 : 22) * sizeScale;
        LeftEyeContainer.Width = RightEyeContainer.Width = eyeWidth;
        LeftEyeContainer.Height = RightEyeContainer.Height = eyeHeight;
        LeftEyeContainer.Margin = new Thickness(0, 0, 12 * sizeScale, 0);
        Eyes.Margin = new Thickness(0, 6 * sizeScale, 0, 0);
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
        foreach (var b in _bars) b.Height = _playing && !_saver ? 4 + _rnd.Next(0, 36) : 4;
    }

    // ---------- Clock, battery, system ----------
    void UpdateClock()
    {
        HeaderSubText.Text = $"{DateTime.Now:dddd, d MMM}  ·  {DateTime.Now:HH:mm}";
        if (IsLoaded && ClockLocalTimeText != null)
        {
            ClockLocalTimeText.Text = DateTime.Now.ToString("HH:mm");
            ClockLocalDateText.Text = DateTime.Now.ToString("dddd, d MMMM yyyy");
            var localZone = TimeZoneInfo.Local;
            var offset = localZone.GetUtcOffset(DateTime.Now);
            ClockLocalZoneText.Text = $"{localZone.StandardName}  ·  UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset.Duration():hh\\:mm}";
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
        _ramNow = m.Load;
        SysCpuPct.Text = $"{cpu:F0}%";
        SysRamPct.Text = $"{m.Load}%";
        CpuPct.Text = $"{cpu:F0}%";
        RamPct.Text = $"{m.Load}%";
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
        Notch.Visibility = _st.VisibilityMode == "Hidden"
            || (_st.AutoHideFullscreen && full) ? Visibility.Hidden : Visibility.Visible;
        if (_st.VisibilityMode == "Minimal" && full && _open)
            Expand(false);
        if (!_open)
        {
            Notch.BeginAnimation(HeightProperty, null);
            Notch.Height = CollapsedHeight;
        }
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
        Resources["Accent"] = Br(Themes[_st.Theme % Themes.Length]);
        ShowTab(_cur);
    }

    void ApplyScale()
    {
        double s = Math.Clamp(_st.NotchScale, 0.7, 1.3);
        Notch.RenderTransform = new ScaleTransform(s, s);
        Width = Math.Max(760, 720 * s + 32);
        Height = Math.Max(430, 404 * s + 20);
        if (!_open)
        {
            ApplyClosedNotchSize();
        }
        ClampWindowPosition();
    }

    void ApplyClosedNotchSize()
    {
        Notch.BeginAnimation(WidthProperty, null);
        Notch.BeginAnimation(HeightProperty, null);
        _lastW = CollapsedWidth;
        Notch.Width = _lastW;
        Notch.Height = CollapsedHeight;
        UpdateNotchGeometry();
    }

    void ApplyNotchStyle()
    {
        Notch.Margin = new Thickness(0);
        LeftNotchEar.Visibility = Visibility.Collapsed;
        RightNotchEar.Visibility = Visibility.Collapsed;
        UpdateNotchGeometry();
    }

    void Notch_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateNotchGeometry();

    void UpdateNotchGeometry()
    {
        double width = Notch.ActualWidth;
        double height = Notch.ActualHeight;
        if (width <= 0 || height <= 0) return;

        double bottomRadius = Math.Min(24, height * 0.18);
        double earRadius = Math.Min(42, height * 0.5);
        var geometry = BuildNotchGeometry(width, height, earRadius, bottomRadius);
        NotchContent.Clip = geometry;
        NotchShape.Data = geometry;
    }

    static StreamGeometry BuildNotchGeometry(double width, double height, double earRadius, double bottomRadius)
    {
        var geometry = new StreamGeometry();
        if (width <= 0 || height <= 0) return geometry;

        bottomRadius = Math.Clamp(bottomRadius, 0, Math.Min(width / 2, height / 2));
        earRadius = Math.Clamp(earRadius, 0, Math.Min(width / 3, height / 2));
        bottomRadius = Math.Min(bottomRadius, Math.Max(0, (width - 2 * earRadius) / 2));
        double earDepth = Math.Min(earRadius * 2, Math.Max(0, height - bottomRadius - 1));
        double earMid = earDepth / 2;
        double left = earRadius;
        double right = width - earRadius;
        double lower = height - bottomRadius;
        const double k = 0.55228475;

        using (StreamGeometryContext context = geometry.Open())
        {
            context.BeginFigure(new Point(left, 0), isFilled: true, isClosed: true);
            context.LineTo(new Point(right, 0), isStroked: false, isSmoothJoin: false);

            context.BezierTo(
                new Point(width, earMid),
                new Point(right + earRadius * 0.55, 0),
                new Point(width, earMid - earDepth * 0.18),
                isStroked: false, isSmoothJoin: true);
            context.BezierTo(
                new Point(right, earDepth),
                new Point(width, earMid + earDepth * 0.18),
                new Point(right + earRadius * 0.48, earDepth),
                isStroked: false, isSmoothJoin: true);
            context.LineTo(new Point(right, lower), isStroked: false, isSmoothJoin: false);

            context.BezierTo(
                new Point(right - bottomRadius, height),
                new Point(right, lower + bottomRadius * k),
                new Point(right - bottomRadius * (1 - k), height),
                isStroked: false, isSmoothJoin: true);
            context.LineTo(new Point(left + bottomRadius, height), isStroked: false, isSmoothJoin: false);
            context.BezierTo(
                new Point(left, lower),
                new Point(left + bottomRadius * (1 - k), height),
                new Point(left, lower + bottomRadius * k),
                isStroked: false, isSmoothJoin: true);
            context.LineTo(new Point(left, earDepth), isStroked: false, isSmoothJoin: false);

            context.BezierTo(
                new Point(0, earMid),
                new Point(left - earRadius * 0.48, earDepth),
                new Point(0, earMid + earDepth * 0.18),
                isStroked: false, isSmoothJoin: true);
            context.BezierTo(
                new Point(left, 0),
                new Point(0, earMid - earDepth * 0.18),
                new Point(left - earRadius * 0.55, 0),
                isStroked: false, isSmoothJoin: true);
        }

        geometry.Freeze();
        return geometry;
    }

    void ApplyInvisible()
    {
        var h = new WindowInteropHelper(this).Handle;
        SetWindowDisplayAffinity(h, _st.Invisible ? 0x11u : 0u);
        InvisBtn.Content = "Screen share hide: " + (_st.Invisible ? "On" : "Off");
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
        _st = settings;
        _st.Save();
        ApplyTheme();
        ApplyEyes();
        ApplyScale();
        ApplyNotchStyle();
        ApplyInvisible();
        ApplyEdgeLight();
        AnimBtn.Content = "Animations: " + (_st.EnableAnimations ? "On" : "Off");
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
        if (!_open)
        {
            ApplyClosedNotchSize();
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
    void Anim_Click(object sender, RoutedEventArgs e)
    {
        _st.EnableAnimations = !_st.EnableAnimations;
        _st.AnimationSpeed = _st.EnableAnimations ? 1 : 0;
        _st.Save();
        AnimBtn.Content = "Animations: " + (_st.EnableAnimations ? "On" : "Off");
        ApplyEdgeLight();
    }

    static bool IsStartup()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(AppName) != null;
    }

    static void SetStartupRegistration(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, true)
            ?? throw new InvalidOperationException("The Windows startup registry key is unavailable.");
        if (enabled)
            key.SetValue(AppName, "\"" + Environment.ProcessPath + "\"");
        else
            key.DeleteValue(AppName, false);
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
        _st.Save();
        var handle = new WindowInteropHelper(this).Handle;
        UnregisterHotKey(handle, 1);
        UnregisterHotKey(handle, 2);
        Application.Current.Shutdown();
    }
}