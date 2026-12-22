namespace MyNotch;

// System page (battery, network, performance, audio), plus the extra background features:
// Windows notifications, Bluetooth connect alerts, holidays, focus card, audio output and mixer.
public partial class MainWindow
{
    const int Hist = 30;
    readonly Queue<double> _hCpu = new(), _hRam = new(), _hDisk = new(), _hDown = new(), _hUp = new();
    double _cpuNow, _ramNow, _diskNow = -1;
    long _netRx, _netTx;
    DateTime _netAt;
    bool _netInit;
    double _downBps, _upBps;
    string _ssid = "", _wifiInfo = "";
    int _battHealth = -1;
    bool _extrasStarted, _wifiBusy;
    int _sysTick;

    string _outputName = "Output";
    string _defaultOutputId = "";
    List<(string Name, string Id)> _outputs = new();

    Windows.UI.Notifications.Management.UserNotificationListener? _listener;
    readonly HashSet<uint> _seenToasts = new();
    bool _notifReady;
    Windows.Devices.Enumeration.DeviceWatcher? _btWatcher;

    // =====================================================
    // Start-up of background features
    // =====================================================
    void StartExtras()
    {
        if (_extrasStarted) return;
        _extrasStarted = true;
        StartBluetoothWatcher();
        _ = LoadHolidays();
        _ = RefreshBatteryHealth();
        _ = RefreshAudioDevice();
        _ = RefreshWifi();
        UpdateStorageUsage();
    }

    // =====================================================
    // System page
    // =====================================================
    async Task SystemTick()
    {
        _sysTick++;
        SampleNetwork();
        await PollNotifications();
        if (_sysTick % 10 == 0) UpdateStorageUsage();
        Push(_hCpu, _cpuNow);
        Push(_hRam, _ramNow);
        Push(_hDisk, Math.Max(0, _diskNow));
        if (_sysTick % 600 == 0) _ = RefreshBatteryHealth();
        if (_open && _cur == 8)
        {
            UpdateSystemPage();
            if (_sysTick % 10 == 0) await RefreshWifi();
        }
    }

    static void Push(Queue<double> q, double v)
    {
        q.Enqueue(v);
        while (q.Count > Hist) q.Dequeue();
    }

    static void Spark(System.Windows.Shapes.Polyline line, IEnumerable<double> data, double max, double w, double h,
        bool animate = false, bool adaptiveRange = false, bool pulseWhenFlat = false)
    {
        var arr = data.TakeLast(Hist).ToArray();
        var pts = new PointCollection();
        bool flatData = pulseWhenFlat && arr.Length > 0 && arr.All(value => value == arr[0]);
        if (arr.Length > 0 && max > 0)
        {
            double inset = Math.Max(1.5, line.StrokeThickness);
            double plotWidth = Math.Max(0, w - inset * 2);
            double plotHeight = Math.Max(0, h - inset * 2);
            double phase = Environment.TickCount64 / 1500d;

            double minValue = 0;
            double maxValue = max;
            if (adaptiveRange)
            {
                double observedMin = arr.Min();
                double observedMax = arr.Max();
                double range = Math.Max(1, observedMax - observedMin);
                double center = (observedMin + observedMax) / 2;
                minValue = Math.Max(0, center - range / 2);
                maxValue = Math.Min(max, center + range / 2);
                if (maxValue - minValue < range)
                {
                    if (minValue <= 0) maxValue = Math.Min(max, range);
                    else minValue = Math.Max(0, maxValue - range);
                }
            }

            int firstSample = Hist - arr.Length;
            double valueRange = Math.Max(double.Epsilon, maxValue - minValue);
            for (int i = 0; i < Hist; i++)
            {
                int sampleIndex = Math.Clamp(i - firstSample, 0, arr.Length - 1);
                double normalized = Math.Clamp((arr[sampleIndex] - minValue) / valueRange, 0, 1);
                double x = inset + plotWidth * i / (Hist - 1);
                double y = inset + plotHeight * (1 - normalized);
                if (flatData)
                    y = Math.Clamp(y + Math.Sin(i * 0.48 + phase) * 1.25, inset, h - inset);
                pts.Add(new Point(x, y));
            }
        }
        line.Points = pts;
        if (animate && arr.Length > 0)
            AnimateSparkline(line, flatData);
    }

    static void AnimateSparkline(System.Windows.Shapes.Polyline line, bool pulseWhenFlat)
    {
        var scale = new ScaleTransform(0.96, 1);
        var shift = new TranslateTransform(3, 0);
        var transform = new TransformGroup();
        transform.Children.Add(scale);
        transform.Children.Add(shift);
        line.RenderTransformOrigin = new Point(1, 0.5);
        line.RenderTransform = transform;

        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        TimeSpan duration = TimeSpan.FromMilliseconds(240);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.96, 1, duration) { EasingFunction = easing });
        shift.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(3, 0, duration) { EasingFunction = easing });
        if (pulseWhenFlat)
        {
            shift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(1.25, -1.25, TimeSpan.FromMilliseconds(260))
                {
                    AutoReverse = true,
                    EasingFunction = easing
                });
            line.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0.78, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = easing });
        }
    }

    static string FormatRate(double bytesPerSec)
    {
        if (bytesPerSec >= 1048576) return $"{bytesPerSec / 1048576:0.0} MB/s";
        if (bytesPerSec >= 1024) return $"{bytesPerSec / 1024:0} KB/s";
        return $"{bytesPerSec:0} B/s";
    }

    void UpdateSystemPage()
    {
        if (GetSystemPowerStatus(out var s))
        {
            bool has = s.Percent != 255;
            SysBattPct.Text = has ? s.Percent + "%" : "AC power";
            SysBattState.Text = !has ? "No battery"
                : s.AC == 1 ? (s.Percent >= 100 ? "Fully charged" : "Charging")
                : (s.Life > 0 ? $"{s.Life / 3600}h {s.Life % 3600 / 60}m left" : "On battery");
            SysBattBar.Value = has ? s.Percent : 0;
            BattHealthText.Text = _battHealth > 0 ? $"HEALTH {_battHealth}%" : "";
        }

        WifiName.Text = string.IsNullOrEmpty(_ssid) ? "Not connected" : _ssid;
        WifiDetail.Text = _wifiInfo;
        NetDownText.Text = FormatRate(_downBps);
        NetUpText.Text = FormatRate(_upBps);
        Spark(DownLine, _hDown, Math.Max(10240, _hDown.DefaultIfEmpty(0.0).Max()), 50, 18);
        Spark(UpLine, _hUp, Math.Max(10240, _hUp.DefaultIfEmpty(0.0).Max()), 50, 18);

        SysCpuPct.Text = $"{_cpuNow:F0}%";
        SysRamPct.Text = $"{_ramNow:F0}%";
        SysDiskPct.Text = _diskNow < 0 ? "—" : $"{_diskNow:F0}%";
        Spark(CpuLine, _hCpu, 100, 78, 22, animate: true, adaptiveRange: true);
        Spark(RamLine, _hRam, 100, 78, 22, animate: true, adaptiveRange: true);
        Spark(DiskLine, _hDisk, 100, 78, 22, animate: true, adaptiveRange: true, pulseWhenFlat: true);
    }

    void UpdateStorageUsage()
    {
        try
        {
            string? systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
            var drive = DriveInfo.GetDrives().FirstOrDefault(d =>
                d.IsReady && string.Equals(d.RootDirectory.FullName, systemRoot, StringComparison.OrdinalIgnoreCase));
            _diskNow = drive == null || drive.TotalSize <= 0
                ? -1
                : Math.Clamp(100d * (drive.TotalSize - drive.AvailableFreeSpace) / drive.TotalSize, 0, 100);
        }
        catch (IOException)
        {
            _diskNow = -1;
        }
        catch (UnauthorizedAccessException)
        {
            _diskNow = -1;
        }
    }

    void SampleNetwork()
    {
        try
        {
            long rx = 0, tx = 0;
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                var t = ni.NetworkInterfaceType;
                if (t == System.Net.NetworkInformation.NetworkInterfaceType.Loopback ||
                    t == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                var st = ni.GetIPv4Statistics();
                rx += st.BytesReceived;
                tx += st.BytesSent;
            }
            var now = DateTime.UtcNow;
            if (_netInit)
            {
                double dt = (now - _netAt).TotalSeconds;
                if (dt > 0)
                {
                    _downBps = Math.Max(0, (rx - _netRx) / dt);
                    _upBps = Math.Max(0, (tx - _netTx) / dt);
                }
            }
            _netRx = rx; _netTx = tx; _netAt = now; _netInit = true;
            Push(_hDown, _downBps);
            Push(_hUp, _upBps);
        }
        catch { }
    }

    static async Task<string> RunTool(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            var o = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            return o;
        }
        catch { return ""; }
    }

    async Task RefreshWifi()
    {
        if (_wifiBusy) return;
        _wifiBusy = true;
        try
        {
            var o = await RunTool("netsh", "wlan show interfaces");
            string Val(string key)
            {
                var m = Regex.Match(o, @"^\s*" + Regex.Escape(key) + @"\s*:\s*(.+)$", RegexOptions.Multiline);
                return m.Success ? m.Groups[1].Value.Trim() : "";
            }
            string state = Val("State"), ssid = Val("SSID");
            if (state.Equals("connected", StringComparison.OrdinalIgnoreCase) && ssid.Length > 0)
            {
                string radio = Val("Radio type");
                string gen = radio.EndsWith("be") ? "Wi-Fi 7" : radio.EndsWith("ax") ? "Wi-Fi 6"
                           : radio.EndsWith("ac") ? "Wi-Fi 5" : radio.EndsWith("n") ? "Wi-Fi 4" : "Wi-Fi";
                string rate = Val("Receive rate (Mbps)");
                _ssid = ssid;
                _wifiInfo = gen + (rate.Length > 0 ? $"  |  {rate} Mbps" : "");
            }
            else
            {
                var eth = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                    n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                    n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet);
                if (eth != null) { _ssid = "Ethernet"; _wifiInfo = $"Wired  |  {eth.Speed / 1_000_000} Mbps"; }
                else { _ssid = ""; _wifiInfo = "No connection"; }
            }
        }
        catch { }
        finally { _wifiBusy = false; }
    }

    async Task RefreshBatteryHealth()
    {
        var o = await Ps("$f=(Get-CimInstance -Namespace root/WMI -ClassName BatteryFullChargedCapacity -ErrorAction SilentlyContinue | Select-Object -First 1).FullChargedCapacity; " +
                         "$d=(Get-CimInstance -Namespace root/WMI -ClassName BatteryStaticData -ErrorAction SilentlyContinue | Select-Object -First 1).DesignedCapacity; " +
                         "if ($f -and $d) { [math]::Round(100*$f/$d) }");
        if (int.TryParse(o.Trim(), out var h) && h > 0) _battHealth = Math.Min(h, 100);
    }

    // =====================================================
    // Audio output device and per-app mixer
    // =====================================================
    static string Shorten(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "...";

    async Task RefreshAudioDevice()
    {
        try
        {
            string previousOutputId = _defaultOutputId;
            _defaultOutputId = Windows.Media.Devices.MediaDevice.GetDefaultAudioRenderId(Windows.Media.Devices.AudioDeviceRole.Default);
            if (!string.Equals(previousOutputId, _defaultOutputId, StringComparison.Ordinal))
                Audio.RefreshEndpoint();
            var devs = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(Windows.Devices.Enumeration.DeviceClass.AudioRender);
            _outputs = devs.Where(d => d.IsEnabled).Select(d => (d.Name, d.Id)).ToList();
            var cur = _outputs.FirstOrDefault(x => x.Id == _defaultOutputId);
            _outputName = string.IsNullOrEmpty(cur.Name) ? "Output" : cur.Name;
            OutputBtn.Content = Shorten(_outputName, 30) + "  ▾";
        }
        catch { }
    }

    async void SwitchOutput_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAudioDevice();
        if (_outputs.Count < 2) { ShowBanner("Sound output", 4, "Only one device found", "🔊"); return; }
        int i = _outputs.FindIndex(x => x.Id == _defaultOutputId);
        var next = _outputs[(i + 1) % _outputs.Count];
        var m = Regex.Match(next.Id, @"\{0\.0\.[01]\.00000000\}\.\{[0-9a-fA-F\-]+\}");
        if (!m.Success) { ShowBanner("Cannot switch to this device", 4, "", "🔊"); return; }
        try
        {
            var pc = (IPolicyConfig)new PolicyConfigClient();
            for (int role = 0; role < 3; role++) pc.SetDefaultEndpoint(m.Value, role);
        }
        catch (Exception ex) { ShowBanner("Switch failed", 5, ex.Message, "🔊"); return; }
        await Task.Delay(300);
        await RefreshAudioDevice();
        Audio.RefreshEndpoint();
        PollVolume();
        ShowBanner(Shorten(next.Name, 26), 4, "Selected", "🔊");
    }

    void SoundSettings_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true }); } catch { }
    }

    void Mixer_Click(object sender, RoutedEventArgs e)
    {
        MixerOverlay.Visibility = Visibility.Visible;
        BuildMixer();
    }

    void MixerClose_Click(object sender, RoutedEventArgs e) => MixerOverlay.Visibility = Visibility.Collapsed;

    void BuildMixer()
    {
        MixerPanel.Children.Clear();
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            en.GetDefaultAudioEndpoint(0, 1, out var dev);
            var iid = typeof(IAudioSessionManager2).GUID;
            dev.Activate(ref iid, 23, IntPtr.Zero, out var o);
            var mgr = (IAudioSessionManager2)o;
            mgr.GetSessionEnumerator(out var sessions);
            sessions.GetCount(out int count);
            int shown = 0;
            for (int i = 0; i < count; i++)
            {
                sessions.GetSession(i, out var ctl);
                var c2 = (IAudioSessionControl2)ctl;
                var vol = (ISimpleAudioVolume)ctl;
                c2.GetProcessId(out uint pid);
                string name = "System sounds";
                if (pid != 0)
                {
                    try { name = Process.GetProcessById((int)pid).ProcessName; }
                    catch { continue; }
                }
                vol.GetMasterVolume(out float v);
                AddMixerRow(name, v, vol);
                shown++;
            }
            if (shown == 0)
                MixerPanel.Children.Add(new TextBlock { Text = "No app is using sound right now. Start music or a video, then open the mixer again." });
        }
        catch (Exception ex)
        {
            MixerPanel.Children.Add(new TextBlock { Text = "Mixer unavailable: " + ex.Message, TextWrapping = TextWrapping.Wrap });
        }
    }

    void AddMixerRow(string name, float level, ISimpleAudioVolume vol)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var pct = new TextBlock { Text = $"{level * 100:F0}%", HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = level * 100, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) };
        slider.ValueChanged += (s, ev) =>
        {
            var g = Guid.Empty;
            vol.SetMasterVolume((float)(ev.NewValue / 100), ref g);
            pct.Text = $"{ev.NewValue:F0}%";
        };
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(pct, 2);
        row.Children.Add(label);
        row.Children.Add(slider);
        row.Children.Add(pct);
        MixerPanel.Children.Add(row);
    }

    // =====================================================
    // Public holidays (Nager.Date, free, no key)
    // =====================================================
    async Task LoadHolidays()
    {
        await EnsureHolidaysLoaded();
    }

    // =====================================================
    // Windows notifications on the notch (needs Windows permission)
    // =====================================================
    async Task<bool> StartNotifications()
    {
        if (_notifReady) return true;
        try
        {
            _listener = Windows.UI.Notifications.Management.UserNotificationListener.Current;
            var access = await _listener.RequestAccessAsync();
            if (access != Windows.UI.Notifications.Management.UserNotificationListenerAccessStatus.Allowed)
            {
                _notifReady = false;
                ShowBanner("Notifications", 8, "Allow access in Windows Settings > Privacy", "🔔");
                return false;
            }
            var current = await _listener.GetNotificationsAsync(Windows.UI.Notifications.NotificationKinds.Toast);
            foreach (var n in current) _seenToasts.Add(n.Id);
            _notifReady = true;
            return true;
        }
        catch (Exception ex)
        {
            _notifReady = false;
            ShowBanner("Notification access failed", 6, ex.Message, "🔔");
            return false;
        }
    }

    async void Notifications_Click(object sender, RoutedEventArgs e)
    {
        await StartNotifications();
        NotificationsBtn.Content = _notifReady ? "Windows notifications: On" : "Enable Windows notifications";
    }

    async Task PollNotifications()
    {
        if (!_notifReady || _listener == null || _tick % 2 != 0) return;
        try
        {
            var list = await _listener.GetNotificationsAsync(Windows.UI.Notifications.NotificationKinds.Toast);
            foreach (var n in list)
            {
                if (!_seenToasts.Add(n.Id)) continue;
                string app = n.AppInfo?.DisplayInfo?.DisplayName ?? "Notification";
                string title = "", body = "";
                var binding = n.Notification.Visual.GetBinding(Windows.UI.Notifications.KnownNotificationBindings.ToastGeneric);
                if (binding != null)
                {
                    var texts = binding.GetTextElements();
                    if (texts.Count > 0) title = texts[0].Text;
                    if (texts.Count > 1) body = texts[1].Text;
                }
                ShowBanner(title.Length > 0 ? title : app, 7, body.Length > 0 ? body : app, "🔔");
            }
        }
        catch { }
    }

    // =====================================================
    // Bluetooth device connected alerts
    // =====================================================
    void StartBluetoothWatcher()
    {
        try
        {
            var selector = Windows.Devices.Bluetooth.BluetoothDevice.GetDeviceSelectorFromConnectionStatus(
                Windows.Devices.Bluetooth.BluetoothConnectionStatus.Connected);
            _btWatcher = Windows.Devices.Enumeration.DeviceInformation.CreateWatcher(selector);
            bool ready = false;
            _btWatcher.EnumerationCompleted += (w, o) => ready = true;
            _btWatcher.Added += (w, info) =>
            {
                if (!ready) return;
                Dispatcher.BeginInvoke(new Action(() => ShowBanner(Shorten(info.Name, 24), 5, "Connected", "🎧")));
            };
            _btWatcher.Start();
        }
        catch { }
    }

    void StopBluetoothWatcher()
    {
        var watcher = _btWatcher;
        _btWatcher = null;
        if (watcher == null) return;

        try
        {
            watcher.Stop();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Trace.TraceWarning($"Could not stop the Bluetooth device watcher cleanly: {ex}");
        }
    }

}
