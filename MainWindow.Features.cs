using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Numerics;
using System.Text;
using System.Text.Json.Serialization;
using System.Windows.Data;

namespace MyNotch;

sealed class NoteChecklistItem : INotifyPropertyChanged
{
    string _text = "";
    bool _done;

    public string Text
    {
        get => _text;
        set => SetField(ref _text, value ?? "");
    }

    public bool Done
    {
        get => _done;
        set => SetField(ref _done, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}

sealed class NoteItem : INotifyPropertyChanged
{
    string _id = Guid.NewGuid().ToString("N");
    string _title = "Untitled note";
    string _body = "";
    bool _isPinned;
    DateTime _createdAt = DateTime.UtcNow;
    DateTime _updatedAt = DateTime.UtcNow;
    ObservableCollection<NoteChecklistItem> _checklist = new();

    public string Id { get => _id; set => SetField(ref _id, value ?? Guid.NewGuid().ToString("N")); }
    public string Title { get => _title; set => SetField(ref _title, value ?? ""); }
    public string Body { get => _body; set => SetField(ref _body, value ?? ""); }
    public bool IsPinned { get => _isPinned; set => SetField(ref _isPinned, value); }
    public DateTime CreatedAt { get => _createdAt; set => SetField(ref _createdAt, value); }
    public DateTime UpdatedAt
    {
        get => _updatedAt;
        set
        {
            if (SetField(ref _updatedAt, value)) OnPropertyChanged(nameof(DateLabel));
        }
    }

    public ObservableCollection<NoteChecklistItem> Checklist
    {
        get => _checklist;
        set
        {
            if (ReferenceEquals(_checklist, value)) return;
            _checklist.CollectionChanged -= Checklist_CollectionChanged;
            foreach (NoteChecklistItem oldItem in _checklist) oldItem.PropertyChanged -= ChecklistItem_PropertyChanged;
            _checklist = value ?? new ObservableCollection<NoteChecklistItem>();
            _checklist.CollectionChanged += Checklist_CollectionChanged;
            foreach (NoteChecklistItem item in _checklist) item.PropertyChanged += ChecklistItem_PropertyChanged;
            OnPropertyChanged(nameof(Checklist));
            OnPropertyChanged(nameof(HasChecklist));
            OnPropertyChanged(nameof(Summary));
        }
    }

    [JsonIgnore]
    public bool HasChecklist => Checklist.Count > 0;

    [JsonIgnore]
    public string DateLabel => UpdatedAt.ToLocalTime().ToString("MMM d");

    [JsonIgnore]
    public string Summary
    {
        get
        {
            if (Checklist.Count > 0) return $"{Checklist.Count(item => item.Done)}/{Checklist.Count} done";
            string preview = string.Join(" ", Body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (string.IsNullOrWhiteSpace(preview)) return "No preview yet";
            return preview.Length > 62 ? preview[..62] + "..." : preview;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public NoteItem() => _checklist.CollectionChanged += Checklist_CollectionChanged;

    void Checklist_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
            foreach (NoteChecklistItem item in e.OldItems) item.PropertyChanged -= ChecklistItem_PropertyChanged;
        if (e.NewItems != null)
            foreach (NoteChecklistItem item in e.NewItems) item.PropertyChanged += ChecklistItem_PropertyChanged;
        OnPropertyChanged(nameof(HasChecklist));
        OnPropertyChanged(nameof(Summary));
    }

    void ChecklistItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NoteChecklistItem.Done)) OnPropertyChanged(nameof(Summary));
    }

    bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        if (propertyName == nameof(Body)) OnPropertyChanged(nameof(Summary));
        return true;
    }

    void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

class ShelfItem
{
    public string Path = "";
    public override string ToString() => System.IO.Path.GetFileName(Path);
}

record HolidayItem(DateTime Date, string Name);

public partial class MainWindow
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    readonly List<HolidayItem> _holidays = new();
    bool _holidayFallbackLoaded;
    bool _liveHolidaysLoaded;
    bool _holidaysLoading;
    int _holidayFallbackYear;
    int _holidayRetryCount;
    DateTime _nextHolidayRetryUtc = DateTime.MinValue;
    string _notifiedHolidayKey = "";

    // =====================================================
    // Clean exit (hides notch, unregisters hotkey, closes)
    // =====================================================
    public void ExitNotchApp()
    {
        if (_exiting) return;
        _exiting = true;
        _fast?.Stop();
        _slow?.Stop();
        _briTimer?.Stop();
        StopBluetoothWatcher();

        if (_brightnessWorker is { } brightnessWorker)
        {
            try
            {
                if (!brightnessWorker.HasExited)
                {
                    brightnessWorker.StandardInput.Close();
                    if (!brightnessWorker.WaitForExit(500)) brightnessWorker.Kill();
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                Trace.TraceError($"Could not stop the brightness worker cleanly: {ex}");
            }
            finally
            {
                brightnessWorker.Dispose();
                _brightnessWorker = null;
            }
        }

        _st.Save();

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(hwnd, 1);
            UnregisterHotKey(hwnd, 2);
            UnregisterHotKey(hwnd, 3);
            UnregisterHotKey(hwnd, 4);
            DetachClipboardListener();
        }

        Notch.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Collapsed;
        // Go through App so the single-instance mutex is released cleanly.
        if (Application.Current is App app) app.RequestShutdown();
        else Application.Current.Shutdown();
    }

    // =====================================================
    // Volume, brightness, quick toggles
    // =====================================================
    void PollVolume()
    {
        if (VolSlider.IsMouseCaptureWithin || VolSlider2.IsMouseCaptureWithin || MixerMasterSlider.IsMouseCaptureWithin) return;
        _suppress = true;
        try
        {
            double v = Audio.GetVolume() * 100;
            VolSlider.Value = v;
            VolSlider2.Value = v;
            MixerMasterSlider.Value = v;
            VolumeValueText.Text = $"{v:F0}%";
            SysVolPct.Text = $"{v:F0}%";
            MixerMasterPercent.Text = $"{v:F0}%";
            bool muted = Audio.GetMute();
            HomeMuteBtn.Content = muted ? "Unmute sound" : "Mute sound";
            MixerMasterMuteBtn.Content = muted ? "Unmute" : "Mute";
        }
        finally { _suppress = false; }
    }

    void Vol_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress || !IsLoaded) return;
        ApplyMasterVolume(e.NewValue);
    }

    void MixerMaster_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress || !IsLoaded) return;
        ApplyMasterVolume(e.NewValue);
    }

    void ApplyMasterVolume(double v)
    {
        Audio.SetVolume((float)(v / 100));
        _suppress = true;
        try
        {
            VolSlider.Value = v;
            VolSlider2.Value = v;
            MixerMasterSlider.Value = v;
            VolumeValueText.Text = $"{v:F0}%";
            SysVolPct.Text = $"{v:F0}%";
            MixerMasterPercent.Text = $"{v:F0}%";
        }
        finally { _suppress = false; }
    }

    bool _briInit;
    DispatcherTimer? _briTimer;
    Process? _brightnessWorker;
    string? _brightnessError;

    async Task InitBrightness()
    {
        if (_briInit) return;
        _briInit = true;
        try
        {
            const string script =
                "$m = Get-WmiObject -Namespace root/WMI -Class WmiMonitorBrightnessMethods | Select-Object -First 1; " +
                "$b = Get-WmiObject -Namespace root/WMI -Class WmiMonitorBrightness | Select-Object -First 1; " +
                "if ($null -eq $m -or $null -eq $b) { [Console]::WriteLine(-1); exit }; " +
                "[Console]::WriteLine([int]$b.CurrentBrightness); " +
                "while (($line = [Console]::ReadLine()) -ne $null) { " +
                "[int]$value = 0; if ([int]::TryParse($line, [ref]$value)) { " +
                "$result = $m.WmiSetBrightness(1, [byte]$value); " +
                "if ($result.ReturnValue -ne 0) { [Console]::Error.WriteLine($result.ReturnValue) } } }";
            var startInfo = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-NoLogo");
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(script);

            var worker = new Process { StartInfo = startInfo };
            worker.ErrorDataReceived += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(args.Data)) _brightnessError = args.Data;
            };
            if (!worker.Start()) throw new InvalidOperationException("Could not start the display brightness service.");
            _brightnessWorker = worker;
            worker.BeginErrorReadLine();
            string? output = await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8));
            if (!int.TryParse(output, NumberStyles.Integer, CultureInfo.InvariantCulture, out int brightness) ||
                brightness is < 1 or > 100)
                throw new InvalidOperationException("This display does not report a controllable brightness level.");

            _suppress = true;
            BriSlider.Value = brightness;
            BrightnessValueText.Text = $"{brightness}%";
            _suppress = false;
            BriSlider.IsEnabled = true;
            _briTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            _briTimer.Tick += (_, _) =>
            {
                _briTimer.Stop();
                if (_brightnessWorker is not { HasExited: false } active)
                {
                    BrightnessUnavailable("The display brightness worker stopped.");
                    return;
                }
                try
                {
                    active.StandardInput.WriteLine(((int)BriSlider.Value).ToString(CultureInfo.InvariantCulture));
                }
                catch (IOException ex) { BrightnessUnavailable(ex.Message); }
                catch (InvalidOperationException ex) { BrightnessUnavailable(ex.Message); }
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            _suppress = false;
            BrightnessUnavailable(_brightnessError ?? ex.Message);
            if (_brightnessWorker is { HasExited: false } worker)
            {
                try { worker.Kill(); } catch (InvalidOperationException) { }
            }
            _brightnessWorker?.Dispose();
            _brightnessWorker = null;
        }
    }

    void Bri_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress || !IsLoaded) return;
        int value = (int)e.NewValue;
        BrightnessValueText.Text = $"{value}%";
        _briTimer?.Stop();
        _briTimer?.Start();
    }

    void BrightnessUnavailable(string message)
    {
        BriSlider.IsEnabled = false;
        BriSlider.ToolTip = message;
        BrightnessValueText.Text = "N/A";
        ShowBanner("Brightness unavailable", 5, message, "☀");
    }

    void HomeMute_Click(object sender, RoutedEventArgs e)
    {
        bool muted = Audio.ToggleMute();
        PollVolume();
        HomeMuteBtn.Content = muted ? "Unmute sound" : "Mute sound";
        ShowBanner("Sound", 3, muted ? "Muted" : "On", muted ? "🔇" : "🔊");
    }

    static async Task<string> Ps(string script)
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script },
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

    void Mute_Click(object sender, RoutedEventArgs e)
    {
        bool m = Audio.ToggleMute(0);
        PollVolume();
        ShowBanner("Speakers", 3, m ? "Muted" : "On", m ? "🔇" : "🔊");
    }

    void MixerMasterMute_Click(object sender, RoutedEventArgs e)
    {
        bool muted = Audio.ToggleMute(0);
        PollVolume();
        ShowBanner("Speakers", 3, muted ? "Muted" : "On", muted ? "🔇" : "🔊");
    }

    void Mic_Click(object sender, RoutedEventArgs e)
    {
        bool m = Audio.ToggleMute(1);
        ShowBanner("Microphone", 3, m ? "Muted" : "On", "🎤");
    }

    void Dark_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", true);
            if (k == null) return;
            int cur = (int)(k.GetValue("AppsUseLightTheme") ?? 1);
            int next = cur == 1 ? 0 : 1;
            k.SetValue("AppsUseLightTheme", next, RegistryValueKind.DWord);
            k.SetValue("SystemUsesLightTheme", next, RegistryValueKind.DWord);
            ShowBanner("Appearance", 3, next == 0 ? "Dark mode" : "Light mode", "🌓");
        }
        catch { ShowBanner("Could not change theme", 3); }
    }

    void Wifi_Click(object sender, RoutedEventArgs e) => _ = ToggleRadio(RadioKind.WiFi);
    void Bt_Click(object sender, RoutedEventArgs e) => _ = ToggleRadio(RadioKind.Bluetooth);

    async Task ToggleRadio(RadioKind kind)
    {
        try
        {
            var acc = await Radio.RequestAccessAsync();
            if (acc != RadioAccessStatus.Allowed) { ShowBanner("Radio access denied", 4); return; }
            var radios = await Radio.GetRadiosAsync();
            var r = radios.FirstOrDefault(x => x.Kind == kind);
            if (r == null) { ShowBanner(kind + " not found", 3); return; }
            var to = r.State == RadioState.On ? RadioState.Off : RadioState.On;
            await r.SetStateAsync(to);
            ShowBanner(kind == RadioKind.WiFi ? "Wi-Fi" : "Bluetooth", 3, to.ToString(), kind == RadioKind.WiFi ? "📶" : "🎧");
        }
        catch (Exception ex) { ShowBanner(ex.Message, 4); }
    }

    // =====================================================
    // Clipboard history
    // =====================================================
    readonly List<ClipItem> _clips = new();
    uint _lastClipboardSequence;
    bool _clipboardCaptureInProgress;
    bool _clipboardCapturePending;
    bool _clipboardSeedPending;
    const string PinnedClipPrefix = "MyNotchClip:v1:";
    static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".webm", ".wmv", ".m4v"
    };
    static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tiff", ".tif"
    };
    static string ClipboardCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch", "clipboard");
    bool _suppressClipSelection;
    bool _clipVideoPendingPlay;
    bool _clipVideoIsPlaying;
    bool _clipVideoIsMuted;
    bool _clipVideoSeeking;
    bool _updatingClipVideoProgress;
    string? _clipVideoSourcePath;
    DispatcherTimer? _clipVideoTimer;

class ClipItem
{
    public string Kind { get; set; } = "Text";
    public string Text = "";
    public string MediaPath = "";
    public string CachePath = "";
    public string ContentKey = "";
    public string ImageName = "";
    public long SizeBytes;
    public bool Pinned { get; set; }
    public System.Windows.Media.ImageSource? Thumbnail { get; set; }
    public int ImageWidth;
    public int ImageHeight;
    public DateTime ImageCaptured = DateTime.UtcNow;
    public TimeSpan? VideoDuration;
    public bool PreviewLoaded;
    public Task? PreviewLoadTask;

    public string SearchText => $"{Text} {MediaPath} {ImageName}";
    public string BadgeText => Kind == "Video"
        ? Path.GetExtension(MediaPath).TrimStart('.').ToUpperInvariant()
        : Kind == "Image" ? "IMG" : "";

    public string DisplayText
    {
        get
        {
            if (Kind == "Image")
            {
                if (!string.IsNullOrWhiteSpace(ImageName)) return ImageName;
                return MediaPath.Length > 0 ? Path.GetFileName(MediaPath) : "Clipboard image";
            }
            if (Kind == "Video") return Path.GetFileName(MediaPath);
            return Text.Replace("\r", " ").Replace("\n", " ");
        }
    }

    public string MetaText
    {
        get
        {
            var parts = new List<string>();
            if (Kind == "Image")
            {
                if (ImageWidth > 0 && ImageHeight > 0) parts.Add($"{ImageWidth} × {ImageHeight}");
                if (SizeBytes > 0) parts.Add(MainWindow.FormatClipboardSize(SizeBytes));
                parts.Add(ImageCaptured.ToLocalTime().ToString("MMM dd, HH:mm"));
            }
            else if (Kind == "Video")
            {
                string ext = Path.GetExtension(MediaPath);
                if (ext.Length > 1) parts.Add(ext[1..].ToUpperInvariant());
                if (SizeBytes > 0) parts.Add(MainWindow.FormatClipboardSize(SizeBytes));
                if (VideoDuration is { } d && d > TimeSpan.Zero)
                    parts.Add(d.TotalHours >= 1 ? d.ToString(@"hh\:mm\:ss") : d.ToString(@"mm\:ss"));
            }
            return string.Join("  ·  ", parts);
        }
    }

    public string FullTooltip => (Kind is "Video" or "Image") && MediaPath.Length > 0
        ? MediaPath
        : Kind is "Text" or "Link" ? Text : DisplayText;

    public override string ToString() => DisplayText;
}

record PinnedClipSnapshot(
    string Kind, string Text, string MediaPath, string CachePath, string ContentKey, long SizeBytes,
    string ImageName = "", int ImageWidth = 0, int ImageHeight = 0, DateTime ImageCaptured = default, TimeSpan? VideoDuration = null);

    void PollClipboard()
    {
        if (GetClipboardSequenceNumber() != _lastClipboardSequence)
            QueueClipboardCapture();
    }

    void QueueClipboardCapture(bool seed = false)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => QueueClipboardCapture(seed)));
            return;
        }
        if (_clipboardCaptureInProgress)
        {
            _clipboardCapturePending = true;
            _clipboardSeedPending |= seed;
            return;
        }
        _ = CaptureClipboardWithRetryAsync(seed);
    }

    async Task CaptureClipboardWithRetryAsync(bool seed = false)
    {
        if (_clipboardCaptureInProgress) return;
        _clipboardCaptureInProgress = true;
        Exception? lastError = null;
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                uint sequence = GetClipboardSequenceNumber();
                if (!seed && sequence == _lastClipboardSequence) return;
                try
                {
                    IDataObject? data = Clipboard.GetDataObject();
                    if (data == null || data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing"))
                    {
                        _lastClipboardSequence = sequence;
                        return;
                    }

                    if (!data.GetDataPresent(DataFormats.FileDrop) &&
                        (data.GetDataPresent(DataFormats.UnicodeText) || data.GetDataPresent(DataFormats.Text)))
                    {
                        string text = Clipboard.GetText();
                        if (GetClipboardSequenceNumber() != sequence) continue;
                        _lastClipboardSequence = sequence;
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            string kind = IsLink(text) ? "Link" : "Text";
                            AddClip(new ClipItem { Kind = kind, Text = text, ContentKey = kind + ":" + text });
                            if (!seed) ShowBanner("Copied", 3, kind, "📋");
                        }
                        return;
                    }

                    if (data.GetDataPresent(DataFormats.FileDrop))
                    {
                        System.Collections.Specialized.StringCollection files = Clipboard.GetFileDropList();
                        if (GetClipboardSequenceNumber() != sequence) continue;
                        bool copiedVideo = false;
                        bool copiedImage = false;
                        foreach (string path in files.Cast<string>())
                        {
                            string extension = Path.GetExtension(path);
                            if (!VideoExtensions.Contains(extension) && !ImageExtensions.Contains(extension)) continue;
                            try
                            {
                                string fullPath = Path.GetFullPath(path);
                                var info = new FileInfo(fullPath);
                                if (VideoExtensions.Contains(extension))
                                {
                                    string? videoPath = GetExistingVideoPath(fullPath);
                                    if (videoPath == null) continue;
                                    copiedVideo = true;
                                    AddClip(new ClipItem
                                    {
                                        Kind = "Video",
                                        Text = videoPath,
                                        MediaPath = videoPath,
                                        ContentKey = "Video:" + videoPath,
                                        SizeBytes = info.Length
                                    });
                                }
                                else
                                {
                                    if (!info.Exists) continue;
                                    copiedImage = true;
                                    (int width, int height) = ReadClipboardImageDimensions(fullPath);
                                    DateTime captured = info.LastWriteTimeUtc;
                                    AddClip(new ClipItem
                                    {
                                        Kind = "Image",
                                        Text = fullPath,
                                        MediaPath = fullPath,
                                        ImageName = Path.GetFileName(fullPath),
                                        ContentKey = "ImageFile:" + fullPath,
                                        SizeBytes = info.Length,
                                        ImageWidth = width,
                                        ImageHeight = height,
                                        ImageCaptured = captured
                                    });
                                }
                            }
                            catch (Exception ex) { Settings.LogClipboardError("media file metadata read", ex); }
                        }
                        _lastClipboardSequence = sequence;
                        if (!seed && (copiedVideo || copiedImage))
                            ShowBanner("Copied", 3, copiedVideo ? "Video" : "Image", "📋");
                        return;
                    }

                    if (HasClipboardImage(data))
                    {
                        BitmapSource? image = ReadClipboardImage(data);
                        if (image == null) throw new InvalidDataException("The clipboard image format could not be decoded.");
                        if (GetClipboardSequenceNumber() != sequence) continue;
                        byte[] png = EncodeClipboardImage(image);
                        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png));
                        string cachePath = SaveClipboardImage(png);
                        if (GetClipboardSequenceNumber() != sequence)
                        {
                            DeleteClipboardCacheFile(cachePath);
                            continue;
                        }
                        AddClip(new ClipItem
                        {
                            Kind = "Image",
                            Text = "Clipboard image",
                            CachePath = cachePath,
                            ContentKey = "Image:" + key,
                            ImageName = $"Clipboard image {DateTime.Now:yyyy-MM-dd HH-mm-ss}",
                            SizeBytes = png.Length,
                            ImageWidth = image.PixelWidth,
                            ImageHeight = image.PixelHeight,
                            ImageCaptured = DateTime.UtcNow
                        });
                        _lastClipboardSequence = sequence;
                        if (!seed) ShowBanner("Copied", 3, "Image", "📋");
                        return;
                    }

                    _lastClipboardSequence = sequence;
                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < 4) await Task.Delay(60 * (attempt + 1));
                }
            }

            if (lastError != null) Settings.LogClipboardError("read", lastError);
        }
        finally
        {
            _clipboardCaptureInProgress = false;
            if (_clipboardCapturePending)
            {
                bool seedPending = _clipboardSeedPending;
                _clipboardCapturePending = false;
                _clipboardSeedPending = false;
                QueueClipboardCapture(seedPending);
            }
        }
    }

    static bool HasClipboardImage(IDataObject data) =>
        data.GetDataPresent(DataFormats.Bitmap) || data.GetDataPresent(DataFormats.Dib) || data.GetDataPresent("PNG");

    static BitmapSource? ReadClipboardImage(IDataObject data)
    {
        if (data.GetDataPresent("PNG"))
        {
            BitmapSource? png = DecodeClipboardImagePayload(data.GetData("PNG"));
            if (png != null) return png;
        }
        if (data.GetDataPresent(DataFormats.Bitmap))
        {
            BitmapSource? bitmap = DecodeClipboardImagePayload(data.GetData(DataFormats.Bitmap));
            if (bitmap != null) return bitmap;
        }
        if (data.GetDataPresent(DataFormats.Dib))
        {
            BitmapSource? dib = DecodeClipboardDibPayload(data.GetData(DataFormats.Dib));
            if (dib != null) return dib;
        }
        return Clipboard.GetImage();
    }

    static BitmapSource? DecodeClipboardDibPayload(object? payload)
    {
        byte[]? dib = GetClipboardImageBytes(payload);
        if (dib == null || dib.Length < 12) return null;

        try
        {
            uint headerSize = BitConverter.ToUInt32(dib, 0);
            int paletteBytes;
            int externalMaskBytes = 0;
            if (headerSize == 12)
            {
                ushort bitCount = BitConverter.ToUInt16(dib, 10);
                int colors = bitCount <= 8 ? 1 << bitCount : 0;
                paletteBytes = checked(colors * 3);
            }
            else if (headerSize >= 40 && headerSize <= dib.Length)
            {
                ushort bitCount = BitConverter.ToUInt16(dib, 14);
                uint compression = BitConverter.ToUInt32(dib, 16);
                uint usedColors = BitConverter.ToUInt32(dib, 32);
                int colors = usedColors > 0
                    ? checked((int)usedColors)
                    : bitCount <= 8 ? 1 << bitCount : 0;
                paletteBytes = checked(colors * 4);
                if (headerSize == 40 && compression is 3 or 6)
                    externalMaskBytes = compression == 6 ? 16 : 12;
            }
            else return null;

            long pixelOffset = 14L + headerSize + externalMaskBytes + paletteBytes;
            long fileSize = 14L + dib.Length;
            if (pixelOffset > fileSize || fileSize > int.MaxValue) return null;

            byte[] bmp = new byte[(int)fileSize];
            bmp[0] = (byte)'B';
            bmp[1] = (byte)'M';
            BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), (uint)fileSize);
            BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), (uint)pixelOffset);
            dib.CopyTo(bmp, 14);
            return DecodeClipboardImagePayload(bmp);
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or InvalidOperationException)
        {
            return null;
        }
    }

    static BitmapSource? DecodeClipboardImagePayload(object? payload)
    {
        if (payload is BitmapSource source) return source;
        byte[]? bytes = GetClipboardImageBytes(payload);
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    static byte[]? GetClipboardImageBytes(object? payload) => payload switch
    {
        byte[] raw => raw,
        MemoryStream memory => memory.ToArray(),
        Stream stream => CopyClipboardStream(stream),
        _ => null
    };

    static byte[] CopyClipboardStream(Stream source)
    {
        using var copy = new MemoryStream();
        if (source.CanSeek) source.Position = 0;
        source.CopyTo(copy);
        return copy.ToArray();
    }

    static byte[] EncodeClipboardImage(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    static string SaveClipboardImage(byte[] png)
    {
        Directory.CreateDirectory(ClipboardCacheDirectory);
        string path = Path.Combine(ClipboardCacheDirectory, $"image-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, png);
        return path;
    }

    static void DeleteClipboardCacheFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { Settings.LogClipboardError("cache cleanup", ex); }
    }

    void AddClip(ClipItem item)
    {
        if (item.Kind == "Video")
        {
            string? videoPath = GetExistingVideoPath(item.MediaPath);
            if (videoPath == null) return;
            item.MediaPath = videoPath;
            item.Text = videoPath;
            item.ContentKey = "Video:" + videoPath;
        }
        if (item.Kind == "Image" && item.Thumbnail == null)
            item.Thumbnail = item.CachePath.Length > 0 ? LoadClipboardThumbnail(item.CachePath) : null;
        ClipItem? existing = _clips.FirstOrDefault(c => c.Kind == item.Kind && c.ContentKey == item.ContentKey);
        if (existing != null)
        {
            _clips.Remove(existing);
            existing.Pinned |= item.Pinned;
            existing.SizeBytes = item.SizeBytes;
            existing.ImageName = item.ImageName.Length > 0 ? item.ImageName : existing.ImageName;
            existing.ImageWidth = item.ImageWidth > 0 ? item.ImageWidth : existing.ImageWidth;
            existing.ImageHeight = item.ImageHeight > 0 ? item.ImageHeight : existing.ImageHeight;
            existing.ImageCaptured = item.ImageCaptured;
            existing.VideoDuration = item.VideoDuration ?? existing.VideoDuration;
            existing.Thumbnail ??= item.Thumbnail;
            if (item.Kind == "Image" && item.CachePath.Length > 0 && item.CachePath != existing.CachePath)
                DeleteClipboardCacheFile(item.CachePath);
            item = existing;
        }
        _clips.Insert(0, item);
        while (_clips.Count > 60)
        {
            ClipItem? oldest = _clips.LastOrDefault(c => !c.Pinned);
            if (oldest == null) break;
            _clips.Remove(oldest);
            DeleteClipCache(oldest);
        }
        RefreshClips();
        if ((item.Kind is "Image" or "Video") && !item.PreviewLoaded)
            _ = WarmClipMediaAsync(item);
    }

    static void DeleteClipCache(ClipItem item)
    {
        if (item.Kind == "Image") DeleteClipboardCacheFile(item.CachePath);
    }

    void MarkClipboardHandled() => _lastClipboardSequence = GetClipboardSequenceNumber();

    int _clipFilter;

    static bool IsLink(string text)
    {
        string value = text.Trim();
        if (value.Length == 0 || value.Any(char.IsWhiteSpace)) return false;

        bool explicitWebScheme = value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        string candidate = explicitWebScheme ? value : "https://" + value;
        return Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme is "http" or "https") &&
            (explicitWebScheme || uri.Host.Contains('.'));
    }

    static string? GetExistingVideoPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            string fullPath = Path.GetFullPath(path);
            return VideoExtensions.Contains(Path.GetExtension(fullPath)) && File.Exists(fullPath)
                ? fullPath
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    void RefreshClips()
    {
        bool removedPinnedVideo = false;
        foreach (ClipItem item in _clips.Where(c => c.Kind == "Video" && GetExistingVideoPath(c.MediaPath) == null).ToList())
        {
            if (string.Equals(item.MediaPath, _clipVideoSourcePath, StringComparison.OrdinalIgnoreCase))
                StopClipVideoPlayback();
            removedPinnedVideo |= item.Pinned;
            _clips.Remove(item);
        }
        if (removedPinnedVideo) SavePinned();

        var q = ClipSearch.Text.Trim();
        IEnumerable<ClipItem> src = _clipFilter switch
        {
            1 => _clips.Where(c => c.Kind == "Text"),
            2 => _clips.Where(c => c.Kind == "Link"),
            3 => _clips.Where(c => c.Kind == "Image"),
            4 => _clips.Where(c => c.Kind == "Video"),
            _ => _clips
        };
        var list = src.Where(c => q.Length == 0 || c.SearchText.Contains(q, StringComparison.OrdinalIgnoreCase))
                      .OrderByDescending(c => c.Pinned).ToList();
        var sel = ClipList.SelectedItem as ClipItem;
        bool selectionRemoved = sel != null && !list.Contains(sel);
        if (_clipVideoSourcePath != null &&
            (selectionRemoved || sel?.Kind != "Video" ||
             !string.Equals(sel.MediaPath, _clipVideoSourcePath, StringComparison.OrdinalIgnoreCase)))
            StopClipVideoPlayback();

        _suppressClipSelection = true;
        ClipList.ItemsSource = list;
        if (sel != null && list.Contains(sel)) ClipList.SelectedItem = sel;
        _suppressClipSelection = false;
        if (selectionRemoved)
        {
            ClipDetail.Text = "";
            ClipDetail.Visibility = Visibility.Visible;
            ClipImageFrame.Visibility = Visibility.Collapsed;
            ClipVideoFrame.Visibility = Visibility.Collapsed;
            ClipImagePreview.Source = null;
            ClipMeta.Text = "";
        }
        ClipCount.Text = _clips.Count + " items";
        ClipEmptyText.Text = q.Length > 0 ? "No matching clipboard items" : "Clipboard history is empty";
        ClipEmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void SavePinned()
    {
        _st.Pinned = _clips.Where(c => c.Pinned).Select(SerializePinnedClip).ToList();
        _st.Save();
    }

    static string SerializePinnedClip(ClipItem item)
    {
        if (item.Kind is "Text" or "Link") return item.Text;
        var snapshot = new PinnedClipSnapshot(
            item.Kind, item.Text, item.MediaPath, item.CachePath, item.ContentKey, item.SizeBytes,
            item.ImageName, item.ImageWidth, item.ImageHeight, item.ImageCaptured, item.VideoDuration);
        return PinnedClipPrefix + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(snapshot)));
    }

    static ClipItem? RestorePinnedClip(string value)
    {
        if (!value.StartsWith(PinnedClipPrefix, StringComparison.Ordinal))
        {
            string kind = IsLink(value) ? "Link" : "Text";
            return new ClipItem { Kind = kind, Text = value, ContentKey = kind + ":" + value, Pinned = true };
        }
        try
        {
            string json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value[PinnedClipPrefix.Length..]));
            PinnedClipSnapshot? data = System.Text.Json.JsonSerializer.Deserialize<PinnedClipSnapshot>(json);
            if (data == null) return null;
            string storedKind = (data.Kind ?? "").Trim().ToUpperInvariant();
            if (storedKind == "VIDEO")
            {
                string? videoPath = GetExistingVideoPath(data.MediaPath) ?? GetExistingVideoPath(data.Text);
                if (videoPath == null)
                {
                    string legacyText = string.IsNullOrWhiteSpace(data.Text) ? data.MediaPath : data.Text;
                    if (string.IsNullOrWhiteSpace(legacyText)) return null;
                    if (string.Equals(legacyText, data.MediaPath, StringComparison.OrdinalIgnoreCase) &&
                        VideoExtensions.Contains(Path.GetExtension(legacyText)))
                        return null;
                    string textKind = IsLink(legacyText) ? "Link" : "Text";
                    return new ClipItem
                    {
                        Kind = textKind,
                        Text = legacyText,
                        ContentKey = textKind + ":" + legacyText,
                        Pinned = true
                    };
                }
                data = data with
                {
                    Kind = "Video",
                    Text = videoPath,
                    MediaPath = videoPath,
                    ContentKey = "Video:" + videoPath
                };
            }
            else if (storedKind == "IMAGE")
            {
                bool hasCachedImage = !string.IsNullOrWhiteSpace(data.CachePath) && File.Exists(data.CachePath);
                bool hasImageFile = !string.IsNullOrWhiteSpace(data.MediaPath) &&
                    ImageExtensions.Contains(Path.GetExtension(data.MediaPath)) && File.Exists(data.MediaPath);
                if (!hasCachedImage && !hasImageFile)
                {
                    string legacyText = string.IsNullOrWhiteSpace(data.Text) ? data.MediaPath : data.Text;
                    if (string.IsNullOrWhiteSpace(legacyText)) return null;
                    string textKind = IsLink(legacyText) ? "Link" : "Text";
                    return new ClipItem
                    {
                        Kind = textKind,
                        Text = legacyText,
                        ContentKey = textKind + ":" + legacyText,
                        Pinned = true
                    };
                }
                data = data with { Kind = "Image" };
            }
            else if (storedKind is "TEXT" or "LINK")
            {
                string kind = IsLink(data.Text ?? "") ? "Link" : "Text";
                data = data with { Kind = kind };
            }
            else
            {
                string legacyText = data.Text ?? "";
                string textKind = IsLink(legacyText) ? "Link" : "Text";
                return new ClipItem
                {
                    Kind = textKind,
                    Text = legacyText,
                    ContentKey = textKind + ":" + legacyText,
                    Pinned = true
                };
            }
            var item = new ClipItem
            {
                Kind = data.Kind,
                Text = data.Text ?? "",
                MediaPath = data.MediaPath ?? "",
                CachePath = data.CachePath ?? "",
                ContentKey = data.ContentKey ?? "",
                SizeBytes = data.SizeBytes,
                Pinned = true,
                ImageName = data.ImageName ?? "",
                ImageWidth = data.ImageWidth,
                ImageHeight = data.ImageHeight,
                ImageCaptured = data.ImageCaptured == default ? DateTime.UtcNow : data.ImageCaptured,
                VideoDuration = data.VideoDuration
            };
            if (item.Kind == "Image" && string.IsNullOrWhiteSpace(item.ImageName))
                item.ImageName = item.MediaPath.Length > 0
                    ? Path.GetFileName(item.MediaPath)
                    : $"Clipboard image {item.ImageCaptured.ToLocalTime():yyyy-MM-dd HH-mm-ss}";
            if (item.Kind == "Image")
                item.Thumbnail = item.CachePath.Length > 0 ? LoadClipboardThumbnail(item.CachePath) : null;
            return item;
        }
        catch (Exception ex)
        {
            Settings.LogClipboardError("pinned history load", ex);
            return null;
        }
    }

    void ClipSearch_Changed(object sender, TextChangedEventArgs e)
    {
        UpdateClipSearchPlaceholder();
        if (IsLoaded) RefreshClips();
    }

    void ClipSearch_FocusChanged(object sender, KeyboardFocusChangedEventArgs e) => UpdateClipSearchPlaceholder();

    void UpdateClipSearchPlaceholder()
    {
        if (ClipSearchPlaceholder == null || ClipSearch == null) return;
        ClipSearchPlaceholder.Visibility = ClipSearch.Text.Length == 0 && !ClipSearch.IsKeyboardFocused
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    async void Clip_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressClipSelection) return;
        ClipItem? selected = ClipList.SelectedItem as ClipItem;
        if (selected?.Kind != "Video" ||
            !string.Equals(selected.MediaPath, _clipVideoSourcePath, StringComparison.OrdinalIgnoreCase))
            StopClipVideoPlayback();

        ClipDetail.Visibility = Visibility.Visible;
        ClipImageFrame.Visibility = Visibility.Collapsed;
        ClipVideoFrame.Visibility = Visibility.Collapsed;
        if (ClipList.SelectedItem is ClipItem it)
        {
            if (it.Kind == "Image")
            {
                ClipDetail.Visibility = Visibility.Collapsed;
                ClipImageFrame.Visibility = Visibility.Visible;
                ClipImagePreview.Source = LoadClipImageFile(it);
                ClipMeta.Text = "IMAGE";
            }
            else if (it.Kind == "Video")
            {
                ClipDetail.Visibility = Visibility.Collapsed;
                ClipVideoFrame.Visibility = Visibility.Visible;
                bool playerHasSource = ClipVideoPlayer.Source != null &&
                    string.Equals(it.MediaPath, _clipVideoSourcePath, StringComparison.OrdinalIgnoreCase);
                ClipVideoPlayer.Visibility = playerHasSource ? Visibility.Visible : Visibility.Collapsed;
                ClipVideoThumbnail.Source = it.Thumbnail;
                ClipVideoThumbnail.Visibility = !playerHasSource && it.Thumbnail != null ? Visibility.Visible : Visibility.Collapsed;
                ClipVideoFallback.Visibility = !playerHasSource && it.Thumbnail == null ? Visibility.Visible : Visibility.Collapsed;
                ClipVideoExtension.Text = it.BadgeText.Length > 0 ? it.BadgeText : "VIDEO";
                ClipMeta.Text = "VIDEO FILE";
                if (!it.PreviewLoaded)
                    await WarmClipMediaAsync(it);
                if (ClipList.SelectedItem != it) return;
                playerHasSource = ClipVideoPlayer.Source != null &&
                    string.Equals(it.MediaPath, _clipVideoSourcePath, StringComparison.OrdinalIgnoreCase);
                if (!playerHasSource)
                {
                    ClipVideoThumbnail.Source = it.Thumbnail;
                    ClipVideoThumbnail.Visibility = it.Thumbnail != null ? Visibility.Visible : Visibility.Collapsed;
                    ClipVideoFallback.Visibility = it.Thumbnail == null ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            else
            {
                ClipDetail.Text = it.Text;
                int words = it.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                ClipMeta.Text = $"{it.Kind.ToUpperInvariant()}  |  {words} words  |  {it.Text.Length} chars";
            }
        }
        else
        {
            ClipDetail.Text = "";
            ClipMeta.Text = "";
        }
    }

    void ClipVideoPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (ClipList.SelectedItem is not ClipItem { Kind: "Video" } item) return;
        string? path = GetExistingVideoPath(item.MediaPath);
        if (path == null)
        {
            StopClipVideoPlayback();
            ShowBanner("Video unavailable", 4, item.FullTooltip, "▶");
            RefreshClips();
            return;
        }

        if (!string.Equals(path, _clipVideoSourcePath, StringComparison.OrdinalIgnoreCase) ||
            ClipVideoPlayer.Source == null)
        {
            StopClipVideoPlayback();
            _clipVideoSourcePath = path;
            _clipVideoPendingPlay = true;
            ClipVideoPlayer.IsMuted = _clipVideoIsMuted;
            ClipVideoPlayer.Visibility = Visibility.Visible;
            ClipVideoThumbnail.Visibility = Visibility.Collapsed;
            ClipVideoFallback.Visibility = Visibility.Collapsed;
            ClipVideoPlayer.Source = new Uri(path, UriKind.Absolute);
            ClipVideoPlayButton.Content = "Pause";
            return;
        }

        if (_clipVideoPendingPlay)
        {
            _clipVideoPendingPlay = false;
            ClipVideoPlayButton.Content = "Play";
            return;
        }

        if (_clipVideoIsPlaying)
        {
            ClipVideoPlayer.Pause();
            _clipVideoIsPlaying = false;
            _clipVideoTimer?.Stop();
            ClipVideoPlayButton.Content = "Play";
            UpdateClipVideoProgress();
        }
        else
        {
            if (ClipVideoPlayer.NaturalDuration.HasTimeSpan &&
                ClipVideoPlayer.Position >= ClipVideoPlayer.NaturalDuration.TimeSpan)
                ClipVideoPlayer.Position = TimeSpan.Zero;
            ClipVideoPlayer.Play();
            _clipVideoIsPlaying = true;
            StartClipVideoTimer();
            ClipVideoPlayButton.Content = "Pause";
        }
    }

    void ClipVideoRestart_Click(object sender, RoutedEventArgs e)
    {
        if (ClipVideoPlayer.Source == null) return;
        try
        {
            ClipVideoPlayer.Stop();
            ClipVideoPlayer.Position = TimeSpan.Zero;
            _clipVideoPendingPlay = false;
            _clipVideoIsPlaying = false;
            _clipVideoTimer?.Stop();
            ClipVideoPlayButton.Content = "Play";
            UpdateClipVideoProgress();
        }
        catch (Exception ex)
        {
            Settings.LogClipboardError("video restart", ex);
        }
    }

    void ClipVideoMute_Click(object sender, RoutedEventArgs e)
    {
        _clipVideoIsMuted = !_clipVideoIsMuted;
        ClipVideoPlayer.IsMuted = _clipVideoIsMuted;
        ClipVideoMuteButton.Content = _clipVideoIsMuted ? "Unmute" : "Mute";
    }

    void ClipVideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (ClipVideoPlayer.NaturalDuration.HasTimeSpan)
        {
            _updatingClipVideoProgress = true;
            ClipVideoProgress.Maximum = Math.Max(1, ClipVideoPlayer.NaturalDuration.TimeSpan.TotalSeconds);
            _updatingClipVideoProgress = false;
        }
        if (_clipVideoPendingPlay)
        {
            _clipVideoPendingPlay = false;
            ClipVideoPlayer.Play();
            _clipVideoIsPlaying = true;
            StartClipVideoTimer();
            ClipVideoPlayButton.Content = "Pause";
        }
        UpdateClipVideoProgress();
    }

    void ClipVideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        _clipVideoIsPlaying = false;
        _clipVideoTimer?.Stop();
        ClipVideoPlayButton.Content = "Replay";
        UpdateClipVideoProgress();
    }

    void ClipVideoPlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        Exception exception = e.ErrorException ?? new InvalidOperationException("The selected video could not be played.");
        Settings.LogClipboardError("video playback", exception);
        StopClipVideoPlayback();
        ShowBanner("Video playback failed", 4, exception.Message, "▶");
    }

    void StartClipVideoTimer()
    {
        if (_clipVideoTimer == null)
        {
            _clipVideoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _clipVideoTimer.Tick += (_, _) => UpdateClipVideoProgress();
        }
        _clipVideoTimer.Start();
    }

    void UpdateClipVideoProgress()
    {
        if (ClipVideoPlayer.Source == null) return;
        TimeSpan position = ClipVideoPlayer.Position;
        TimeSpan duration = ClipVideoPlayer.NaturalDuration.HasTimeSpan
            ? ClipVideoPlayer.NaturalDuration.TimeSpan
            : TimeSpan.Zero;
        if (!_clipVideoSeeking)
        {
            _updatingClipVideoProgress = true;
            ClipVideoProgress.Value = Math.Clamp(position.TotalSeconds, ClipVideoProgress.Minimum, ClipVideoProgress.Maximum);
            _updatingClipVideoProgress = false;
        }
        ClipVideoTime.Text = $"{FormatClipVideoTime(position)} / {FormatClipVideoTime(duration)}";
    }

    void ClipVideoProgress_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingClipVideoProgress || _clipVideoSeeking || ClipVideoPlayer.Source == null) return;
        try { ClipVideoPlayer.Position = TimeSpan.FromSeconds(ClipVideoProgress.Value); }
        catch (Exception ex) { Settings.LogClipboardError("video seek", ex); }
    }

    void ClipVideoProgress_MouseDown(object sender, MouseButtonEventArgs e) => _clipVideoSeeking = true;

    void ClipVideoProgress_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _clipVideoSeeking = false;
        ClipVideoProgress_Changed(ClipVideoProgress, new RoutedPropertyChangedEventArgs<double>(
            ClipVideoProgress.Value, ClipVideoProgress.Value));
    }

    static string FormatClipVideoTime(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"hh\:mm\:ss") : time.ToString(@"mm\:ss");

    void StopClipVideoPlayback()
    {
        _clipVideoTimer?.Stop();
        _clipVideoPendingPlay = false;
        _clipVideoIsPlaying = false;
        _clipVideoSeeking = false;
        if (ClipVideoPlayer != null)
        {
            try { ClipVideoPlayer.Stop(); }
            catch (Exception ex) { Settings.LogClipboardError("video stop", ex); }
            try { ClipVideoPlayer.Source = null; }
            catch (Exception ex) { Settings.LogClipboardError("video source release", ex); }
            ClipVideoPlayer.Visibility = Visibility.Collapsed;
        }
        _clipVideoSourcePath = null;
        if (ClipVideoPlayButton != null) ClipVideoPlayButton.Content = "Play";
        if (ClipVideoProgress != null)
        {
            _updatingClipVideoProgress = true;
            ClipVideoProgress.Value = 0;
            ClipVideoProgress.Maximum = 1;
            _updatingClipVideoProgress = false;
        }
        if (ClipVideoTime != null) ClipVideoTime.Text = "00:00 / 00:00";
        if (ClipList?.SelectedItem is ClipItem { Kind: "Video" } selected)
        {
            ClipVideoThumbnail.Source = selected.Thumbnail;
            ClipVideoThumbnail.Visibility = selected.Thumbnail != null ? Visibility.Visible : Visibility.Collapsed;
            ClipVideoFallback.Visibility = selected.Thumbnail == null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    static BitmapSource? LoadClipImageFile(ClipItem item) =>
        LoadClipboardImageFile(item.CachePath.Length > 0 ? item.CachePath : item.MediaPath);

    static BitmapImage? LoadClipboardImageFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex)
        {
            Settings.LogClipboardError("image preview read", ex);
            return null;
        }
    }

    static BitmapSource? LoadClipboardThumbnail(string path)
    {
        BitmapSource? shellThumbnail = Native.GetShellThumbnail(path, 192);
        if (shellThumbnail != null) return shellThumbnail;
        try
        {
            if (!File.Exists(path)) return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 192;
            image.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex)
        {
            Settings.LogClipboardError("image thumbnail read", ex);
            return null;
        }
    }

    static (int Width, int Height) ReadClipboardImageDimensions(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            BitmapFrame? frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames.FirstOrDefault();
            return frame == null ? (0, 0) : (frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception ex)
        {
            Settings.LogClipboardError("image metadata read", ex);
            return (0, 0);
        }
    }

    Task WarmClipMediaAsync(ClipItem item)
    {
        if (item.PreviewLoaded) return Task.CompletedTask;
        return item.PreviewLoadTask ??= LoadClipPreviewAsync(item);
    }

    async Task LoadClipPreviewAsync(ClipItem item)
    {
        ImageSource? thumbnail = item.Thumbnail;
        TimeSpan? duration = item.VideoDuration;
        if (item.Kind == "Video")
        {
            var preview = await LoadVideoPreviewAsync(item.MediaPath);
            thumbnail ??= preview.Thumbnail;
            duration ??= preview.Duration;
        }
        else if (item.Kind == "Image" && item.MediaPath.Length > 0)
        {
            thumbnail ??= await Task.Run(() => LoadClipboardThumbnail(item.MediaPath));
        }

        if (!_clips.Contains(item)) return;
        item.Thumbnail = thumbnail;
        item.VideoDuration = duration;
        item.PreviewLoaded = true;
        RefreshClips();
        if (ReferenceEquals(ClipList.SelectedItem, item) && item.Kind == "Video")
        {
            ClipVideoThumbnail.Source = item.Thumbnail;
            ClipVideoFallback.Visibility = item.Thumbnail == null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    static async Task<(ImageSource? Thumbnail, TimeSpan? Duration)> LoadVideoPreviewAsync(string path)
    {
        TimeSpan? duration = null;
        ImageSource? thumbnail = null;
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            try
            {
                var properties = await file.Properties.GetVideoPropertiesAsync();
                duration = properties.Duration;
            }
            catch (Exception ex) { Settings.LogClipboardError("video duration read", ex); }

            try
            {
                using var stream = await file.GetThumbnailAsync(
                    Windows.Storage.FileProperties.ThumbnailMode.VideosView,
                    320,
                    Windows.Storage.FileProperties.ThumbnailOptions.UseCurrentScale);
                if (stream != null && stream.Size > 0 && stream.Size <= int.MaxValue)
                {
                    using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
                    uint loaded = await reader.LoadAsync((uint)stream.Size);
                    if (loaded > 0)
                    {
                        byte[] bytes = new byte[checked((int)loaded)];
                        reader.ReadBytes(bytes);
                        thumbnail = DecodeClipboardImagePayload(bytes);
                    }
                }
            }
            catch (Exception ex) { Settings.LogClipboardError("video thumbnail read", ex); }
        }
        catch (Exception ex) { Settings.LogClipboardError("video preview read", ex); }
        if (thumbnail == null && File.Exists(path))
            thumbnail = await Task.Run(() => Native.GetShellThumbnail(path, 320));
        return (thumbnail, duration);
    }

    static string FormatClipboardSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:0.0} KB";
        return $"{bytes / (1024d * 1024):0.0} MB";
    }

    void ClipFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out var v)) { _clipFilter = v; RefreshClips(); }
    }

    void ClipCopy_Click(object sender, RoutedEventArgs e)
    {
        if (ClipList.SelectedItem is not ClipItem it) return;
        try
        {
            if (it.Kind == "Image")
            {
                if (it.MediaPath.Length > 0)
                {
                    Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { it.MediaPath });
                }
                else
                {
                    BitmapImage? image = LoadClipboardImageFile(it.CachePath);
                    if (image == null) throw new FileNotFoundException("The cached clipboard image is unavailable.", it.CachePath);
                    Clipboard.SetImage(image);
                }
            }
            else if (it.Kind == "Video")
            {
                var files = new System.Collections.Specialized.StringCollection { it.MediaPath };
                Clipboard.SetFileDropList(files);
            }
            else Clipboard.SetText(it.Text);
            MarkClipboardHandled();
            ShowBanner("Copied", 2, "From history", "📋");
        }
        catch (Exception ex)
        {
            Settings.LogClipboardError("write", ex);
            ShowBanner("Clipboard copy failed", 4, ex.Message, "📋");
        }
    }

    void ClipPin_Click(object sender, RoutedEventArgs e)
    {
        if (ClipList.SelectedItem is not ClipItem it) return;
        it.Pinned = !it.Pinned; SavePinned(); RefreshClips();
    }

    void ClipDel_Click(object sender, RoutedEventArgs e)
    {
        if (ClipList.SelectedItem is not ClipItem it) return;
        StopClipVideoPlayback();
        _clips.Remove(it); DeleteClipCache(it); SavePinned(); RefreshClips();
    }

    void ClipClear_Click(object sender, RoutedEventArgs e)
    {
        StopClipVideoPlayback();
        foreach (ClipItem item in _clips.Where(c => !c.Pinned).ToList())
        {
            _clips.Remove(item);
            DeleteClipCache(item);
        }
        SavePinned();
        RefreshClips();
    }

    // =====================================================
    // Notes
    // =====================================================
    readonly ObservableCollection<NoteItem> _notes = new();
    static readonly System.Text.Json.JsonSerializerOptions NotesJsonOptions = new() { WriteIndented = true };
    static string NotesFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch", "notes.json");
    NoteItem? _selectedNote;
    DispatcherTimer? _notesSaveTimer;
    bool _notesInitialized;
    bool _loadingNoteEditor;

    void InitializeNotes()
    {
        bool notesFileExists = File.Exists(NotesFilePath);
        if (notesFileExists)
        {
            try
            {
                List<NoteItem>? stored = System.Text.Json.JsonSerializer.Deserialize<List<NoteItem>>(File.ReadAllText(NotesFilePath));
                if (stored != null)
                    foreach (NoteItem note in stored) _notes.Add(note);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
            {
                Trace.TraceError($"Notes load failed: {ex}");
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(_st.Notes))
            {
                _notes.Add(new NoteItem { Title = "My notes", Body = _st.Notes });
            }
            else
            {
                _notes.Add(new NoteItem
                {
                    Title = "Welcome to MyNotch",
                    Body = "Keep quick thoughts, reminders, and checklists here. Your notes are saved on this PC."
                });
                var today = new NoteItem { Title = "Today", UpdatedAt = DateTime.UtcNow };
                today.Checklist.Add(new NoteChecklistItem { Text = "Review priorities", Done = true });
                today.Checklist.Add(new NoteChecklistItem { Text = "Reply to messages" });
                today.Checklist.Add(new NoteChecklistItem { Text = "Take a short break" });
                today.Checklist.Add(new NoteChecklistItem { Text = "Plan tomorrow" });
                today.Checklist.Add(new NoteChecklistItem { Text = "Clear the desk" });
                _notes.Add(today);
                _notes.Add(new NoteItem { Title = "Ideas", Body = "Tap + to add a note. Pin the ones you want to keep at the top." });
            }
        }

        _notesInitialized = true;
        _notesSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _notesSaveTimer.Tick += (_, _) =>
        {
            _notesSaveTimer.Stop();
            SaveNotesAtomic();
        };
        NotesList.ItemsSource = _notes;
        RefreshNotesList();
        if (!notesFileExists) SaveNotesAtomic();
    }

    void SaveNotesAtomic()
    {
        if (!_notesInitialized) return;
        string? temporaryPath = null;
        try
        {
            string directory = Path.GetDirectoryName(NotesFilePath)!;
            Directory.CreateDirectory(directory);
            temporaryPath = Path.Combine(directory, $"notes.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporaryPath, System.Text.Json.JsonSerializer.Serialize(_notes, NotesJsonOptions));
            if (File.Exists(NotesFilePath)) File.Replace(temporaryPath, NotesFilePath, null);
            else File.Move(temporaryPath, NotesFilePath);
            temporaryPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            Trace.TraceError($"Notes save failed: {ex}");
        }
        finally
        {
            if (temporaryPath != null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceError($"Notes temporary-file cleanup failed: {ex}");
                }
            }
        }
    }

    void FlushNotesSave()
    {
        _notesSaveTimer?.Stop();
        SaveNotesAtomic();
    }

    void ScheduleNotesSave()
    {
        _notesSaveTimer?.Stop();
        _notesSaveTimer?.Start();
    }

    void RefreshNotesList()
    {
        string query = NotesSearchBox.Text.Trim();
        List<NoteItem> visible = _notes
            .Where(note => query.Length == 0 ||
                $"{note.Title} {note.Body} {string.Join(" ", note.Checklist.Select(item => item.Text))}"
                    .Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(note => note.IsPinned)
            .ThenByDescending(note => note.UpdatedAt)
            .ToList();

        NoteItem? selection = _selectedNote;
        NotesList.ItemsSource = visible;
        if (selection != null && visible.Contains(selection)) NotesList.SelectedItem = selection;
        else NotesList.SelectedItem = visible.FirstOrDefault();
        UpdateNotesHeader();
    }

    void UpdateNotesHeader()
    {
        if (_cur != 2) return;
        int count = _notes.Count;
        HeaderTitleSeparator.Text = $" | {count} {(count == 1 ? "note" : "notes")}";
    }

    void NotesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedNote = NotesList.SelectedItem as NoteItem;
        _loadingNoteEditor = true;
        try
        {
            bool hasNote = _selectedNote != null;
            NotesEditorPanel.Visibility = hasNote ? Visibility.Visible : Visibility.Collapsed;
            NotesEmptyState.Visibility = hasNote ? Visibility.Collapsed : Visibility.Visible;
            NotesTitleBox.Text = _selectedNote?.Title ?? "";
            NotesBodyBox.Text = _selectedNote?.Body ?? "";
            NoteChecklistList.ItemsSource = _selectedNote?.Checklist;
            NotesPinButton.Content = _selectedNote?.IsPinned == true ? "Unpin" : "Pin";
            NotesPinButton.IsEnabled = hasNote;
            NotesDeleteButton.IsEnabled = hasNote;
            NotesChecklistAddButton.IsEnabled = hasNote;
        }
        finally { _loadingNoteEditor = false; }
    }

    void NotesSearchToggle_Click(object sender, RoutedEventArgs e)
    {
        bool showSearch = NotesSearchBox.Visibility != Visibility.Visible;
        NotesSearchBox.Visibility = showSearch ? Visibility.Visible : Visibility.Collapsed;
        if (showSearch) NotesSearchBox.Focus();
        else NotesSearchBox.Text = "";
    }

    void NotesSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) RefreshNotesList();
    }

    void NotesNew_Click(object sender, RoutedEventArgs e)
    {
        NotesSearchBox.Text = "";
        var note = new NoteItem { Title = "Untitled note" };
        _notes.Insert(0, note);
        _selectedNote = note;
        RefreshNotesList();
        NotesList.SelectedItem = note;
        SaveNotesAtomic();
        NotesTitleBox.Focus();
        NotesTitleBox.SelectAll();
    }

    void NotesEditor_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loadingNoteEditor || _selectedNote == null) return;
        _selectedNote.Title = NotesTitleBox.Text;
        _selectedNote.Body = NotesBodyBox.Text;
        _selectedNote.UpdatedAt = DateTime.UtcNow;
        ScheduleNotesSave();
    }

    void NotesPin_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote == null) return;
        _selectedNote.IsPinned = !_selectedNote.IsPinned;
        _selectedNote.UpdatedAt = DateTime.UtcNow;
        NotesPinButton.Content = _selectedNote.IsPinned ? "Unpin" : "Pin";
        RefreshNotesList();
        SaveNotesAtomic();
    }

    void NotesDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote == null) return;
        _notes.Remove(_selectedNote);
        _selectedNote = null;
        RefreshNotesList();
        SaveNotesAtomic();
    }

    void NotesChecklistAdd_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote == null) return;
        _selectedNote.Checklist.Add(new NoteChecklistItem { Text = "New item" });
        _selectedNote.UpdatedAt = DateTime.UtcNow;
        ScheduleNotesSave();
    }

    void NotesChecklistDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNote == null || sender is not Button button || button.DataContext is not NoteChecklistItem item) return;
        _selectedNote.Checklist.Remove(item);
        _selectedNote.UpdatedAt = DateTime.UtcNow;
        ScheduleNotesSave();
    }

    void NotesChecklistChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingNoteEditor || _selectedNote == null) return;
        _selectedNote.UpdatedAt = DateTime.UtcNow;
        ScheduleNotesSave();
    }

    void NotesChecklistTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingNoteEditor || _selectedNote == null) return;
        _selectedNote.UpdatedAt = DateTime.UtcNow;
        ScheduleNotesSave();
    }

    // =====================================================
    // File shelf (drop in, drag out)
    // =====================================================
    readonly List<ShelfItem> _shelf = new();
    Point _dragStart;

    void RefreshShelf() => ShelfList.ItemsSource = _shelf.ToList();

    void Notch_DragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (!_open) Expand(true);
            ShowTab(3);
            e.Effects = DragDropEffects.Copy;
        }
        else e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    void Notch_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (var f in files)
                if (!_shelf.Any(x => x.Path == f)) _shelf.Add(new ShelfItem { Path = f });
            RefreshShelf();
        }
        e.Handled = true;
    }

    void Shelf_Down(object sender, MouseButtonEventArgs e) => _dragStart = e.GetPosition(null);

    void Shelf_Move(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(null) - _dragStart;
        if (Math.Abs(d.X) < 8 && Math.Abs(d.Y) < 8) return;
        if (ShelfList.SelectedItem is not ShelfItem it) return;
        _busy = true;
        try { DragDrop.DoDragDrop(ShelfList, new DataObject(DataFormats.FileDrop, new[] { it.Path }), DragDropEffects.Copy | DragDropEffects.Move); }
        finally { _busy = false; }
    }

    void ShelfClear_Click(object sender, RoutedEventArgs e) { _shelf.Clear(); RefreshShelf(); }

    // =====================================================
    // Launcher
    // =====================================================
    void RefreshLaunch() => LaunchList.ItemsSource = _st.Launch.ToList();

    static string NormalizeTarget(string t)
    {
        t = t.Trim().Trim('"');
        if (t.Contains("://") || File.Exists(t) || Directory.Exists(t)) return t;
        if (t.Contains('.') && !t.Contains(' ')) return "https://" + t;
        return t;
    }

    void Launch_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (LaunchList.SelectedItem is not LaunchItem it) return;
        try { Process.Start(new ProcessStartInfo(NormalizeTarget(it.Target)) { UseShellExecute = true }); }
        catch { ShowBanner("Could not open " + it.Name, 3); }
        LaunchList.SelectedIndex = -1;
    }

    void LaunchAdd_Click(object sender, RoutedEventArgs e)
    {
        var n = LaunchName.Text.Trim();
        var t = LaunchTarget.Text.Trim();
        if (n.Length == 0 || t.Length == 0) return;
        _st.Launch.Add(new LaunchItem { Name = n, Target = t });
        _st.Save();
        LaunchName.Clear(); LaunchTarget.Clear();
        RefreshLaunch();
    }

    void LaunchRemove_Click(object sender, RoutedEventArgs e)
    {
        var n = LaunchName.Text.Trim();
        _st.Launch.RemoveAll(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase));
        _st.Save(); RefreshLaunch();
    }

    // =====================================================
    // Downloads (approximate: shows files still being written)
    // =====================================================
    string _dl = "";

    void ScanDownloads()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (!Directory.Exists(dir)) return;
            var exts = new[] { ".crdownload", ".part", ".download", ".opdownload", ".tmp" };
            var active = new DirectoryInfo(dir).EnumerateFiles()
                .Where(f => exts.Contains(f.Extension.ToLowerInvariant()) && DateTime.Now - f.LastWriteTime < TimeSpan.FromSeconds(10))
                .ToList();
            if (active.Count == 0)
            {
                _dl = "";
                DownloadsText.Text = "No active downloads";
            }
            else
            {
                var f = active[0];
                string size = $"{f.Length / 1048576.0:F1} MB";
                _dl = size;
                DownloadsText.Text = string.Join("\n", active.Select(a => Path.GetFileNameWithoutExtension(a.Name) + "  " + $"{a.Length / 1048576.0:F1} MB"));
            }
        }
        catch { }
    }

    // =====================================================
    // Timer / Pomodoro
    // =====================================================
    // Single source of truth for the Focus timer. The Focus timer card and the top Notch pill
    // both read these fields through the helpers below, so they can never drift apart.
    bool _timerRunning;
    bool _timerPaused;
    DateTime _timerEnd;
    TimeSpan _timerRemaining; // frozen remaining time while paused (authoritative when _timerPaused)
    int _pomo; // 0 none, 1 focus, 2 break

    string TimerModeName => _pomo == 2 ? "Break" : _pomo == 1 ? "Focus" : "Timer";

    // Remaining time from the one state: frozen value while paused, wall-clock delta while running.
    TimeSpan TimerRemainingNow
    {
        get
        {
            if (_timerPaused) return _timerRemaining < TimeSpan.Zero ? TimeSpan.Zero : _timerRemaining;
            var r = _timerEnd - DateTime.Now;
            return r < TimeSpan.Zero ? TimeSpan.Zero : r;
        }
    }

    string FormatRemaining()
    {
        var r = TimerRemainingNow;
        return $"{(int)r.TotalMinutes:00}:{r.Seconds:00}";
    }

    string TimerStatusLabel
    {
        get
        {
            if (!_timerRunning) return "Idle";
            if (_timerPaused) return _pomo == 2 ? "Break paused" : _pomo == 1 ? "Focus paused" : "Paused";
            if (_pomo == 1) return "Focus";
            if (_pomo == 2) return "Break";
            return "Running";
        }
    }

    void UpdateTimerStatus()
    {
        if (TimerStatusText == null || TimerStatusBadge == null || TimerStatusDot == null || TimerPauseBtn == null) return;
        string text = TimerStatusLabel;
        Brush dot, badge;
        if (!_timerRunning)
        {
            dot = Br("#6B6E7A"); badge = Br("#15161B");
        }
        else if (_timerPaused)
        {
            dot = Br("#F5C36B"); badge = Br("#1F1B12");
        }
        else if (_pomo == 1)
        {
            dot = Br("#7CCBFF"); badge = Br("#12202E");
        }
        else if (_pomo == 2)
        {
            dot = Br("#6EE7A8"); badge = Br("#12231A");
        }
        else
        {
            dot = Br("#FFFFFF"); badge = Br("#1A1B22");
        }
        TimerStatusText.Text = text;
        TimerStatusDot.Fill = dot;
        TimerStatusBadge.Background = badge;
        TimerStatusText.Foreground = _timerRunning && !_timerPaused ? Br("#E6E7EE") : Br("#A3A5B1");
        TimerPauseBtn.Content = _timerPaused ? "Resume" : "Pause";
        TimerPauseBtn.IsEnabled = _timerRunning;
    }

    // Pushes the canonical timer state to the card text and to the collapsed Notch pill.
    void SyncTimerUi()
    {
        TimerText.Text = _timerRunning ? FormatRemaining() : "--:--";
        UpdateTimerStatus();
        RefreshCollapsed();
    }

    void StartTimerFrom(TimeSpan duration, int pomo, bool announce = false)
    {
        _pomo = pomo; _timerPaused = false; _timerRunning = true;
        _timerRemaining = duration;
        _timerEnd = DateTime.Now.Add(duration);
        SyncTimerUi();
        if (announce) ShowBanner("Focus", 4, $"{duration.TotalMinutes:0} minutes", "⏱");
    }

    void TimerStart_Click(object sender, RoutedEventArgs e)
    {
        if (!double.TryParse(TimerMin.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) || m <= 0) return;
        StartTimerFrom(TimeSpan.FromMinutes(m), 0);
    }

    void TimerPomo_Click(object sender, RoutedEventArgs e) => StartTimerFrom(TimeSpan.FromMinutes(25), 1, announce: true);

    void TimerPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: { } tag } && double.TryParse(tag.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && m > 0)
        {
            TimerMin.Text = m.ToString("0.##", CultureInfo.InvariantCulture);
        }
    }

    void TimerPause_Click(object sender, RoutedEventArgs e)
    {
        if (!_timerRunning) return;
        if (_timerPaused)
        {
            // Resume from the exact frozen remaining time (no wall-clock jump).
            _timerEnd = DateTime.Now + _timerRemaining;
            _timerPaused = false;
        }
        else
        {
            _timerRemaining = TimerRemainingNow;
            _timerPaused = true;
        }
        SyncTimerUi();
    }

    void TimerStop_Click(object sender, RoutedEventArgs e) => ResetTimerState();

    void TimerReset_Click(object sender, RoutedEventArgs e) => ResetTimerState();

    // Stop and Reset share one path so the Notch pill never keeps a stale countdown.
    void ResetTimerState()
    {
        _timerRunning = false; _timerPaused = false; _pomo = 0;
        _timerRemaining = TimeSpan.Zero;
        _timerEnd = DateTime.MinValue;
        SyncTimerUi();
    }

    void TimerTick()
    {
        if (!_timerRunning) return;
        if (_timerPaused)
        {
            // Frozen: both card and pill keep showing the paused remaining time.
            TimerText.Text = FormatRemaining();
            RefreshCollapsed();
            return;
        }
        TimerText.Text = FormatRemaining();
        if (DateTime.Now < _timerEnd) { RefreshCollapsed(); return; }
        if (_pomo == 1)
        {
            _pomo = 2; _timerRemaining = TimeSpan.FromMinutes(5); _timerEnd = DateTime.Now.AddMinutes(5);
            ShowBanner("Focus done", 12, "Break for 5 minutes", "⏱");
        }
        else if (_pomo == 2)
        {
            _pomo = 1; _timerRemaining = TimeSpan.FromMinutes(25); _timerEnd = DateTime.Now.AddMinutes(25);
            ShowBanner("Break over", 12, "Back to focus", "⏱");
        }
        else
        {
            _timerRunning = false; _timerRemaining = TimeSpan.Zero; _timerEnd = DateTime.MinValue;
            ShowBanner("Timer finished", 12, "", "⏱");
        }
        SyncTimerUi();
    }

    // =====================================================
    // Reminders and events
    // =====================================================
    static readonly System.Text.Json.JsonSerializerOptions RemindersJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    static readonly string RemindersFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch", "reminders.json");
    bool _remindersLoaded;
    readonly ObservableCollection<ReminderRow> _reminderRows = new();
    readonly Dictionary<EventItem, ReminderRow> _reminderRowByItem = new();

    void InitializeReminders()
    {
        if (_remindersLoaded) return;
        _remindersLoaded = true;
        EventList.ItemsSource = _reminderRows;
        SyncReminderFilesOnStartup();
        RefreshEvents();
        UpdateReminderButtonStates();
    }

    // Startup only: reads reminders.json and settings.json from disk, merges them so nothing saved
    // by the previous session is lost (or reverted to an older in-memory copy), and writes both
    // files back atomically when they disagree or are missing.
    void SyncReminderFilesOnStartup()
    {
        List<EventItem>? stored = ReadRemindersFile(out bool fileExists);
        int storedCount = stored?.Count ?? 0;
        if (fileExists && stored != null)
        {
            // reminders.json is the authoritative list once it exists: take it as-is so edits
            // made outside the app (or by a newer build) are never reverted by a stale settings.json.
            var merged = new List<EventItem>();
            HashSet<(string, DateTime, bool)> seen = new();
            foreach (EventItem item in stored)
            {
                if (string.IsNullOrWhiteSpace(item.Text)) continue;
                if (!seen.Add((item.Text, item.When, item.Done))) continue;
                merged.Add(item);
            }
            foreach (EventItem item in _st.Events)
            {
                if (string.IsNullOrWhiteSpace(item.Text)) continue;
                if (!seen.Add((item.Text, item.When, item.Done))) continue;
                merged.Add(item);
            }
            _st.Events = merged;
        }

        bool dirty = stored != null && storedCount != _st.Events.Count;
        bool changedByMerge = fileExists && stored != null && _st.Events.Count > storedCount;
        if (fileExists || _st.Events.Count > 0)
        {
            if (dirty || changedByMerge || !fileExists) SaveRemindersAtomic();
        }
        else
        {
            SaveRemindersAtomic();
        }
    }

    List<EventItem>? ReadRemindersFile(out bool fileExists)
    {
        fileExists = File.Exists(RemindersFilePath);
        if (!fileExists) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<EventItem>>(File.ReadAllText(RemindersFilePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            Trace.TraceError($"Reminders load failed: {ex}");
            return null;
        }
    }

    // Writes reminders.json atomically (temp file + replace) and mirrors the list into
    // settings.json. Returns false when the write failed so callers can show an error and
    // roll back their in-memory change instead of pretending the reminder was saved.
    bool SaveRemindersAtomic()
    {
        string? temporaryPath = null;
        bool saved = false;
        try
        {
            string directory = Path.GetDirectoryName(RemindersFilePath)!;
            Directory.CreateDirectory(directory);
            var snapshot = _st.Events.Select(item => item.ToLocalStorage()).ToList();
            temporaryPath = Path.Combine(directory, $"reminders.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporaryPath, System.Text.Json.JsonSerializer.Serialize(snapshot, RemindersJsonOptions));
            try
            {
                if (File.Exists(RemindersFilePath)) File.Replace(temporaryPath, RemindersFilePath, null);
                else File.Move(temporaryPath, RemindersFilePath);
            }
            catch (IOException)
            {
                // Brief retry when a reader (antivirus, indexer) holds reminders.json open.
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    Thread.Sleep(60 + attempt * 40);
                    try
                    {
                        if (File.Exists(RemindersFilePath)) File.Replace(temporaryPath, RemindersFilePath, null);
                        else File.Move(temporaryPath, RemindersFilePath);
                        break;
                    }
                    catch (IOException) when (attempt < 4) { }
                    catch (UnauthorizedAccessException) when (attempt < 4) { }
                }
            }
            temporaryPath = null;
            saved = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            Trace.TraceError($"Reminders save failed: {ex}");
            Settings.LogStartupError("reminders save", ex);
        }
        finally
        {
            if (temporaryPath != null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceError($"Reminders temporary-file cleanup failed: {ex}");
                }
            }
        }
        // Mirror the list into settings.json too, so settings.json never keeps an older copy
        // that would otherwise be merged back on the next start.
        if (saved) _st.Save();
        return saved;
    }

    void RefreshEvents(bool reloadFromDisk = false)
    {
        // Re-read the latest persisted reminders/settings so a refresh after startup, tab switch,
        // reboot or an external edit never shows stale in-memory values.
        if (reloadFromDisk && _remindersLoaded)
        {
            List<EventItem>? stored = ReadRemindersFile(out _);
            if (stored != null)
            {
                var merged = new List<EventItem>();
                HashSet<(string, DateTime, bool)> seen = new();
                foreach (EventItem item in stored)
                {
                    if (string.IsNullOrWhiteSpace(item.Text)) continue;
                    if (!seen.Add((item.Text, item.When, item.Done))) continue;
                    merged.Add(item);
                }
                foreach (EventItem item in _st.Events)
                {
                    if (string.IsNullOrWhiteSpace(item.Text)) continue;
                    if (!seen.Add((item.Text, item.When, item.Done))) continue;
                    merged.Add(item);
                }
                if (merged.Count != _st.Events.Count || !merged.SequenceEqual(_st.Events))
                    _st.Events = merged;
            }
        }

        DateTime now = DateTime.Now;
        var upcoming = _st.Events.Where(x => !x.Done && x.EffectiveWhen >= now)
            .OrderBy(x => x.EffectiveWhen).ToList();
        var done = _st.Events.Where(x => x.Done)
            .OrderByDescending(x => x.EffectiveWhen).ToList();
        var ordered = upcoming.Concat(done).ToList();

        _reminderRowByItem.Clear();
        foreach (EventItem item in ordered)
        {
            ReminderRow row = _reminderRows.FirstOrDefault(r => ReferenceEquals(r.Item, item)) ?? new ReminderRow(item);
            _reminderRowByItem[item] = row;
        }
        // Keep existing row instances so selection survives a refresh.
        var desired = ordered.Select(i => _reminderRowByItem[i]).ToList();
        if (!desired.SequenceEqual(_reminderRows))
        {
            _reminderRows.Clear();
            foreach (ReminderRow row in desired) _reminderRows.Add(row);
        }

        if (ReminderEmptyText != null)
            ReminderEmptyText.Visibility = ordered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (ReminderCountText != null)
            ReminderCountText.Text = upcoming.Count == 0 ? "" : $"{upcoming.Count} upcoming";
        if (ReminderSummaryText != null)
            ReminderSummaryText.Text = ordered.Count == 0 ? "" : (done.Count == 0
                ? $"{upcoming.Count} upcoming"
                : $"{upcoming.Count} upcoming · {done.Count} done");
        UpdateReminderButtonStates();

        // Home preview (below the WEATHER card): the first 2 upcoming items only, so the panel
        // never clips at the bottom. Personal unfinished reminders take priority; otherwise fall
        // back to the first 2 upcoming holidays.
        var upcomingPreview = upcoming.Take(UpcomingHomePreviewCount).ToList();
        var holidayPreview = upcomingPreview.Count < UpcomingHomePreviewCount
            ? GetNextHolidays(UpcomingHomePreviewCount - upcomingPreview.Count)
            : new List<HolidayItem>();
        var lines = new List<string>();
        foreach (EventItem item in upcomingPreview)
            lines.Add($"Next: {item.Text}, {item.EffectiveWhen:ddd HH:mm}");
        foreach (HolidayItem holiday in holidayPreview)
        {
            int days = (holiday.Date.Date - DateTime.Today).Days;
            string countdown = days switch
            {
                0 => "Today",
                1 => "Tomorrow",
                _ => $"in {days}d"
            };
            lines.Add($"{holiday.Name} · {holiday.Date:dd/MM/yyyy} ({countdown})");
        }
        NextText.Text = lines.Count == 0 ? "No upcoming events" : string.Join("\n", lines);
    }

    // Add is enabled whenever the box has a non-empty title and the minutes field is a positive
    // number (or a future date/time), independent of which list row is selected.
    void UpdateReminderButtonStates()
    {
        if (ReminderAddBtn != null)
            ReminderAddBtn.IsEnabled = HasValidReminderInput();
    }

    bool HasValidReminderInput()
    {
        if (EventText == null || EventWhen == null) return false;
        bool hasText = EventText.Text
            .Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None)
            .Any(line => line.Trim().Length > 0);
        if (!hasText) return false;
        string w = EventWhen.Text.Trim();
        if (w.Length == 0) return false;
        if (double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out double mins))
            return !double.IsNaN(mins) && !double.IsInfinity(mins) && mins > 0 && mins <= 60 * 24 * 30;
        return DateTime.TryParse(w, out DateTime when) && when > DateTime.Now;
    }

    EventItem? ReminderSelectedEvent()
    {
        if (EventList.SelectedItem is ReminderRow row) return row.Item;
        if (EventList.SelectedItem is EventItem item) return item;
        return null;
    }



    void RefreshReminderCountdowns()
    {
        if (_reminderRows.Count == 0) return;
        foreach (ReminderRow row in _reminderRows) row.Refresh();
    }

    void EventList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateReminderButtonStates();

    void EventComplete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ReminderRow row }) return;
        EventItem item = row.Item;
        if (item.Done)
        {
            // Restore a completed reminder only if it still has time left; otherwise schedule it again.
            DateTime previousWhen = item.When;
            if (item.EffectiveWhen <= DateTime.Now) item.When = DateTime.Now.AddMinutes(Math.Clamp(_lastAddMinutes ?? 15, 1, 43200));
            item.Done = false;
            if (!SaveRemindersAtomic())
            {
                item.Done = true;
                item.When = previousWhen;
                RefreshEvents();
                SetEventStatus("Could not save reminders.json — the reminder was not restored.", error: true);
                return;
            }
            RefreshEvents();
            SetEventStatus($"Restored \"{item.Text}\" for {item.EffectiveWhen:HH:mm}.");
            return;
        }
        item.Done = true;
        if (!SaveRemindersAtomic())
        {
            item.Done = false;
            RefreshEvents();
            SetEventStatus("Could not save reminders.json — the reminder was not completed.", error: true);
            return;
        }
        RefreshEvents();
        SetEventStatus($"Completed \"{item.Text}\".");
    }

    void EventRowDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ReminderRow row }) return;
        int index = _st.Events.IndexOf(row.Item);
        _st.Events.Remove(row.Item);
        if (!SaveRemindersAtomic())
        {
            if (index >= 0) _st.Events.Insert(Math.Min(index, _st.Events.Count), row.Item);
            RefreshEvents();
            SetEventStatus("Could not save reminders.json — the reminder was not deleted.", error: true);
            return;
        }
        RefreshEvents();
        SetEventStatus($"Deleted \"{row.Text}\".");
    }

    // Home tab shows only the first 2 upcoming items (personal reminders or holidays), so
    // items further down the calendar never appear or clip below the WEATHER card.
    const int UpcomingHomePreviewCount = 2;

    string? GetNextHolidayText() => FormatHolidays(GetNextHolidays(UpcomingHomePreviewCount));

    List<HolidayItem> GetNextHolidays(int count)
    {
        if (count <= 0) return new List<HolidayItem>();
        return _holidays
            .Where(x => x.Date.Date >= DateTime.Today)
            .OrderBy(x => x.Date)
            .Take(count)
            .ToList();
    }

    string? FormatHolidays(IReadOnlyList<HolidayItem> holidays)
    {
        if (holidays.Count == 0) return null;
        return string.Join("\n", holidays.Select(holiday =>
        {
            int days = (holiday.Date.Date - DateTime.Today).Days;
            string countdown = days switch
            {
                0 => "Today",
                1 => "Tomorrow",
                _ => $"in {days}d"
            };
            return $"{holiday.Name} · {holiday.Date:dd/MM/yyyy} ({countdown})";
        }));
    }

    static readonly SolidColorBrush CachedOkBrush = CreateFrozenBrush(0x8F, 0xD6, 0xA8);
    static readonly SolidColorBrush CachedErrorBrush = CreateFrozenBrush(0xF5, 0xA3, 0xA3);

    static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    void UpdatePlaceholderVisibility()
    {
        if (EventTextHint != null && EventText != null)
            EventTextHint.Visibility = EventText.Text.Length == 0 && !EventText.IsKeyboardFocused ? Visibility.Visible : Visibility.Collapsed;
    }

    void EventWhen_TextChanged(object sender, TextChangedEventArgs e)
    {
        _lastAddMinutes = null;
        UpdateReminderButtonStates();
    }

    void EventText_Changed(object sender, TextChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(EventText.Text)) _lastQuickTitle = null;
        UpdatePlaceholderVisibility();
        UpdateReminderButtonStates();
    }
    void EventText_FocusChanged(object sender, KeyboardFocusChangedEventArgs e) => UpdatePlaceholderVisibility();

    void EventText_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || (Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;
        e.Handled = true;
        // One Enter adds the single reminder; multi-line notes are added in one batch by Add
        // (Ctrl+Enter, or the Add button) so ";" lists can use Enter for a new line.
        EventAdd_ClickCore(multiLine: false);
    }

    // Status text for the reminder box. Success messages clear after a few seconds so the card
    // does not keep a stale "Added …"/"Restored …" line forever; errors stay until the next action.
    DateTime _eventStatusClearUtc = DateTime.MaxValue;

    void SetEventStatus(string message, bool error = false)
    {
        if (EventStatusText == null) return;
        EventStatusText.Text = message;
        EventStatusText.Foreground = error ? CachedErrorBrush : CachedOkBrush;
        _eventStatusClearUtc = error || string.IsNullOrEmpty(message)
            ? DateTime.MaxValue
            : DateTime.UtcNow.AddSeconds(8);
    }

    void ExpireEventStatusIfDue()
    {
        if (EventStatusText == null || EventStatusText.Text.Length == 0) return;
        if (DateTime.UtcNow < _eventStatusClearUtc) return;
        EventStatusText.Text = "";
        _eventStatusClearUtc = DateTime.MaxValue;
    }

    bool AddEventFromInputs(string text, DateTime when, double minutes, bool clearInput = true)
    {
        when = DateTime.SpecifyKind(when, DateTimeKind.Local);
        EventItem? duplicate = _st.Events.FirstOrDefault(x => !x.Done
            && string.Equals(x.Text.Trim(), text, StringComparison.OrdinalIgnoreCase)
            && Math.Abs((x.EffectiveWhen - when).TotalSeconds) <= 45);
        if (duplicate != null)
        {
            DateTime previousWhen = duplicate.When;
            duplicate.When = when;
            if (!SaveRemindersAtomic())
            {
                duplicate.When = previousWhen;
                RefreshEvents();
                SetEventStatus("Could not save reminders.json — the reminder was not updated.", error: true);
                return false;
            }
            if (clearInput) EventText.Clear();
            RefreshEvents();
            SetEventStatus($"\"{text}\" is already set for {when:HH:mm}. Time updated to {minutes:0.##} min from now.");
            return true;
        }

        var item = new EventItem { Text = text, When = when };
        _st.Events.Add(item);
        if (!SaveRemindersAtomic())
        {
            _st.Events.Remove(item);
            RefreshEvents();
            SetEventStatus("Could not save reminders.json — the reminder was not added.", error: true);
            return false;
        }
        if (clearInput) EventText.Clear();
        RefreshEvents();
        SetEventStatus($"Added \"{text}\" for {when:HH:mm}.");
        return true;
    }

    double? _lastAddMinutes;

    void EventAdd_Click(object sender, RoutedEventArgs e) => EventAdd_ClickCore(multiLine: true);

    bool EventAdd_ClickCore(bool multiLine)
    {
        // A multi-line note adds one reminder per line (blank lines are skipped).
        string raw = EventText.Text;
        string[] lines = raw
            .Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();
        if (lines.Length == 0)
        {
            SetEventStatus("Type a reminder in the box or enter a reminder title first.", error: true);
            EventText.Focus();
            return false;
        }
        if (!multiLine && (raw.Contains('\n') || raw.Contains('\r')))
        {
            // Enter with several lines pending: the first line is added as its own reminder so
            // ";" lists can keep new lines, and the rest stays in the box.
            lines = new[] { lines[0] };
        }
        var w = EventWhen.Text.Trim();
        DateTime when;
        double mins;
        if (double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out mins))
        {
            if (double.IsNaN(mins) || double.IsInfinity(mins) || mins <= 0 || mins > 60 * 24 * 30)
            {
                SetEventStatus("Minutes must be between 1 and 43200 (30 days).", error: true);
                EventWhen.Focus();
                EventWhen.SelectAll();
                return false;
            }
            when = DateTime.Now.AddMinutes(mins);
        }
        else if (!DateTime.TryParse(w, out when))
        {
            SetEventStatus("Use minutes (15) or a date and time (2026-12-25 09:00).", error: true);
            EventWhen.Focus();
            EventWhen.SelectAll();
            return false;
        }
        else
        {
            mins = Math.Max(0, (when - DateTime.Now).TotalMinutes);
        }

        _lastAddMinutes = mins;
        if (lines.Length == 1)
        {
            if (AddEventFromInputs(lines[0], when, mins, clearInput: multiLine))
            {
                if (!multiLine && (raw.Contains('\n') || raw.Contains('\r')))
                {
                    // Enter only committed the first line; keep the rest of the note in the box.
                    string rest = string.Join("\n", raw.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None)
                        .Skip(1));
                    EventText.Text = rest.Trim();
                    EventText.CaretIndex = EventText.Text.Length;
                    SetEventStatus($"Added \"{lines[0]}\" for {when:HH:mm}. {EventText.Text.Length} char(s) left in the box.");
                }
                else if (multiLine)
                {
                    // Reset the box cleanly after a successful Add.
                    EventText.Text = "";
                }
            }
            UpdateReminderButtonStates();
            return true;
        }
        else
        {
            DateTime baseWhen = when;
            bool allSaved = true;
            foreach (string line in lines)
            {
                if (!AddEventFromInputs(line, baseWhen, mins, clearInput: false)) { allSaved = false; break; }
                baseWhen = baseWhen.AddMilliseconds(1);
            }
            if (allSaved) EventText.Clear();
            RefreshEvents();
            UpdateReminderButtonStates();
            if (allSaved) SetEventStatus($"Added {lines.Length} reminders for {when:HH:mm}.");
        }
        return true;
    }

    void EventQuick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: { } tag } ||
            !double.TryParse(tag.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mins) || mins <= 0) return;
        string text = EventText.Text.Trim();
        if (text.Length == 0 && _lastQuickTitle is string prevTitle) text = prevTitle;
        if (text.Length == 0) text = $"Reminder in {mins:0} minutes";
        EventWhen.Text = mins.ToString("0.##", CultureInfo.InvariantCulture);
        _lastAddMinutes = mins;
        _lastQuickTitle = text;
        AddEventFromInputs(text, DateTime.Now.AddMinutes(mins), mins);
        UpdateReminderButtonStates();
    }

    string? _lastQuickTitle;

    void CheckEvents()
    {
        bool changed = false;
        foreach (var x in _st.Events.Where(v => !v.Done && v.EffectiveWhen <= DateTime.Now).ToList())
        {
            x.Done = true; changed = true;
            ShowBanner("Reminder", 20, $"{x.Text} · {x.EffectiveWhen:HH:mm}", "⏰");
        }
        if (changed) { SaveRemindersAtomic(); RefreshEvents(); }
        else RefreshReminderCountdowns();
        ExpireEventStatusIfDue();
        _ = EnsureHolidaysLoaded();
        CheckHolidayAlert();
    }

    async Task EnsureHolidaysLoaded()
    {
        int year = DateTime.Now.Year;
        if (_holidayFallbackYear != year)
        {
            _holidayFallbackYear = year;
            _holidayFallbackLoaded = false;
            _liveHolidaysLoaded = false;
            _holidayRetryCount = 0;
            _nextHolidayRetryUtc = DateTime.MinValue;
        }

        if (!_holidayFallbackLoaded)
        {
            var builtIn = GetBuiltInHolidays(year);
            _holidayFallbackLoaded = true;
            if (builtIn.Count > 0)
                ApplyHolidayList(builtIn);
        }

        if (_liveHolidaysLoaded || _holidaysLoading || DateTime.UtcNow < _nextHolidayRetryUtc) return;
        _holidaysLoading = true;

        try
        {
            var liveHolidays = new List<HolidayItem>();
            bool allYearsHaveData = true;
            foreach (int holidayYear in new[] { year, year + 1 })
            {
                try
                {
                    string json = await Http.GetStringAsync(
                        $"https://date.nager.at/api/v3/PublicHolidays/{holidayYear}/LK");
                    using JsonDocument document = JsonDocument.Parse(json);
                    if (document.RootElement.ValueKind != JsonValueKind.Array)
                        throw new JsonException($"Holiday response for {holidayYear} was not an array.");

                    int yearHolidayCount = liveHolidays.Count;
                    foreach (JsonElement holiday in document.RootElement.EnumerateArray())
                    {
                        if (!holiday.TryGetProperty("date", out JsonElement dateElement)) continue;
                        string? dateText = dateElement.GetString();
                        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out DateTime date)) continue;

                        string name = "";
                        if (holiday.TryGetProperty("localName", out JsonElement localName))
                            name = localName.GetString() ?? "";
                        if (string.IsNullOrWhiteSpace(name)
                            && holiday.TryGetProperty("name", out JsonElement englishName))
                            name = englishName.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(name))
                            liveHolidays.Add(new HolidayItem(date.Date, name.Trim()));
                    }

                    if (liveHolidays.Count == yearHolidayCount)
                        allYearsHaveData = false;
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or
                                            TaskCanceledException or InvalidOperationException or IOException)
                {
                    // One year failing should not discard the other year or the built-in calendar.
                    allYearsHaveData = false;
                    ScheduleHolidayRetry($"Live holiday loading failed for {holidayYear}.", ex);
                }
            }

            var merged = liveHolidays.Concat(GetBuiltInHolidays(year)).ToList();
            if (merged.Count > 0)
                ApplyHolidayList(merged);

            if (allYearsHaveData)
            {
                _liveHolidaysLoaded = true;
                _holidayRetryCount = 0;
                _nextHolidayRetryUtc = DateTime.MinValue;
            }
            else if (liveHolidays.Count == 0)
            {
                ScheduleHolidayRetry($"Holiday data is not yet available for both {year} and {year + 1}.");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or
                                    TaskCanceledException or InvalidOperationException or IOException)
        {
            ScheduleHolidayRetry("Live holiday loading failed.", ex);
            var fallback = GetBuiltInHolidays(year);
            if (_holidays.Count == 0 && fallback.Count > 0) ApplyHolidayList(fallback);
        }
        finally
        {
            _holidaysLoading = false;
            RefreshEvents();
            CheckHolidayAlert();
        }
    }

    void ScheduleHolidayRetry(string message, Exception? exception = null)
    {
        _holidayRetryCount = Math.Min(_holidayRetryCount + 1, 10);
        int delayMinutes = Math.Min(360, 1 << (_holidayRetryCount - 1));
        _nextHolidayRetryUtc = DateTime.UtcNow.AddMinutes(delayMinutes);
        if (exception == null)
            Trace.TraceWarning($"{message} Retrying in {delayMinutes} minutes.");
        else
            Trace.TraceWarning($"{message} Retrying in {delayMinutes} minutes. {exception}");
    }

    void ApplyHolidayList(IEnumerable<HolidayItem> holidays)
    {
        var incoming = holidays
            .Where(x => x.Date.Date >= DateTime.Today && !string.IsNullOrWhiteSpace(x.Name))
            .GroupBy(x => x.Date.Date)
            .Select(group => group.First())
            .OrderBy(x => x.Date)
            .ToList();
        // Never let a partial/empty answer wipe out a working calendar.
        if (incoming.Count == 0 && _holidays.Count > 0)
        {
            RefreshEvents();
            return;
        }
        if (incoming.Count == 0)
        {
            var builtIn = GetBuiltInHolidays(DateTime.Now.Year);
            if (builtIn.Count > 0)
            {
                _holidays.Clear();
                _holidays.AddRange(builtIn.Where(x => x.Date.Date >= DateTime.Today).OrderBy(x => x.Date));
            }
        }
        else
        {
            _holidays.Clear();
            _holidays.AddRange(incoming);
        }
        RefreshEvents();
    }

    static List<HolidayItem> GetBuiltInHolidays(int year)
    {
        var holidays = new List<HolidayItem>();
        foreach (int holidayYear in new[] { year, year + 1 })
        {
            holidays.AddRange(new[]
            {
                new HolidayItem(new DateTime(holidayYear, 1, 1), "New Year's Day"),
                new HolidayItem(new DateTime(holidayYear, 2, 4), "Independence Day"),
                new HolidayItem(new DateTime(holidayYear, 4, 13), "Day Prior to Sinhala & Tamil New Year"),
                new HolidayItem(new DateTime(holidayYear, 4, 14), "Tamil & Sinhala New Year"),
                new HolidayItem(new DateTime(holidayYear, 5, 1), "May Day"),
                new HolidayItem(new DateTime(holidayYear, 12, 25), "Christmas Day")
            });
            AddSriLankaPoyaDays(holidays, holidayYear);
        }

        return holidays
            .GroupBy(x => x.Date.Date)
            .Select(group => new HolidayItem(group.Key,
                string.Join(" / ", group.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase))))
            .OrderBy(x => x.Date)
            .ToList();
    }

    static void AddSriLankaPoyaDays(List<HolidayItem> holidays, int year)
    {
        // Future Poya dates use Colombo full-moon dates until the official holiday calendar is published.
        if (year == 2026)
        {
            holidays.AddRange(new[]
            {
                new HolidayItem(new DateTime(2026, 1, 3), "Duruthu Full Moon Poya Day"),
                new HolidayItem(new DateTime(2026, 2, 1), "Navam Full Moon Poya Day"),
                new HolidayItem(new DateTime(2026, 3, 2), "Medin Full Moon Poya Day"),
                new HolidayItem(new DateTime(2026, 4, 1), "Bak Full Moon Poya Day"),
                new HolidayItem(new DateTime(2026, 5, 1), "Vesak Full Moon Poya Day"),
                new HolidayItem(new DateTime(2026, 5, 31), "Day after Vesak Full Moon Poya"),
                new HolidayItem(new DateTime(2026, 6, 29), "Poson Full Moon Poya Day"),
                new HolidayItem(new DateTime(2026, 7, 29), "Esala Full Moon Poya Day"),
                new HolidayItem(new DateTime(2026, 8, 27), "Nikini Full Moon Poya Day"),
                new HolidayItem(new DateTime(2026, 9, 26), "Binara Full Moon Poya Day"),
                new HolidayItem(new DateTime(2026, 10, 25), "Vap Full Moon Poya Day"),
                new HolidayItem(new DateTime(2026, 11, 24), "Il Full Moon Poya Day"),
                new HolidayItem(new DateTime(2026, 12, 23), "Unduvap Full Moon Poya Day")
            });
        }
        else if (year == 2027)
        {
            holidays.AddRange(new[]
            {
                new HolidayItem(new DateTime(2027, 1, 22), "Duruthu Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2027, 2, 21), "Navam Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2027, 3, 22), "Medin Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2027, 4, 21), "Bak Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2027, 5, 20), "Vesak Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2027, 6, 19), "Poson Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2027, 7, 18), "Esala Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2027, 8, 17), "Nikini Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2027, 9, 16), "Binara Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2027, 10, 15), "Vap Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2027, 11, 14), "Il Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2027, 12, 13), "Unduvap Full Moon Poya Day (estimated)")
            });
        }
        else if (year == 2028)
        {
            holidays.AddRange(new[]
            {
                new HolidayItem(new DateTime(2028, 1, 12), "Duruthu Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 2, 10), "Navam Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 3, 11), "Medin Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 4, 9), "Bak Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 5, 9), "Vesak Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 6, 7), "Poson Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 7, 6), "Esala Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 8, 5), "Nikini Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 9, 4), "Binara Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 10, 3), "Vap Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 11, 2), "Il Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 12, 2), "Unduvap Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2028, 12, 31), "Additional Full Moon Poya Day (estimated)")
            });
        }
        else if (year == 2029)
        {
            holidays.AddRange(new[]
            {
                new HolidayItem(new DateTime(2029, 1, 30), "Duruthu Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2029, 2, 28), "Navam Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2029, 3, 30), "Medin Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2029, 4, 28), "Bak Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2029, 5, 28), "Vesak Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2029, 6, 26), "Poson Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2029, 7, 25), "Esala Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2029, 8, 24), "Nikini Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2029, 9, 22), "Binara Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2029, 10, 22), "Vap Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2029, 11, 21), "Il Full Moon Poya Day (estimated)"),
                new HolidayItem(new DateTime(2029, 12, 21), "Unduvap Full Moon Poya Day (estimated)")
            });
        }
    }

    void InitializeHolidayAlertSchedule() => EnsureHolidayAlertSchedule(prepareForSession: true);

    void EnsureHolidayAlertSchedule(bool prepareForSession = false)
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        bool changed = false;
        // Only initialize the day's persisted alert state on the first run of a new day. On the same
        // day the slots, count and last-shown time already on disk are kept, so a reboot or a second
        // start never resets the 3-alerts/day state back to zero.
        bool newDay = !string.Equals(_st.HolidayAlertDate, today, StringComparison.Ordinal);
        if (newDay)
        {
            _st.HolidayAlertDate = today;
            _st.HolidayAlertCount = 0;
            _st.HolidayAlertLastShownUtc = null;
            _st.HolidayAlertSlotsMinutes = GenerateHolidayAlertSlots();
            _st.HolidayAlertSlotDate = today;
            changed = true;
            prepareForSession = true;
        }

        int alertCount = Math.Clamp(_st.HolidayAlertCount, 0, 3);
        if (alertCount != _st.HolidayAlertCount)
        {
            _st.HolidayAlertCount = alertCount;
            changed = true;
        }

        var slots = (_st.HolidayAlertSlotsMinutes ?? new List<int>())
            .Where(x => x is >= 0 and < 1440)
            .Distinct()
            .OrderBy(x => x)
            .ToList();
        if (slots.Count != 3 || slots[1] - slots[0] < 180 || slots[2] - slots[1] < 180)
        {
            slots = GenerateHolidayAlertSlots();
            changed = true;
            prepareForSession = true;
        }

        if (prepareForSession && alertCount < 3)
        {
            int earliest = (int)Math.Ceiling(DateTime.Now.TimeOfDay.TotalMinutes);
            TimeSpan startupWait = TimeSpan.FromMinutes(10) - (DateTime.UtcNow - _startupUtc);
            if (startupWait > TimeSpan.Zero)
            {
                DateTime firstAllowed = DateTime.Now.Add(startupWait);
                earliest = firstAllowed.Date == DateTime.Today
                    ? Math.Max(earliest, (int)Math.Ceiling(firstAllowed.TimeOfDay.TotalMinutes))
                    : 1440;
            }

            if (_st.HolidayAlertLastShownUtc is DateTime lastShownUtc)
            {
                DateTime nextAllowed = lastShownUtc.ToLocalTime().AddHours(3);
                earliest = nextAllowed.Date == DateTime.Today
                    ? Math.Max(earliest, (int)Math.Ceiling(nextAllowed.TimeOfDay.TotalMinutes))
                    : 1440;
            }

            if (slots[alertCount] < earliest)
            {
                List<int>? adjusted = BuildRemainingAlertSlots(alertCount, earliest, slots);
                if (adjusted != null)
                {
                    slots = adjusted;
                    changed = true;
                }
            }
        }

        if (!(_st.HolidayAlertSlotsMinutes?.SequenceEqual(slots) ?? false))
        {
            _st.HolidayAlertSlotsMinutes = slots;
            changed = true;
        }
        // Remember which date owns the persisted alert slots so a later start on the same day
        // reuses them instead of re-randomizing (and instead of resetting the alert count).
        if (!string.Equals(_st.HolidayAlertSlotDate, today, StringComparison.Ordinal))
        {
            _st.HolidayAlertSlotDate = today;
            changed = true;
        }
        if (changed) _st.Save();
    }

    List<int> GenerateHolidayAlertSlots()
    {
        List<int>? slots = BuildRemainingAlertSlots(0, 0, new List<int>());
        return slots ?? new List<int> { 180, 720, 1260 };
    }

    List<int>? BuildRemainingAlertSlots(int count, int earliest, IReadOnlyList<int> existing)
    {
        int remaining = 3 - count;
        if (remaining <= 0) return existing.Take(3).ToList();
        if (earliest > 1439 || earliest < 0) return null;

        var slots = existing.Take(count).ToList();
        int minimum = earliest;
        if (slots.Count > 0) minimum = Math.Max(minimum, slots[^1] + 180);

        for (int i = 0; i < remaining; i++)
        {
            int maximum = 1439 - (remaining - i - 1) * 180;
            if (minimum > maximum) return null;
            int minute = _rnd.Next(minimum, maximum + 1);
            slots.Add(minute);
            minimum = minute + 180;
        }

        return slots;
    }

    void CheckHolidayAlert()
    {
        EnsureHolidayAlertSchedule();
        if (DateTime.UtcNow - _startupUtc < TimeSpan.FromMinutes(10)) return;
        if (!_holidayFallbackLoaded && !_liveHolidaysLoaded) return;
        if (_st.HolidayAlertCount >= 3) return;

        var holiday = _holidays
            .Where(x => x.Date.Date >= DateTime.Today)
            .Select(x => new { x.Date, x.Name, Days = (x.Date.Date - DateTime.Today).Days })
            .Where(x => x.Days <= 3)
            .OrderBy(x => x.Date)
            .FirstOrDefault();
        if (holiday == null) return;

        string key = $"{holiday.Date:yyyy-MM-dd}|{holiday.Name}";
        int slotIndex = _st.HolidayAlertCount;
        string alertKey = $"{key}|{slotIndex}";
        if (string.Equals(alertKey, _notifiedHolidayKey, StringComparison.Ordinal)) return;

        int currentMinute = DateTime.Now.Hour * 60 + DateTime.Now.Minute;
        if (slotIndex >= _st.HolidayAlertSlotsMinutes.Count
            || currentMinute < _st.HolidayAlertSlotsMinutes[slotIndex]) return;

        if (_st.HolidayAlertLastShownUtc is DateTime lastShownUtc
            && DateTime.UtcNow - lastShownUtc < TimeSpan.FromHours(3)) return;

        _notifiedHolidayKey = alertKey;
        _st.HolidayAlertCount = Math.Min(3, _st.HolidayAlertCount + 1);
        _st.HolidayAlertLastShownUtc = DateTime.UtcNow;
        _st.Save();

        string countdown = holiday.Days switch
        {
            0 => "Today",
            1 => "Tomorrow",
            _ => $"In {holiday.Days} days"
        };
        ShowBanner("Holiday", 20, $"{holiday.Name} · {countdown}", "🎉");
    }

    // =====================================================
    // Tools: Teleprompter
    // =====================================================
    async Task<(int x, int y, int w, int h)?> PickRegion()
    {
        _busy = true;
        Expand(false);
        Notch.Visibility = Visibility.Hidden;
        var cw = new CaptureWindow();
        cw.ShowDialog();
        Notch.Visibility = Visibility.Visible;
        _busy = false;
        if (cw.Result == null) return null;
        await Task.Delay(250);
        return cw.Result;
    }

    async void Ocr_Click(object sender, RoutedEventArgs e)
    {
        var r = await PickRegion();
        if (r == null) return;
        var (x, y, w, h) = r.Value;
        try
        {
            var bmp = Capture(x, y, w, h);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            enc.Save(ms);

            var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            var writer = new Windows.Storage.Streams.DataWriter(ras);
            writer.WriteBytes(ms.ToArray());
            await writer.StoreAsync();
            writer.DetachStream();
            ras.Seek(0);

            var dec = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(ras);
            var sb = await dec.GetSoftwareBitmapAsync();
            var eng = Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
            if (eng == null) { ShowBanner("No OCR language installed", 5); return; }
            var res = await eng.RecognizeAsync(sb);
            if (string.IsNullOrWhiteSpace(res.Text)) { ShowBanner("No text found", 4); return; }
            try { Clipboard.SetText(res.Text); }
            catch (Exception clipboardError)
            {
                Settings.LogClipboardError("write OCR text", clipboardError);
                throw;
            }
            MarkClipboardHandled();
            ShowBanner("Copied", 4, "Text from screen", "🔤");
        }
        catch (Exception ex) { ShowBanner("OCR failed: " + ex.Message, 6); }
    }

    void Tele_Click(object sender, RoutedEventArgs e) => new TeleprompterWindow(TeleBox.Text).Show();

    // =====================================================
    // Converter (units and currency)
    // =====================================================
    static readonly Dictionary<string, (string cat, double f)> Units = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mm"] = ("L", 0.001),
        ["cm"] = ("L", 0.01),
        ["m"] = ("L", 1),
        ["km"] = ("L", 1000),
        ["in"] = ("L", 0.0254),
        ["ft"] = ("L", 0.3048),
        ["yd"] = ("L", 0.9144),
        ["mi"] = ("L", 1609.344),
        ["mg"] = ("M", 0.000001),
        ["g"] = ("M", 0.001),
        ["kg"] = ("M", 1),
        ["lb"] = ("M", 0.45359237),
        ["oz"] = ("M", 0.028349523),
        ["ml"] = ("V", 0.001),
        ["l"] = ("V", 1),
        ["gal"] = ("V", 3.785411784)
    };

    static readonly Dictionary<string, string[]> UnitChoices = new(StringComparer.Ordinal)
    {
        ["Currency"] = Array.Empty<string>(),
        ["Length"] = new[] { "mm", "cm", "m", "km", "in", "ft", "yd", "mi" },
        ["Mass"] = new[] { "mg", "g", "kg", "tonne", "oz", "lb" },
        ["Volume"] = new[] { "ml", "l", "m³", "gal" },
        ["Temperature"] = new[] { "C", "F", "K" },
        ["Angle"] = new[] { "rad", "deg", "grad" },
        ["Time"] = new[] { "ns", "µs", "ms", "s", "min", "h", "day", "week" },
        ["Speed"] = new[] { "m/s", "km/h", "mph", "ft/s", "kn" },
        ["Area"] = new[] { "mm²", "cm²", "m²", "km²", "ha", "acre", "ft²", "yd²" },
        ["Frequency"] = new[] { "Hz", "kHz", "MHz", "GHz" },
        ["Data / Bits & Bytes"] = new[] { "bit", "byte", "KB", "MB", "GB", "TB", "KiB", "MiB", "GiB", "TiB" },
        ["Data Rate"] = new[] { "bit/s", "kbit/s", "Mbit/s", "Gbit/s", "B/s", "KB/s", "MB/s", "GB/s", "KiB/s", "MiB/s", "GiB/s" },
        ["Number Bases"] = new[] { "Bin", "Oct", "Dec", "Hex" }
    };

    static readonly Dictionary<string, (string Name, string Code)[]> CommonUnits = new(StringComparer.Ordinal)
    {
        ["Currency"] = new[] { ("Euro", "EUR"), ("British Pound", "GBP"), ("Japanese Yen", "JPY"), ("Sri Lankan Rupee", "LKR") },
        ["Length"] = new[] { ("Metre", "m"), ("Foot", "ft"), ("Mile", "mi") },
        ["Mass"] = new[] { ("Kilogram", "kg"), ("Pound", "lb"), ("Ounce", "oz") },
        ["Volume"] = new[] { ("Litre", "l"), ("Millilitre", "ml"), ("Gallon", "gal") },
        ["Temperature"] = new[] { ("Celsius", "C"), ("Fahrenheit", "F"), ("Kelvin", "K") },
        ["Angle"] = new[] { ("Radians", "rad"), ("Degrees", "deg"), ("Gradians", "grad") },
        ["Time"] = new[] { ("Seconds", "s"), ("Minutes", "min"), ("Hours", "h"), ("Days", "day") },
        ["Speed"] = new[] { ("Metres per second", "m/s"), ("Kilometres per hour", "km/h"), ("Miles per hour", "mph") },
        ["Area"] = new[] { ("Square metres", "m²"), ("Hectares", "ha"), ("Acres", "acre") },
        ["Frequency"] = new[] { ("Hertz", "Hz"), ("Kilohertz", "kHz"), ("Megahertz", "MHz") },
        ["Data / Bits & Bytes"] = new[] { ("Bytes", "byte"), ("Megabytes", "MB"), ("Mebibytes", "MiB"), ("Gigabytes", "GB") },
        ["Data Rate"] = new[] { ("Kilobits per second", "kbit/s"), ("Megabits per second", "Mbit/s"), ("Megabytes per second", "MB/s") },
        ["Number Bases"] = new[] { ("Binary", "Bin"), ("Octal", "Oct"), ("Decimal", "Dec"), ("Hexadecimal", "Hex") }
    };

    static readonly Dictionary<string, Dictionary<string, string>> UnitDisplayNames = new(StringComparer.Ordinal)
    {
        ["Length"] = new(StringComparer.Ordinal) { ["mm"] = "Millimetre", ["cm"] = "Centimetre", ["m"] = "Metre", ["km"] = "Kilometre", ["in"] = "Inch", ["ft"] = "Foot", ["yd"] = "Yard", ["mi"] = "Mile" },
        ["Mass"] = new(StringComparer.Ordinal) { ["mg"] = "Milligram", ["g"] = "Gram", ["kg"] = "Kilogram", ["tonne"] = "Tonne", ["oz"] = "Ounce", ["lb"] = "Pound" },
        ["Volume"] = new(StringComparer.Ordinal) { ["ml"] = "Millilitre", ["l"] = "Litre", ["m³"] = "Cubic metre", ["gal"] = "US gallon" },
        ["Temperature"] = new(StringComparer.Ordinal) { ["C"] = "Celsius", ["F"] = "Fahrenheit", ["K"] = "Kelvin" },
        ["Angle"] = new(StringComparer.Ordinal) { ["rad"] = "Radians", ["deg"] = "Degrees", ["grad"] = "Gradians" },
        ["Time"] = new(StringComparer.Ordinal) { ["ns"] = "Nanoseconds", ["µs"] = "Microseconds", ["ms"] = "Milliseconds", ["s"] = "Seconds", ["min"] = "Minutes", ["h"] = "Hours", ["day"] = "Days", ["week"] = "Weeks" },
        ["Speed"] = new(StringComparer.Ordinal) { ["m/s"] = "Metres per second", ["km/h"] = "Kilometres per hour", ["mph"] = "Miles per hour", ["ft/s"] = "Feet per second", ["kn"] = "Knots" },
        ["Area"] = new(StringComparer.Ordinal) { ["mm²"] = "Square millimetres", ["cm²"] = "Square centimetres", ["m²"] = "Square metres", ["km²"] = "Square kilometres", ["ha"] = "Hectares", ["acre"] = "Acres", ["ft²"] = "Square feet", ["yd²"] = "Square yards" },
        ["Frequency"] = new(StringComparer.Ordinal) { ["Hz"] = "Hertz", ["kHz"] = "Kilohertz", ["MHz"] = "Megahertz", ["GHz"] = "Gigahertz" },
        ["Data / Bits & Bytes"] = new(StringComparer.Ordinal) { ["bit"] = "Bit", ["byte"] = "Byte", ["KB"] = "Kilobyte", ["MB"] = "Megabyte", ["GB"] = "Gigabyte", ["TB"] = "Terabyte", ["KiB"] = "Kibibyte", ["MiB"] = "Mebibyte", ["GiB"] = "Gibibyte", ["TiB"] = "Tebibyte" },
        ["Data Rate"] = new(StringComparer.Ordinal) { ["bit/s"] = "Bits per second", ["kbit/s"] = "Kilobits per second", ["Mbit/s"] = "Megabits per second", ["Gbit/s"] = "Gigabits per second", ["B/s"] = "Bytes per second", ["KB/s"] = "Kilobytes per second", ["MB/s"] = "Megabytes per second", ["GB/s"] = "Gigabytes per second", ["KiB/s"] = "Kibibytes per second", ["MiB/s"] = "Mebibytes per second", ["GiB/s"] = "Gibibytes per second" },
        ["Number Bases"] = new(StringComparer.Ordinal) { ["Bin"] = "Binary", ["Oct"] = "Octal", ["Dec"] = "Decimal", ["Hex"] = "Hexadecimal" }
    };

    static readonly Dictionary<string, Dictionary<string, double>> UnitFactors = new(StringComparer.Ordinal)
    {
        ["Length"] = new(StringComparer.Ordinal) { ["mm"] = .001, ["cm"] = .01, ["m"] = 1, ["km"] = 1000, ["in"] = .0254, ["ft"] = .3048, ["yd"] = .9144, ["mi"] = 1609.344 },
        ["Mass"] = new(StringComparer.Ordinal) { ["mg"] = .000001, ["g"] = .001, ["kg"] = 1, ["tonne"] = 1000, ["oz"] = .028349523125, ["lb"] = .45359237 },
        ["Volume"] = new(StringComparer.Ordinal) { ["ml"] = .001, ["l"] = 1, ["m³"] = 1000, ["gal"] = 3.785411784 },
        ["Angle"] = new(StringComparer.Ordinal) { ["rad"] = 1, ["deg"] = Math.PI / 180, ["grad"] = Math.PI / 200 },
        ["Time"] = new(StringComparer.Ordinal) { ["ns"] = 1e-9, ["µs"] = 1e-6, ["ms"] = .001, ["s"] = 1, ["min"] = 60, ["h"] = 3600, ["day"] = 86400, ["week"] = 604800 },
        ["Speed"] = new(StringComparer.Ordinal) { ["m/s"] = 1, ["km/h"] = 1 / 3.6, ["mph"] = .44704, ["ft/s"] = .3048, ["kn"] = .5144444444444445 },
        ["Area"] = new(StringComparer.Ordinal) { ["mm²"] = 1e-6, ["cm²"] = 1e-4, ["m²"] = 1, ["km²"] = 1e6, ["ha"] = 10000, ["acre"] = 4046.8564224, ["ft²"] = .09290304, ["yd²"] = .83612736 },
        ["Frequency"] = new(StringComparer.Ordinal) { ["Hz"] = 1, ["kHz"] = 1000, ["MHz"] = 1e6, ["GHz"] = 1e9 },
        ["Data / Bits & Bytes"] = new(StringComparer.Ordinal) { ["bit"] = 1, ["byte"] = 8, ["KB"] = 8000, ["MB"] = 8e6, ["GB"] = 8e9, ["TB"] = 8e12, ["KiB"] = 8192, ["MiB"] = 8388608, ["GiB"] = 8589934592, ["TiB"] = 8796093022208 },
        ["Data Rate"] = new(StringComparer.Ordinal) { ["bit/s"] = 1, ["kbit/s"] = 1000, ["Mbit/s"] = 1e6, ["Gbit/s"] = 1e9, ["B/s"] = 8, ["KB/s"] = 8000, ["MB/s"] = 8e6, ["GB/s"] = 8e9, ["KiB/s"] = 8192, ["MiB/s"] = 8388608, ["GiB/s"] = 8589934592 }
    };

    static readonly string RatesCachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch", "rates-cache.json");
    sealed class RatesCacheDocument
    {
        public Dictionary<string, double> Rates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> CurrencyNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> RecentCurrencyCodes { get; set; } = new();
        public DateTime UpdatedAt { get; set; }
        public DateTime FetchedAt { get; set; }
    }

    Dictionary<string, double>? _rates;
    readonly Dictionary<string, string> _currencyNames = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _recentCurrencyCodes = new();
    Task? _ratesTask;
    DateTime _lastRatesFetchStartedUtc;
    DateTime _ratesUpdatedAt;
    DateTime _ratesFetchedAt;
    string? _ratesError;
    bool _ratesAreLive;
    bool _currencyChoicesRefreshPending;

    readonly List<UnitConversionRecent> _unitRecents = new();
    readonly List<UnitConversionRecent> _unitSearchHistory = new();
    sealed record WorldClockChoice(string Label, string TimeZoneId, string SearchText, string ToolTipText, string CityName = "")
    {
        public override string ToString() => Label;
    }
    sealed record RingtoneChoice(string Label, string Source)
    {
        public override string ToString() => Label;
    }
    readonly List<WorldClockChoice> _worldClockChoices = new();
    readonly List<WorldClockChoice> _worldClockReferences = new();
    readonly Dictionary<string, (string ZoneId, TextBlock Time, TextBlock ZoneText, Border RefBadge, StackPanel InfoPanel)> _worldClockLabels = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (string ZoneId, TextBlock Time, TextBlock ZoneText, StackPanel InfoPanel)> _compareLabels = new(StringComparer.OrdinalIgnoreCase);
    readonly List<AlarmEntry> _alarms = new();
    readonly HashSet<string> _ringingAlarms = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _failedRingtoneAlarmIds = new(StringComparer.OrdinalIgnoreCase);
    readonly MediaPlayer _alarmAudio = new();
    string? _playingAlarmId;
    string? _playingRingtoneSource;
    bool _alarmRingtoneTestActive;
    DispatcherTimer? _alarmAudioTestTimer;
    static readonly string AlarmsFilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch", "alarms.json");
    static readonly string CustomRingtonesFilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch", "ringtones.json");
    static readonly string CustomRingtonesDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch", "ringtones");
    static readonly System.Text.Json.JsonSerializerOptions AlarmJsonOptions = new() { WriteIndented = true };
    readonly List<CustomRingtoneEntry> _customRingtones = new();
    bool _alarmAmPmComboInitialized;
    ListCollectionView? _clockCityView;
    ListCollectionView? _clockCompareFromView;
    ListCollectionView? _clockCompareToView;
    WorldClockChoice? _compareFromChoice;
    WorldClockChoice? _compareToChoice;
    bool _updatingClockSearch;
    bool _skipNextClockTextSelectAll;
    const string BrowseRingtoneSource = "__browse__";
    public sealed class CustomRingtoneEntry
    {
        public string Label { get; set; } = "";
        public string Path { get; set; } = "";
    }
    static readonly RingtoneChoice[] BuiltInRingtones =
    {
        new("Chime", "Chime"), new("Digital", "Digital"), new("Gentle Bell", "Gentle Bell")
    };

    void InitializeUnits()
    {
        SeedCurrencyNames();
        LoadRatesCache();
        UnitCategoryCombo.ItemsSource = UnitChoices.Keys.ToArray();
        UnitCategoryCombo.SelectedItem = "Currency";
        UnitInput.Text = "1";
        ConfigureUnitChoices("Currency");
        if (_rates == null && _st.CurrencyRates.Count > 0 && _st.CurrencyRatesUpdatedAt is DateTime updatedAt)
        {
            _rates = new Dictionary<string, double>(_st.CurrencyRates, StringComparer.OrdinalIgnoreCase);
            _ratesUpdatedAt = updatedAt;
            _ratesFetchedAt = updatedAt;
            _ratesAreLive = false;
        }
        if (_rates != null) EnsureCurrencyNamesForRates(_rates.Keys);
        _unitRecents.Clear();
        foreach (UnitConversionRecent recent in _st.UnitRecents.Take(3))
        {
            if (recent == null) continue;
            recent.Category = recent.Category switch
            {
                "Data" => "Data / Bits & Bytes",
                "Number Base" => "Number Bases",
                _ => recent.Category
            };
            if (string.IsNullOrWhiteSpace(recent.Category) ||
                string.IsNullOrWhiteSpace(recent.From) || string.IsNullOrWhiteSpace(recent.To) ||
                !UnitChoices.ContainsKey(recent.Category) ||
                !IsValidUnit(recent.Category, recent.From) || !IsValidUnit(recent.Category, recent.To) ||
                (recent.Category != "Number Bases" && !double.IsFinite(recent.Value)))
                continue;
            _unitRecents.Add(recent);
        }
        foreach (UnitConversionRecent recent in _unitRecents.AsEnumerable().Reverse())
            RememberUnitSearch(recent.Category,
                string.IsNullOrWhiteSpace(recent.InputText) ? recent.Value.ToString("0.###", CultureInfo.InvariantCulture) : recent.InputText,
                recent.From, recent.To, recent.Result, recent.Value);
        UpdateUnits();
        UpdateUnitRecents();
        SaveRatesCache();
    }

    void ConfigureUnitChoices(string category)
    {
        string from = category switch
        {
            "Currency" => "USD",
            "Length" => "km",
            "Mass" => "kg",
            "Volume" => "l",
            "Temperature" => "C",
            "Angle" => "rad",
            "Time" => "s",
            "Speed" => "km/h",
            "Area" => "m²",
            "Frequency" => "Hz",
            "Data / Bits & Bytes" => "MB",
            "Data Rate" => "Mbit/s",
            _ => "Dec"
        };
        string to = category switch
        {
            "Currency" => "INR",
            "Length" => "mi",
            "Mass" => "lb",
            "Volume" => "gal",
            "Temperature" => "F",
            "Angle" => "deg",
            "Time" => "min",
            "Speed" => "mph",
            "Area" => "acre",
            "Frequency" => "kHz",
            "Data / Bits & Bytes" => "MiB",
            "Data Rate" => "MB/s",
            _ => "Hex"
        };
        string[] units = category == "Currency"
            ? GetCurrencyChoiceLabels()
            : UnitChoices[category].Select(code => UnitLabel(category, code)).ToArray();
        UnitFromCombo.ItemsSource = units;
        UnitToCombo.ItemsSource = units;
        SetUnitSelection(UnitFromCombo, category, from);
        SetUnitSelection(UnitToCombo, category, to);
        UnitCategoryCombo.Width = 150;
        UnitFromCombo.Width = UnitToCombo.Width = category == "Currency" ? 180 : 132;
    }

    void SeedCurrencyNames()
    {
        foreach (CultureInfo culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                var region = new RegionInfo(culture.Name);
                string code = region.ISOCurrencySymbol;
                if (code.Length == 3 && !string.IsNullOrWhiteSpace(region.CurrencyEnglishName))
                    _currencyNames[code] = region.CurrencyEnglishName;
            }
            catch (ArgumentException) { }
        }

        foreach (var (code, name) in new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["USD"] = "US Dollar", ["INR"] = "Indian Rupee", ["LKR"] = "Sri Lankan Rupee",
            ["EUR"] = "Euro", ["GBP"] = "British Pound", ["JPY"] = "Japanese Yen"
        })
            _currencyNames[code] = name;
    }

    string[] GetCurrencyChoiceLabels() => _currencyNames
        .OrderBy(pair => pair.Value, StringComparer.CurrentCultureIgnoreCase)
        .Select(pair => CurrencyLabel(pair.Key))
        .ToArray();

    string CurrencyLabel(string code) => $"{CurrencyName(code)} ({code.ToUpperInvariant()})";

    string CurrencyName(string code) => _currencyNames.TryGetValue(code, out string? name)
        ? name
        : $"{code.ToUpperInvariant()} Currency";

    static string UnitCode(string category, string selected)
    {
        int start = selected.LastIndexOf(" (", StringComparison.Ordinal);
        return selected.EndsWith(')') && start >= 0 ? selected[(start + 2)..^1] : selected;
    }

    static bool IsValidUnit(string category, string code) => category == "Currency"
        ? code.Length == 3 && code.All(char.IsLetter)
        : UnitChoices.TryGetValue(category, out string[]? choices) && choices.Contains(code, StringComparer.Ordinal);

    string UnitLabel(string category, string code) => category == "Currency"
        ? CurrencyLabel(code)
        : UnitDisplayNames.TryGetValue(category, out Dictionary<string, string>? labels) && labels.TryGetValue(code, out string? name)
            ? $"{name} ({code})"
            : code;

    void SetUnitSelection(ComboBox combo, string category, string code) => combo.SelectedItem = UnitLabel(category, code);

    void LoadRatesCache()
    {
        try
        {
            if (!File.Exists(RatesCachePath)) return;
            RatesCacheDocument? cached = JsonSerializer.Deserialize<RatesCacheDocument>(File.ReadAllText(RatesCachePath));
            if (cached == null) return;
            if (cached.Rates is { Count: > 0 })
            {
                _rates = new Dictionary<string, double>(cached.Rates, StringComparer.OrdinalIgnoreCase);
                _ratesUpdatedAt = cached.UpdatedAt;
                _ratesFetchedAt = cached.FetchedAt != default ? cached.FetchedAt : File.GetLastWriteTime(RatesCachePath);
                _ratesAreLive = false;
            }
            if (cached.CurrencyNames != null)
                foreach (var (code, name) in cached.CurrencyNames)
                    if (code.Length == 3 && !string.IsNullOrWhiteSpace(name)) _currencyNames[code] = name;
            if (cached.RecentCurrencyCodes != null)
                foreach (string code in cached.RecentCurrencyCodes.Where(code => code.Length == 3))
                    RememberCurrencyCode(code);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not load currency rates cache: {ex.Message}");
        }
    }

    void SaveRatesCache()
    {
        string temporaryPath = RatesCachePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RatesCachePath)!);
            var cache = new RatesCacheDocument
            {
                Rates = _rates == null
                    ? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, double>(_rates, StringComparer.OrdinalIgnoreCase),
                CurrencyNames = new Dictionary<string, string>(_currencyNames, StringComparer.OrdinalIgnoreCase),
                RecentCurrencyCodes = _recentCurrencyCodes.ToList(),
                UpdatedAt = _ratesUpdatedAt,
                FetchedAt = _ratesFetchedAt
            };
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(cache));
            File.Move(temporaryPath, RatesCachePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not save currency rates cache: {ex.Message}");
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
        }
    }

    void RefreshCurrencyComboChoices()
    {
        if (UnitFromCombo.IsDropDownOpen || UnitToCombo.IsDropDownOpen)
        {
            _currencyChoicesRefreshPending = true;
            return;
        }
        string? from = UnitFromCombo.SelectedItem is string selectedFrom ? UnitCode("Currency", selectedFrom) : null;
        string? to = UnitToCombo.SelectedItem is string selectedTo ? UnitCode("Currency", selectedTo) : null;
        string[] labels = GetCurrencyChoiceLabels();
        UnitFromCombo.ItemsSource = labels;
        UnitToCombo.ItemsSource = labels;
        if (from != null) SetUnitSelection(UnitFromCombo, "Currency", from);
        if (to != null) SetUnitSelection(UnitToCombo, "Currency", to);
        _currencyChoicesRefreshPending = false;
    }

    void UnitCategory_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (UnitCategoryCombo.SelectedItem is not string category || !UnitChoices.ContainsKey(category)) return;
        ConfigureUnitChoices(category);
        QueueUnitRefresh();
    }

    void UnitUnit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (UnitCategoryCombo.SelectedItem as string == "Currency" && sender is ComboBox combo && combo.SelectedItem is string selected)
        {
            RememberCurrencyCode(UnitCode("Currency", selected));
            SaveRatesCache();
        }
        QueueUnitRefresh();
    }

    void UnitCombo_DropDownClosed(object sender, EventArgs e)
    {
        if (_currencyChoicesRefreshPending && !UnitFromCombo.IsDropDownOpen && !UnitToCombo.IsDropDownOpen)
            RefreshCurrencyComboChoices();
        QueueUnitRefresh();
    }

    void QueueUnitRefresh() => Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(UpdateUnits));

    void UnitCombo_DropDownOpened(object sender, EventArgs e)
    {
        if (sender is not ComboBox combo) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => PositionUnitComboPopup(combo)));
    }

    void PositionUnitComboPopup(ComboBox combo)
    {
        if (!combo.IsDropDownOpen || UnitConversionCard.ActualWidth <= 0 ||
            combo.Template.FindName("PART_Popup", combo) is not System.Windows.Controls.Primitives.Popup popup)
            return;

        Point comboTop = combo.TranslatePoint(new Point(0, 0), UnitConversionCard);
        double cardWidth = UnitConversionCard.ActualWidth;
        double cardBottom = UnitConversionCard.ActualHeight - 8;
        double spaceAbove = Math.Max(0, comboTop.Y - 8);
        double spaceBelow = Math.Max(0, cardBottom - comboTop.Y - combo.ActualHeight);
        bool placeAbove = spaceBelow < 120 && spaceAbove > spaceBelow;
        double availableSpace = placeAbove ? spaceAbove : spaceBelow;
        combo.MaxDropDownHeight = Math.Max(0, Math.Min(160, availableSpace - 4));

        popup.Placement = placeAbove
            ? System.Windows.Controls.Primitives.PlacementMode.Top
            : System.Windows.Controls.Primitives.PlacementMode.Bottom;
        popup.VerticalOffset = 0;
        if (popup.Child is not FrameworkElement popupContent) return;

        double popupWidth = combo.ActualWidth;
        var typeface = new Typeface(combo.FontFamily, combo.FontStyle, combo.FontWeight, combo.FontStretch);
        double pixelsPerDip = VisualTreeHelper.GetDpi(combo).PixelsPerDip;
        foreach (object item in combo.Items)
        {
            string label = item?.ToString() ?? "";
            var measured = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                typeface, Math.Max(combo.FontSize, 14), combo.Foreground, pixelsPerDip);
            popupWidth = Math.Max(popupWidth, measured.WidthIncludingTrailingWhitespace + 26);
        }
        popupWidth = Math.Min(cardWidth, Math.Ceiling(popupWidth));
        popupContent.Width = popupWidth;
        popupContent.MinWidth = combo.ActualWidth;
        popupContent.MaxWidth = cardWidth;

        double popupLeft = Math.Clamp(comboTop.X, 0, Math.Max(0, cardWidth - popupWidth));
        popup.HorizontalOffset = popupLeft - comboTop.X;
    }

    void UnitInput_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) UpdateUnits();
    }

    void UnitsSwap_Click(object sender, RoutedEventArgs e)
    {
        if (UnitFromCombo.SelectedItem is not string from || UnitToCombo.SelectedItem is not string to) return;
        UnitFromCombo.SelectedItem = to;
        UnitToCombo.SelectedItem = from;
        UpdateUnits();
    }

    void UnitsCopy_Click(object sender, RoutedEventArgs e)
    {
        if (UnitOutput.Text is "—" or "Loading…" || UnitToCombo.SelectedItem is not string selectedTo) return;
        string to = UnitCategoryCombo.SelectedItem is string category ? UnitCode(category, selectedTo) : selectedTo;
        try
        {
            string copiedText = $"{UnitOutput.Text} {to}";
            Clipboard.SetText(copiedText);
            MarkClipboardHandled();
            string kind = IsLink(copiedText) ? "Link" : "Text";
            AddClip(new ClipItem
            {
                Kind = kind,
                Text = copiedText,
                ContentKey = kind + ":" + copiedText
            });
            ShowBanner("Copied", 2, "Conversion result", "📋");
        }
        catch (Exception ex)
        {
            Settings.LogClipboardError("copy unit result", ex);
            ShowBanner("Copy failed", 4, ex.Message, "📋");
        }
    }

    static bool TryUnitConversion(double value, string category, string from, string to, out double result)
    {
        if (category == "Temperature")
        {
            result = FromC(ToC(value, from.ToLowerInvariant()), to.ToLowerInvariant());
            return true;
        }
        if (UnitFactors.TryGetValue(category, out Dictionary<string, double>? factors) &&
            factors.TryGetValue(from, out double source) && factors.TryGetValue(to, out double target))
        {
            result = value * source / target;
            return true;
        }
        result = 0;
        return false;
    }

    bool TryConvertCurrency(double value, string from, string to, out double result)
    {
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            result = value;
            return true;
        }
        if (_rates != null &&
            _rates.TryGetValue(from.ToUpperInvariant(), out double source) &&
            _rates.TryGetValue(to.ToUpperInvariant(), out double target) && source != 0)
        {
            result = value / source * target;
            return true;
        }
        result = 0;
        return false;
    }

    string DisplayUnitName(string category, string code) => category == "Currency"
        ? CurrencyName(code)
        : UnitDisplayNames.TryGetValue(category, out Dictionary<string, string>? labels) && labels.TryGetValue(code, out string? name)
            ? name
            : code;

    static int NumberBase(string code) => code switch
    {
        "Bin" => 2, "Oct" => 8, "Dec" => 10, "Hex" => 16, _ => 0
    };

    static bool TryParseInteger(string text, string from, out BigInteger result)
    {
        result = BigInteger.Zero;
        int radix = NumberBase(from);
        if (radix == 0) return false;
        string digits = text.Trim().Replace("_", "", StringComparison.Ordinal);
        if (digits.Length == 0) return false;
        bool negative = digits.StartsWith("-", StringComparison.Ordinal);
        if (digits.StartsWith('+') || negative) digits = digits[1..];
        string prefix = radix switch { 2 => "0b", 8 => "0o", 16 => "0x", _ => "" };
        if (prefix.Length > 0 && digits.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
        if (digits.Length == 0) return false;

        BigInteger parsed = BigInteger.Zero;
        foreach (char raw in digits)
        {
            char digitChar = char.ToUpperInvariant(raw);
            int digit = digitChar is >= '0' and <= '9' ? digitChar - '0' :
                digitChar is >= 'A' and <= 'F' ? digitChar - 'A' + 10 : -1;
            if (digit < 0 || digit >= radix) return false;
            parsed = parsed * radix + digit;
        }
        result = negative ? -parsed : parsed;
        return true;
    }

    static string FormatInteger(BigInteger value, string to)
    {
        int radix = NumberBase(to);
        if (radix == 0) return "—";
        if (value.IsZero) return "0";
        bool negative = value.Sign < 0;
        value = BigInteger.Abs(value);
        const string alphabet = "0123456789ABCDEF";
        var output = new StringBuilder();
        while (value > 0)
        {
            BigInteger remainder = value % radix;
            output.Append(alphabet[(int)remainder]);
            value /= radix;
        }
        if (negative) output.Append('-');
        char[] chars = output.ToString().ToCharArray();
        Array.Reverse(chars);
        return new string(chars);
    }

    static bool TryConvertNumberBase(string input, string from, string to, out string result)
    {
        if (TryParseInteger(input, from, out BigInteger value))
        {
            result = FormatInteger(value, to);
            return true;
        }
        result = "—";
        return false;
    }

    void UpdateUnits()
    {
        if (UnitCategoryCombo.SelectedItem is string category &&
            UnitFromCombo.SelectedItem is string selectedFrom && UnitToCombo.SelectedItem is string selectedTo)
        {
            string from = UnitCode(category, selectedFrom);
            string to = UnitCode(category, selectedTo);
            if (category == "Currency")
            {
                RememberCurrencyCode(from);
                RememberCurrencyCode(to);
            }
            if (category == "Number Bases")
            {
                bool convertedBase = TryConvertNumberBase(UnitInput.Text, from, to, out string convertedText);
                UnitOutput.Text = convertedBase ? convertedText : "—";
                UnitRateStatus.Text = convertedBase
                    ? "Number base conversion · integer"
                    : "Enter an integer valid for the selected base";
                UnitRateStatus.ToolTip = null;
                if (convertedBase) RememberUnitSearch(category, UnitInput.Text.Trim(), from, to, convertedText, 0);
                UpdateUnitCommon(category, 0, from, convertedBase);
                return;
            }
            if (!double.TryParse(UnitInput.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                UnitOutput.Text = "—";
                UnitRateStatus.Text = "Enter a valid amount";
                UpdateUnitCommon(category, 0, from, false);
                return;
            }

            bool converted = category == "Currency"
                ? TryConvertCurrency(value, from, to, out double resultCurrency)
                : TryUnitConversion(value, category, from, to, out resultCurrency);

            if (converted)
            {
                UnitOutput.Text = resultCurrency.ToString("0.###", CultureInfo.InvariantCulture);
                RememberUnitSearch(category, UnitInput.Text.Trim(), from, to, UnitOutput.Text, value);
                if (category == "Currency")
                {
                    string sameCurrency = string.Equals(from, to, StringComparison.OrdinalIgnoreCase) ? "Same currency · 1:1 · " : "";
                    UnitRateStatus.Text = _rates == null
                        ? $"{sameCurrency}Cached/Fallback rates unavailable"
                    : $"{sameCurrency}{RateStatusText()}";
                }
                else UnitRateStatus.Text = $"{category} conversion · instant";
            }
            else
            {
                UnitOutput.Text = _ratesTask is { IsCompleted: false } ? "Loading…" : "—";
                UnitRateStatus.Text = _ratesTask is { IsCompleted: false }
                    ? "Loading live rates..."
                    : _rates == null ? "Cached/Fallback rates unavailable · refresh to retry" : $"{RateStatusText()} · refresh to retry";
            }
            UnitRateStatus.ToolTip = _ratesError;
            UpdateUnitCommon(category, value, from, true);
            return;
        }
        UnitOutput.Text = "—";
        UnitRateStatus.Text = "Select a category and units";
        UnitRateStatus.ToolTip = null;
        UpdateUnitCommon(UnitCategoryCombo.SelectedItem as string ?? "Currency", 0, "", false);
    }

    string RateStatusText()
    {
        DateTime timestamp = _ratesFetchedAt != default ? _ratesFetchedAt : _ratesUpdatedAt;
        string time = timestamp == default ? "timestamp unavailable" : timestamp.ToString("dd MMM yyyy HH:mm", CultureInfo.CurrentCulture);
        return _ratesAreLive ? $"Live rates · fetched {time}" : $"Cached/Fallback rates · cached {time}";
    }

    void UpdateUnitCommon(string category, double value, string from, bool hasInput)
    {
        UnitCommonPanel.Children.Clear();
        foreach (UnitConversionRecent recent in _unitSearchHistory.Where(item => item.Category == category).Take(5))
        {
            string fromName = DisplayUnitName(category, recent.From);
            string toName = DisplayUnitName(category, recent.To);
            string input = string.IsNullOrWhiteSpace(recent.InputText)
                ? recent.Value.ToString("0.###", CultureInfo.InvariantCulture)
                : recent.InputText;
            string details = $"{input} {fromName} → {recent.Result} {toName}";
            UnitCommonPanel.Children.Add(new TextBlock
            {
                Text = details,
                FontSize = 13,
                Foreground = Brushes.White,
                TextTrimming = TextTrimming.WordEllipsis,
                ToolTip = details,
                Margin = new Thickness(0, 3, 0, 5)
            });
        }
    }

    void RememberUnitSearch(string category, string input, string from, string to, string result, double value)
    {
        _unitSearchHistory.RemoveAll(item => item.Category == category && item.From == from && item.To == to);
        _unitSearchHistory.Insert(0, new UnitConversionRecent
        {
            Category = category,
            Value = value,
            InputText = input,
            From = from,
            To = to,
            Result = result
        });
        int categoryCount = 0;
        for (int index = 0; index < _unitSearchHistory.Count; index++)
        {
            if (_unitSearchHistory[index].Category != category) continue;
            if (++categoryCount > 5) _unitSearchHistory.RemoveAt(index--);
        }
    }

    void UnitsSaveRecent_Click(object sender, RoutedEventArgs e)
    {
        if (UnitOutput.Text is "—" or "Loading…" ||
            UnitCategoryCombo.SelectedItem is not string category ||
            UnitFromCombo.SelectedItem is not string selectedFrom ||
            UnitToCombo.SelectedItem is not string selectedTo)
            return;

        string from = UnitCode(category, selectedFrom);
        string to = UnitCode(category, selectedTo);
        bool numeric = double.TryParse(UnitInput.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value);
        if (category == "Number Bases")
        {
            if (!TryParseInteger(UnitInput.Text, from, out BigInteger integer)) return;
            value = (double)integer;
        }
        else if (!numeric || !double.IsFinite(value)) return;

        _unitRecents.RemoveAll(recent => recent.Category == category &&
            string.Equals(string.IsNullOrWhiteSpace(recent.InputText) ? recent.Value.ToString("0.###", CultureInfo.InvariantCulture) : recent.InputText,
                UnitInput.Text.Trim(), StringComparison.OrdinalIgnoreCase) && recent.From == from && recent.To == to);
        _unitRecents.Insert(0, new UnitConversionRecent
        {
            Category = category,
            Value = value,
            InputText = UnitInput.Text.Trim(),
            From = from,
            To = to,
            Result = UnitOutput.Text
        });
        if (_unitRecents.Count > 3) _unitRecents.RemoveAt(_unitRecents.Count - 1);
        SaveUnitRecents();
        UpdateUnitRecents();
    }

    void SaveUnitRecents()
    {
        _st.UnitRecents = _unitRecents.ToList();
        _st.Save();
    }

    void UpdateUnitRecents()
    {
        UnitRecentPanel.Children.Clear();
        UnitRecentClearButton.IsEnabled = _unitRecents.Count > 0;
        if (_unitRecents.Count == 0)
        {
            UnitRecentPanel.Children.Add(new TextBlock
            {
                Text = "No saved conversions",
                FontSize = 13,
                Foreground = Br("#70727D"),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }
        foreach (UnitConversionRecent recent in _unitRecents)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new TextBlock
            {
                Text = $"{(recent.Category == "Number Bases" && !string.IsNullOrWhiteSpace(recent.InputText) ? recent.InputText : recent.Value.ToString("0.###", CultureInfo.InvariantCulture))} {recent.From} → {recent.Result} {recent.To}",
                FontSize = 13,
                Foreground = Br("#A3A5B1"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Tag = recent,
                ToolTip = "Click to restore this conversion"
            };
            label.MouseLeftButtonUp += UnitRecent_Click;
            row.Children.Add(label);
            var deleteButton = new Button
            {
                Content = "×",
                Style = (Style)FindResource("Pill"),
                FontSize = 14,
                Padding = new Thickness(7, 0, 7, 1),
                Margin = new Thickness(4, 0, 0, 0),
                Tag = recent,
                ToolTip = "Delete this conversion"
            };
            deleteButton.Click += UnitRecentDelete_Click;
            Grid.SetColumn(deleteButton, 1);
            row.Children.Add(deleteButton);
            UnitRecentPanel.Children.Add(row);
        }
    }

    void UnitRecent_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBlock { Tag: UnitConversionRecent recent } ||
            !UnitChoices.ContainsKey(recent.Category)) return;

        UnitCategoryCombo.SelectedItem = recent.Category;
        ConfigureUnitChoices(recent.Category);
        UnitInput.Text = !string.IsNullOrWhiteSpace(recent.InputText)
            ? recent.InputText
            : recent.Value.ToString("0.###", CultureInfo.InvariantCulture);
        SetUnitSelection(UnitFromCombo, recent.Category, recent.From);
        SetUnitSelection(UnitToCombo, recent.Category, recent.To);
        UpdateUnits();
        e.Handled = true;
    }

    void UnitRecentDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: UnitConversionRecent recent })
        {
            _unitRecents.Remove(recent);
            SaveUnitRecents();
            UpdateUnitRecents();
        }
    }

    void UnitRecentClear_Click(object sender, RoutedEventArgs e)
    {
        _unitRecents.Clear();
        SaveUnitRecents();
        UpdateUnitRecents();
    }

    async void RatesRefresh_Click(object sender, RoutedEventArgs e) => await LoadRates(forceRefresh: true);

    Task LoadRates(bool forceRefresh = false)
    {
        if (_ratesTask is { IsCompleted: false }) return _ratesTask;
        if (!forceRefresh && _lastRatesFetchStartedUtc != default &&
            DateTime.UtcNow - _lastRatesFetchStartedUtc < TimeSpan.FromHours(1))
            return Task.CompletedTask;
        _lastRatesFetchStartedUtc = DateTime.UtcNow;
        _ratesError = null;
        _ratesTask = LoadRatesCore();
        if (IsLoaded && UnitRateStatus != null) UpdateUnits();
        return _ratesTask;
    }

    async Task LoadRatesCore()
    {
        var ratesTask = FetchLiveRates();
        var namesTask = FetchCurrencyNames();
        await Task.WhenAll(ratesTask, namesTask);

        var (liveRates, updatedAt, rateError) = await ratesTask;
        var (liveNames, namesError) = await namesTask;
        if (liveNames != null)
        {
            foreach (var (code, name) in liveNames) _currencyNames[code] = name;
            _currencyNames["USD"] = "US Dollar";
            _currencyNames["INR"] = "Indian Rupee";
            _currencyNames["LKR"] = "Sri Lankan Rupee";
            _currencyNames["EUR"] = "Euro";
            _currencyNames["GBP"] = "British Pound";
            _currencyNames["JPY"] = "Japanese Yen";
            EnsureCurrencyNamesForRates(liveRates?.Keys);
            if (UnitCategoryCombo.SelectedItem as string == "Currency") RefreshCurrencyComboChoices();
        }

        if (liveRates != null)
        {
            _rates = liveRates;
            _ratesUpdatedAt = updatedAt;
            _ratesFetchedAt = DateTime.Now;
            _ratesAreLive = true;
            _ratesError = null;
            _st.CurrencyRates = new Dictionary<string, double>(liveRates, StringComparer.OrdinalIgnoreCase);
            _st.CurrencyRatesUpdatedAt = _ratesUpdatedAt;
            _st.Save();
        }
        else
        {
            _ratesAreLive = false;
            _ratesError = rateError;
        }

        if (_rates != null) EnsureCurrencyNamesForRates(_rates.Keys);
        if (namesError != null && liveNames == null && rateError == null)
            _ratesError = $"Currency names could not refresh: {namesError}";
        SaveRatesCache();
        if (IsLoaded && UnitRateStatus != null) UpdateUnits();
    }

    async Task<(Dictionary<string, double>? Rates, DateTime UpdatedAt, string? Error)> FetchLiveRates()
    {
        try
        {
            string response = await Http.GetStringAsync("https://open.er-api.com/v6/latest/USD");
            using JsonDocument document = JsonDocument.Parse(response);
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("result", out JsonElement result) || result.GetString() != "success")
                throw new JsonException("The live rates service returned an unsuccessful response.");
            if (!root.TryGetProperty("rates", out JsonElement rateValues) || rateValues.ValueKind != JsonValueKind.Object)
                throw new JsonException("The live rates response did not contain a rate table.");
            var rates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty rate in rateValues.EnumerateObject())
                if (rate.Value.TryGetDouble(out double value) && double.IsFinite(value) && value > 0)
                    rates[rate.Name.ToUpperInvariant()] = value;
            if (!rates.ContainsKey("USD")) throw new JsonException("The response did not include USD rates.");
            DateTime updatedAt = DateTime.Now;
            if (root.TryGetProperty("time_last_update_unix", out JsonElement timestamp) && timestamp.TryGetInt64(out long unixTime))
                updatedAt = DateTimeOffset.FromUnixTimeSeconds(unixTime).LocalDateTime;
            return (rates, updatedAt, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException or IOException or ArgumentOutOfRangeException)
        {
            return (null, default, ex.Message);
        }
    }

    async Task<(Dictionary<string, string>? Names, string? Error)> FetchCurrencyNames()
    {
        try
        {
            string response = await Http.GetStringAsync("https://staticdata.dev/v1/currencies.json");
            using JsonDocument document = JsonDocument.Parse(response);
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement currency in document.RootElement.EnumerateArray())
            {
                if (!currency.TryGetProperty("code", out JsonElement codeElement) ||
                    !currency.TryGetProperty("name", out JsonElement nameElement)) continue;
                string? code = codeElement.GetString();
                string? name = nameElement.GetString();
                if (code?.Length == 3 && !string.IsNullOrWhiteSpace(name)) names[code.ToUpperInvariant()] = name.Trim();
            }
            if (names.Count < 100) throw new JsonException("The currency catalogue was incomplete.");
            return (names, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException or IOException)
        {
            return (null, ex.Message);
        }
    }

    void EnsureCurrencyNamesForRates(IEnumerable<string>? codes)
    {
        if (codes == null) return;
        foreach (string code in codes)
        {
            if (_currencyNames.ContainsKey(code)) continue;
            _currencyNames[code] = $"{code.ToUpperInvariant()} Currency";
        }
        if (UnitCategoryCombo?.SelectedItem as string == "Currency") RefreshCurrencyComboChoices();
    }

    void RememberCurrencyCode(string code)
    {
        if (code.Length != 3 || !code.All(char.IsLetter)) return;
        int existingIndex = _recentCurrencyCodes.FindIndex(recent => string.Equals(recent, code, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0) _recentCurrencyCodes.RemoveAt(existingIndex);
        _recentCurrencyCodes.Insert(0, code.ToUpperInvariant());
        if (_recentCurrencyCodes.Count > 12) _recentCurrencyCodes.RemoveAt(_recentCurrencyCodes.Count - 1);
    }

    static double ToC(double v, string u) => u == "c" ? v : u == "f" ? (v - 32) * 5 / 9 : v - 273.15;
    static double FromC(double x, string u) => u == "c" ? x : u == "f" ? x * 9 / 5 + 32 : x + 273.15;

    // =====================================================
    // Weather (Open-Meteo, 7-day, atomic cache + offline fallback)
    // =====================================================
    bool _weatherLoaded, _weatherLoading;
    int _weatherRequestId, _weatherView;
    WeatherSnapshot? _weatherSnapshot;
    static readonly string WeatherCachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch", "weather-cache.json");
    static readonly System.Text.Json.JsonSerializerOptions WeatherJsonOptions = new() { WriteIndented = true };

    sealed record WeatherHour(DateTime Time, double TemperatureC, int Code, int PrecipChance = -1);
    sealed record WeatherDay(DateTime Date, double LowC, double HighC, int Code, string Sunrise, string Sunset, int PrecipChance, double UvIndexMax = -1);
    sealed record WeatherSnapshot(
        string City, double TemperatureC, double FeelsLikeC, double Humidity, double WindKmh,
        int Code, bool IsDay, double TodayHighC, double TodayLowC, DateTime Updated,
        IReadOnlyList<WeatherHour> Hours, IReadOnlyList<WeatherDay> Days,
        double UvIndexMax = -1, double PressureHpa = -1);
    bool _weatherFromCache;

    void SaveWeatherCache(WeatherSnapshot snapshot)
    {
        string? temporaryPath = null;
        try
        {
            string directory = Path.GetDirectoryName(WeatherCachePath)!;
            Directory.CreateDirectory(directory);
            temporaryPath = Path.Combine(directory, $"weather-cache.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporaryPath, System.Text.Json.JsonSerializer.Serialize(snapshot, WeatherJsonOptions));
            if (File.Exists(WeatherCachePath)) File.Replace(temporaryPath, WeatherCachePath, null);
            else File.Move(temporaryPath, WeatherCachePath);
            temporaryPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            Debug.WriteLine($"Weather cache save failed: {ex.Message}");
        }
        finally
        {
            if (temporaryPath != null) try { File.Delete(temporaryPath); } catch { }
        }
    }

    WeatherSnapshot? LoadWeatherCache(string city)
    {
        try
        {
            if (!File.Exists(WeatherCachePath)) return null;
            WeatherSnapshot? cached = System.Text.Json.JsonSerializer.Deserialize<WeatherSnapshot>(File.ReadAllText(WeatherCachePath), WeatherJsonOptions);
            if (cached == null) return null;
            if (!string.Equals(cached.City, city, StringComparison.OrdinalIgnoreCase)) return null;
            var hours = cached.Hours ?? Array.Empty<WeatherHour>();
            var days = cached.Days ?? Array.Empty<WeatherDay>();
            if (hours.Count == 0 || days.Count == 0) return null;
            return cached with { Hours = hours, Days = days };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            Debug.WriteLine($"Weather cache load failed: {ex.Message}");
            return null;
        }
    }

    void WeatherGo_Click(object sender, RoutedEventArgs e)
    {
        ApplyWeatherCity(CityBox.Text.Trim());
    }

    void ApplyWeatherCity(string city)
    {
        if (string.IsNullOrWhiteSpace(city)) return;
        city = city.Trim();
        _st.City = city;
        // Update recent list (most recent first, max 6, unique).
        _st.WeatherRecentCities.RemoveAll(c => c.Equals(city, StringComparison.OrdinalIgnoreCase));
        _st.WeatherRecentCities.Insert(0, city);
        if (_st.WeatherRecentCities.Count > 6) _st.WeatherRecentCities.RemoveRange(6, _st.WeatherRecentCities.Count - 6);
        _st.Save();
        WeatherCityName.Text = city;
        CityBox.Visibility = Visibility.Collapsed;
        WeatherGoBtn.Visibility = Visibility.Collapsed;
        WeatherChangeCityBtn.Visibility = Visibility.Visible;
        WeatherCityChipsPanel.Visibility = Visibility.Collapsed;
        _weatherLoaded = false;
        _weatherSnapshot = null;
        _weatherFromCache = false;
        _ = LoadWeather();
    }

    void WeatherChangeCity_Click(object sender, RoutedEventArgs e)
    {
        CityBox.Text = _st.City;
        CityBox.Visibility = Visibility.Visible;
        WeatherGoBtn.Visibility = Visibility.Visible;
        WeatherChangeCityBtn.Visibility = Visibility.Collapsed;
        RebuildWeatherCityChips();
        WeatherCityChipsPanel.Visibility = Visibility.Visible;
        CityBox.Focus();
        CityBox.SelectAll();
    }

    void RebuildWeatherCityChips()
    {
        WeatherCityChipsPanel.Children.Clear();
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddChip(string label, string city, bool pinned)
        {
            if (string.IsNullOrWhiteSpace(city) || !shown.Add(city)) return;
            bool isCurrent = city.Equals(_st.City, StringComparison.OrdinalIgnoreCase);
            var chip = new Button
            {
                Content = pinned ? $"📌 {label}" : label,
                Tag = city,
                Style = (Style)FindResource("Pill"),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 5, 4),
                FontSize = 11,
                Background = isCurrent ? Br("#343640") : Br("#1A1B22"),
                ToolTip = pinned ? $"Pinned city: {city}" : $"Recent city: {city}"
            };
            chip.Click += WeatherCityChip_Click;
            chip.MouseRightButtonUp += WeatherCityChip_PinToggle;
            WeatherCityChipsPanel.Children.Add(chip);
        }

        // Pinned first (Palampiddi always offered; keep the user's current city pinned too if it's Palampiddy).
        foreach (string pinnedCity in _st.WeatherPinnedCities) AddChip(pinnedCity, pinnedCity, pinned: true);
        if (!string.IsNullOrWhiteSpace(_st.City) && _st.City.Contains("palampid", StringComparison.OrdinalIgnoreCase))
            AddChip(_st.City, _st.City, pinned: true);
        foreach (string recentCity in _st.WeatherRecentCities) AddChip(recentCity, recentCity, pinned: false);
        if (WeatherCityChipsPanel.Children.Count == 0)
            WeatherCityChipsPanel.Children.Add(new TextBlock
            {
                Text = "No recent cities yet — right-click a chip to pin.",
                FontSize = 11,
                Foreground = Br("#8C8E9A"),
                Margin = new Thickness(2, 3, 0, 0)
            });
    }

    void WeatherCityChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string city })
            ApplyWeatherCity(city);
    }

    void WeatherCityChip_PinToggle(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button { Tag: string city }) return;
        e.Handled = true;
        int idx = _st.WeatherPinnedCities.FindIndex(c => c.Equals(city, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _st.WeatherPinnedCities.RemoveAt(idx);
        else _st.WeatherPinnedCities.Insert(0, city);
        _st.Save();
        RebuildWeatherCityChips();
    }

    void WeatherRefresh_Click(object sender, RoutedEventArgs e)
    {
        _weatherLoaded = false;
        _ = LoadWeather();
    }

    void WeatherUnit_Click(object sender, RoutedEventArgs e)
    {
        _st.WeatherFahrenheit = !_st.WeatherFahrenheit;
        _st.Save();
        WeatherUnitBtn.Content = _st.WeatherFahrenheit ? "°F" : "°C";
        RenderWeather();
    }

    void WeatherView_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && int.TryParse(button.Tag?.ToString(), out int view))
            SetWeatherView(view);
    }

    void SetWeatherView(int view)
    {
        _weatherView = Math.Clamp(view, 0, 2);
        HourlyWeatherPanel.Visibility = _weatherView == 0 ? Visibility.Visible : Visibility.Collapsed;
        FiveDayWeatherPanel.Visibility = _weatherView == 1 ? Visibility.Visible : Visibility.Collapsed;
        WeatherDetailsScroll.Visibility = _weatherView == 2 ? Visibility.Visible : Visibility.Collapsed;

        var tabs = new[] { WeatherHourlyTab, WeatherFiveDayTab, WeatherDetailsTab };
        for (int i = 0; i < tabs.Length; i++)
        {
            bool selected = i == _weatherView;
            tabs[i].Background = selected ? (Brush)Resources["Accent"] : Br("#1A1B22");
            tabs[i].Foreground = selected ? Brushes.Black : Br("#E6E7EE");
        }
    }

    static string WeatherName(int c) => c switch
    {
        0 => "Clear",
        1 or 2 or 3 => "Partly cloudy",
        45 or 48 => "Fog",
        >= 51 and <= 57 => "Drizzle",
        >= 61 and <= 67 => "Rain",
        >= 71 and <= 77 => "Snow",
        >= 80 and <= 82 => "Showers",
        >= 95 => "Thunderstorm",
        _ => "Unknown"
    };

    static string WeatherGlyph(int code, bool isDay = true) => code switch
    {
        0 => isDay ? "☀" : "☾",
        1 or 2 => isDay ? "🌤" : "☁",
        3 => "☁",
        45 or 48 => "🌫",
        >= 51 and <= 57 => "🌦",
        >= 61 and <= 67 => "🌧",
        >= 71 and <= 77 => "❄",
        >= 80 and <= 82 => "🌧",
        >= 95 => "⛈",
        _ => "☁"
    };

    string FormatTemperature(double celsius)
    {
        double value = _st.WeatherFahrenheit ? celsius * 9 / 5 + 32 : celsius;
        return $"{Math.Round(value):0}°";
    }

    static DateTime ParseWeatherTime(JsonElement value) =>
        DateTime.Parse(value.GetString() ?? "", CultureInfo.InvariantCulture);

    async Task LoadWeather()
    {
        int requestId = ++_weatherRequestId;
        _weatherLoading = true;
        var city = _st.City.Trim();
        if (string.IsNullOrWhiteSpace(city))
        {
            _weatherLoading = false;
            _weatherLoaded = false;
            _weatherSnapshot = null;
            WeatherCityName.Text = "Choose a city";
            WeatherCurrentIcon.Text = "☀";
            WeatherCurrentTemp.Text = "--°";
            WeatherConditionText.Text = "Choose a city to see the forecast";
            WeatherRangeText.Text = "H --° · L --°";
            WeatherUpdatedText.Text = "Weather data by Open-Meteo";
            HomeWeatherIcon.Text = "☁";
            HomeWeatherCity.Text = "Choose a city";
            HomeWeatherCondition.Text = "Set a city to see live weather";
            HomeWeatherTemp.Text = "--°";
            HomeWeatherRange.Text = "H --° · L --°";
            HourlyWeatherPanel.Children.Clear();
            FiveDayWeatherPanel.Children.Clear();
            return;
        }

        // Offline fallback: show the last atomically cached snapshot for this city immediately.
        if (_weatherSnapshot == null && LoadWeatherCache(city) is { } cached)
        {
            _weatherSnapshot = cached;
            _weatherLoaded = true;
            _weatherFromCache = true;
            RenderWeather();
        }

        WeatherCityName.Text = city;
        WeatherUpdatedText.Text = "Updating live forecast...";
        HomeWeatherCity.Text = city;
        HomeWeatherCondition.Text = "Updating forecast...";
        if (_weatherSnapshot == null)
        {
            HomeWeatherIcon.Text = "☁";
            HomeWeatherTemp.Text = "--°";
            HomeWeatherRange.Text = "Loading forecast...";
        }
        try
        {
            var g = await Http.GetStringAsync("https://geocoding-api.open-meteo.com/v1/search?count=1&name=" + Uri.EscapeDataString(city));
            using var gd = JsonDocument.Parse(g);
            if (requestId != _weatherRequestId) return;
            if (!gd.RootElement.TryGetProperty("results", out var rs) || rs.GetArrayLength() == 0)
            {
                _weatherLoaded = false;
                _weatherSnapshot = null;
                WeatherConditionText.Text = "City not found";
                WeatherCurrentTemp.Text = "--°";
                WeatherUpdatedText.Text = "Try another city name";
                HomeWeatherIcon.Text = "☁";
                HomeWeatherCondition.Text = "City not found";
                HomeWeatherTemp.Text = "--°";
                HomeWeatherRange.Text = "Check the city in Weather";
                HourlyWeatherPanel.Children.Clear();
                FiveDayWeatherPanel.Children.Clear();
                return;
            }

            var r = rs[0];
            double lat = r.GetProperty("latitude").GetDouble(), lon = r.GetProperty("longitude").GetDouble();
            string name = r.GetProperty("name").GetString() ?? city;
            var url = FormattableString.Invariant(
                $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&current=temperature_2m,apparent_temperature,relative_humidity_2m,wind_speed_10m,weather_code,is_day,pressure_msl&hourly=temperature_2m,weather_code,precipitation_probability&daily=temperature_2m_max,temperature_2m_min,weather_code,sunrise,sunset,precipitation_probability_max,uv_index_max&forecast_days=7&timezone=auto");
            var w = await Http.GetStringAsync(url);
            using var wd = JsonDocument.Parse(w);
            if (requestId != _weatherRequestId) return;
            var cur = wd.RootElement.GetProperty("current");
            var hourly = wd.RootElement.GetProperty("hourly");
            var daily = wd.RootElement.GetProperty("daily");

            var hourlyTimes = hourly.GetProperty("time").EnumerateArray().Select(ParseWeatherTime).ToArray();
            var hourlyTemps = hourly.GetProperty("temperature_2m").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            var hourlyCodes = hourly.GetProperty("weather_code").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            int[] hourlyPrecip = hourly.TryGetProperty("precipitation_probability", out var hourlyPrecipElement)
                ? hourlyPrecipElement.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? (int)Math.Round(x.GetDouble()) : -1).ToArray()
                : Array.Empty<int>();
            int hourCount = Math.Min(hourlyTimes.Length, Math.Min(hourlyTemps.Length, hourlyCodes.Length));
            var hours = Enumerable.Range(0, hourCount)
                .Select(i => new WeatherHour(hourlyTimes[i], hourlyTemps[i], hourlyCodes[i], i < hourlyPrecip.Length ? hourlyPrecip[i] : -1)).ToArray();

            var dailyTimes = daily.GetProperty("time").EnumerateArray().Select(ParseWeatherTime).ToArray();
            var dailyLows = daily.GetProperty("temperature_2m_min").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            var dailyHighs = daily.GetProperty("temperature_2m_max").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            var dailyCodes = daily.GetProperty("weather_code").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var sunrises = daily.GetProperty("sunrise").EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
            var sunsets = daily.GetProperty("sunset").EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
            int[] precipChances = daily.TryGetProperty("precipitation_probability_max", out var precipElement)
                ? precipElement.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? (int)Math.Round(x.GetDouble()) : -1).ToArray()
                : Array.Empty<int>();
            double[] uvIndexes = daily.TryGetProperty("uv_index_max", out var uvElement)
                ? uvElement.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetDouble() : -1).ToArray()
                : Array.Empty<double>();
            int dayCount = new[] { dailyTimes.Length, dailyLows.Length, dailyHighs.Length, dailyCodes.Length, sunrises.Length, sunsets.Length }.Min();
            var days = Enumerable.Range(0, dayCount)
                .Select(i => new WeatherDay(dailyTimes[i], dailyLows[i], dailyHighs[i], dailyCodes[i], sunrises[i], sunsets[i],
                    i < precipChances.Length ? precipChances[i] : -1,
                    i < uvIndexes.Length ? uvIndexes[i] : -1))
                .ToArray();

            int currentCode = cur.GetProperty("weather_code").GetInt32();
            _weatherSnapshot = new WeatherSnapshot(
                name,
                cur.GetProperty("temperature_2m").GetDouble(),
                cur.GetProperty("apparent_temperature").GetDouble(),
                cur.GetProperty("relative_humidity_2m").GetDouble(),
                cur.GetProperty("wind_speed_10m").GetDouble(),
                currentCode,
                cur.GetProperty("is_day").GetInt32() == 1,
                daily.GetProperty("temperature_2m_max")[0].GetDouble(),
                daily.GetProperty("temperature_2m_min")[0].GetDouble(),
                ParseWeatherTime(cur.GetProperty("time")),
                hours,
                days,
                days.Length > 0 ? days[0].UvIndexMax : -1,
                cur.TryGetProperty("pressure_msl", out var pressureElement) && pressureElement.ValueKind == JsonValueKind.Number ? pressureElement.GetDouble() : -1);
            WeatherCityName.Text = name;
            _weatherLoaded = true;
            _weatherFromCache = false;
            SaveWeatherCache(_weatherSnapshot);
            RenderWeather();
        }
        catch
        {
            if (requestId != _weatherRequestId) return;
            _weatherLoaded = false;
            // Offline fallback: keep showing cached data if we have it for this city.
            if (LoadWeatherCache(city) is { } offlineCached)
            {
                _weatherSnapshot = offlineCached;
                _weatherLoaded = true;
                _weatherFromCache = true;
                RenderWeather();
                return;
            }
            _weatherSnapshot = null;
            WeatherConditionText.Text = "Could not load weather";
            WeatherCurrentTemp.Text = "--°";
            WeatherRangeText.Text = "Check your internet connection";
            WeatherUpdatedText.Text = "Weather data by Open-Meteo";
            HomeWeatherIcon.Text = "☁";
            HomeWeatherCondition.Text = "Weather unavailable";
            HomeWeatherTemp.Text = "--°";
            HomeWeatherRange.Text = "Check your internet connection";
            HourlyWeatherPanel.Children.Clear();
            FiveDayWeatherPanel.Children.Clear();
        }
        finally
        {
            if (requestId == _weatherRequestId) _weatherLoading = false;
        }
    }

    void RenderWeather()
    {
        if (_weatherSnapshot is not { } weather) return;

        WeatherCurrentIcon.Text = WeatherGlyph(weather.Code, weather.IsDay);
        WeatherCurrentTemp.Text = FormatTemperature(weather.TemperatureC);
        WeatherConditionText.Text = WeatherName(weather.Code);
        WeatherRangeText.Text = $"H {FormatTemperature(weather.TodayHighC)} · L {FormatTemperature(weather.TodayLowC)}";
        WeatherUpdatedText.Text = _weatherFromCache
            ? $"Offline · cached {weather.Updated:HH:mm}\nWeather data by Open-Meteo"
            : $"Updated {weather.Updated:HH:mm}\nWeather data by Open-Meteo";
        WeatherCacheStatusText.Text = _weatherFromCache
            ? $"⚠ Offline — showing cached data from {weather.Updated.ToString("d MMM", CultureInfo.InvariantCulture)} {weather.Updated:HH:mm}"
            : "";
        WeatherCacheStatusText.Visibility = _weatherFromCache ? Visibility.Visible : Visibility.Collapsed;
        HomeWeatherIcon.Text = WeatherGlyph(weather.Code, weather.IsDay);
        HomeWeatherCity.Text = weather.City;
        HomeWeatherCondition.Text = WeatherName(weather.Code);
        HomeWeatherTemp.Text = FormatTemperature(weather.TemperatureC);
        HomeWeatherRange.Text = $"H {FormatTemperature(weather.TodayHighC)} · L {FormatTemperature(weather.TodayLowC)}";

        // Hourly window from "now" onward.
        int start = weather.Hours.ToList().FindIndex(h => h.Time >= weather.Updated);
        if (start < 0) start = 0;
        var upcomingHours = weather.Hours.Skip(start).Take(6).ToList();

        // ---- Rain alerts (>= 80% precipitation probability) ----
        WeatherHour? rainyHour = upcomingHours.FirstOrDefault(h => h.PrecipChance >= 80);
        WeatherDay? rainyDay = weather.Days.Skip(1).FirstOrDefault(d => d.PrecipChance >= 80);
        if (rainyHour != null || rainyDay != null)
        {
            var parts = new List<string>();
            if (rainyHour != null)
                parts.Add($"Rain likely around {rainyHour.Time:HH:mm} ({rainyHour.PrecipChance}%)");
            if (rainyDay != null)
                parts.Add($"{rainyDay.Date:ddd} up to {rainyDay.PrecipChance}%");
            string line = "☔ " + string.Join("  ·  ", parts);
            WeatherRainAlertText.Text = line;
            WeatherRainAlertBar.Visibility = Visibility.Visible;
            string badge = rainyHour != null ? $"☔ {rainyHour.PrecipChance}% rain" : $"☔ {rainyDay!.PrecipChance}% rain";
            WeatherRainBadgeText.Text = badge;
            WeatherRainBadge.Visibility = Visibility.Visible;
        }
        else
        {
            WeatherRainAlertBar.Visibility = Visibility.Collapsed;
            WeatherRainBadge.Visibility = Visibility.Collapsed;
        }

        // ---- Hourly cards with precipitation % ----
        HourlyWeatherPanel.Children.Clear();
        for (int i = 0; i < upcomingHours.Count; i++)
        {
            var hour = upcomingHours[i];
            AddWeatherCard(HourlyWeatherPanel, i == 0 ? "Now" : hour.Time.ToString("HH:mm"),
                WeatherGlyph(hour.Code), FormatTemperature(hour.TemperatureC),
                tertiary: hour.PrecipChance >= 0 ? $"💧{hour.PrecipChance}%" : null);
        }

        // ---- 7-day cards ----
        FiveDayWeatherPanel.Children.Clear();
        for (int i = 0; i < Math.Min(weather.Days.Count, 7); i++)
        {
            var day = weather.Days[i];
            AddWeatherCard(FiveDayWeatherPanel, i == 0 ? "Today" : day.Date.ToString("ddd"),
                WeatherGlyph(day.Code), FormatTemperature(day.HighC), FormatTemperature(day.LowC),
                day.PrecipChance >= 0 ? $"💧{day.PrecipChance}%" : null);
        }

        RenderWeatherDetails(weather);
    }

    void RenderWeatherDetails(WeatherSnapshot weather)
    {
        WeatherDetailsTiles.Children.Clear();
        string? firstDaySunrise = weather.Days.FirstOrDefault()?.Sunrise.Split('T').LastOrDefault();
        string? firstDaySunset = weather.Days.FirstOrDefault()?.Sunset.Split('T').LastOrDefault();

        AddWeatherTile("FEELS LIKE", FormatTemperature(weather.FeelsLikeC));
        AddWeatherTile("HUMIDITY", $"{weather.Humidity:0}%");
        AddWeatherTile("WIND", $"{weather.WindKmh:0.#} km/h");
        AddWeatherTile("SUNRISE", firstDaySunrise ?? "--");
        AddWeatherTile("SUNSET", firstDaySunset ?? "--");
        if (weather.UvIndexMax >= 0)
            AddWeatherTile("UV INDEX", $"{weather.UvIndexMax:0.#}");
        if (weather.PressureHpa > 0)
            AddWeatherTile("PRESSURE", $"{weather.PressureHpa:0} hPa");
        if (weather.UvIndexMax < 0 && weather.PressureHpa <= 0)
            AddWeatherTile("PRECIP", weather.Days.FirstOrDefault() is { PrecipChance: >= 0 } d0 ? $"{d0.PrecipChance}%" : "--");

        // Daylight progress bar between today's sunrise and sunset.
        WeatherSunriseText.Text = $"Sunrise {firstDaySunrise ?? "--"}";
        WeatherSunsetText.Text = $"Sunset {firstDaySunset ?? "--"}";
        if (DateTime.TryParse(weather.Days.FirstOrDefault()?.Sunrise, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime sunrise) &&
            DateTime.TryParse(weather.Days.FirstOrDefault()?.Sunset, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime sunset) &&
            sunset > sunrise)
        {
            DateTime now = DateTime.Now;
            double fraction = Math.Clamp((now - sunrise).TotalMinutes / (sunset - sunrise).TotalMinutes, 0, 1);
            WeatherDaylightCaption.Text = now < sunrise ? "Daylight · before sunrise" : now > sunset ? "Daylight · after sunset" : $"Daylight · {Math.Round(fraction * 100):0}% elapsed";
            _weatherDaylightFraction = fraction;
            UpdateWeatherDaylightFill();
        }
        else
        {
            WeatherDaylightCaption.Text = "Daylight";
            _weatherDaylightFraction = 0;
            UpdateWeatherDaylightFill();
        }
    }

    double _weatherDaylightFraction;

    void UpdateWeatherDaylightFill()
    {
        if (WeatherDaylightFill?.Parent is not FrameworkElement track) return;
        WeatherDaylightFill.Width = Math.Max(0, track.ActualWidth * _weatherDaylightFraction);
    }

    void WeatherDaylightTrack_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateWeatherDaylightFill();

    void AddWeatherTile(string caption, string value)
    {
        var stack = new StackPanel { Margin = new Thickness(3) };
        stack.Children.Add(new TextBlock { Text = caption, FontSize = 9.5, Foreground = Br("#8C8E9A") });
        stack.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        WeatherDetailsTiles.Children.Add(new Border
        {
            Background = Br("#111216"),
            BorderBrush = Br("#1E2026"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(2),
            Child = stack
        });
    }

    static void AddWeatherCard(Panel panel, string label, string icon, string primary, string? secondary = null, string? tertiary = null)
    {
        var card = new StackPanel
        {
            Width = tertiary == null && secondary == null ? 50 : 52,
            Margin = new Thickness(2, 2, 2, 2),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        card.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = Br("#A3A5B1"),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        card.Children.Add(new TextBlock
        {
            Text = icon,
            FontSize = 20,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 5, 0, 3)
        });
        card.Children.Add(new TextBlock
        {
            Text = primary,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        if (secondary != null)
            card.Children.Add(new TextBlock
            {
                Text = secondary,
                FontSize = 11,
                Foreground = Br("#8C8E9A"),
                HorizontalAlignment = HorizontalAlignment.Center
            });
        if (tertiary != null)
            card.Children.Add(new TextBlock
            {
                Text = tertiary,
                FontSize = 10,
                Foreground = Br("#6E93C8"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 0)
            });
        panel.Children.Add(card);
    }

    static readonly (string City, string Country, string ZoneId, string Keywords)[] CuratedWorldCities =
    {
        ("Colombo", "Sri Lanka", "Sri Lanka Standard Time", "Western Province"),
        ("Chennai", "India", "India Standard Time", "Madras Tamil Nadu"),
        ("Mumbai", "India", "India Standard Time", "Bombay Maharashtra"),
        ("New Delhi", "India", "India Standard Time", "Delhi"),
        ("New York", "United States", "Eastern Standard Time", "USA NYC"),
        ("Toronto", "Canada", "Eastern Standard Time", "Ontario"),
        ("Washington, D.C.", "United States", "Eastern Standard Time", "USA"),
        ("Chicago", "United States", "Central Standard Time", "USA Illinois"),
        ("Dallas", "United States", "Central Standard Time", "USA Texas"),
        ("Denver", "United States", "Mountain Standard Time", "USA Colorado"),
        ("Los Angeles", "United States", "Pacific Standard Time", "USA California"),
        ("San Francisco", "United States", "Pacific Standard Time", "USA California"),
        ("Vancouver", "Canada", "Pacific Standard Time", "British Columbia"),
        ("Mexico City", "Mexico", "Central Standard Time (Mexico)", "Ciudad de Mexico"),
        ("Honolulu", "United States", "Hawaiian Standard Time", "Hawaii USA"),
        ("Anchorage", "United States", "Alaskan Standard Time", "Alaska USA"),
        ("London", "United Kingdom", "GMT Standard Time", "England Britain UK"),
        ("Dublin", "Ireland", "GMT Standard Time", "Eire"),
        ("Lisbon", "Portugal", "GMT Standard Time", "Europe"),
        ("Paris", "France", "Romance Standard Time", "Europe"),
        ("Berlin", "Germany", "W. Europe Standard Time", "Europe"),
        ("Amsterdam", "Netherlands", "W. Europe Standard Time", "Europe Holland"),
        ("Rome", "Italy", "W. Europe Standard Time", "Europe"),
        ("Madrid", "Spain", "Romance Standard Time", "Europe"),
        ("Zurich", "Switzerland", "W. Europe Standard Time", "Europe"),
        ("Vienna", "Austria", "W. Europe Standard Time", "Europe"),
        ("Stockholm", "Sweden", "W. Europe Standard Time", "Europe"),
        ("Helsinki", "Finland", "FLE Standard Time", "Europe"),
        ("Athens", "Greece", "GTB Standard Time", "Europe"),
        ("Kyiv", "Ukraine", "FLE Standard Time", "Kiev Europe"),
        ("Istanbul", "Türkiye", "Turkey Standard Time", "Turkey Europe Asia"),
        ("Moscow", "Russia", "Russian Standard Time", "Moskva"),
        ("Reykjavik", "Iceland", "Greenwich Standard Time", "Europe"),
        ("Dubai", "United Arab Emirates", "Arabian Standard Time", "UAE"),
        ("Riyadh", "Saudi Arabia", "Arab Standard Time", "KSA"),
        ("Doha", "Qatar", "Arab Standard Time", "Middle East"),
        ("Jerusalem", "Israel", "Israel Standard Time", "Tel Aviv"),
        ("Cairo", "Egypt", "Egypt Standard Time", "Africa"),
        ("Nairobi", "Kenya", "E. Africa Standard Time", "Africa"),
        ("Johannesburg", "South Africa", "South Africa Standard Time", "Cape Town Africa"),
        ("Lagos", "Nigeria", "W. Central Africa Standard Time", "Africa"),
        ("Karachi", "Pakistan", "Pakistan Standard Time", "Islamabad"),
        ("Dhaka", "Bangladesh", "Bangladesh Standard Time", "Asia"),
        ("Kathmandu", "Nepal", "Nepal Standard Time", "Asia"),
        ("Tashkent", "Uzbekistan", "West Asia Standard Time", "Asia"),
        ("Bangkok", "Thailand", "SE Asia Standard Time", "Asia"),
        ("Jakarta", "Indonesia", "SE Asia Standard Time", "Asia"),
        ("Singapore", "Singapore", "Singapore Standard Time", "Asia"),
        ("Kuala Lumpur", "Malaysia", "Singapore Standard Time", "Asia"),
        ("Manila", "Philippines", "Singapore Standard Time", "Asia"),
        ("Hong Kong", "China", "China Standard Time", "Asia SAR"),
        ("Beijing", "China", "China Standard Time", "Peking Asia"),
        ("Shanghai", "China", "China Standard Time", "Asia"),
        ("Taipei", "Taiwan", "Taipei Standard Time", "Asia"),
        ("Tokyo", "Japan", "Tokyo Standard Time", "Asia"),
        ("Seoul", "South Korea", "Korea Standard Time", "Asia"),
        ("Sydney", "Australia", "AUS Eastern Standard Time", "New South Wales"),
        ("Melbourne", "Australia", "AUS Eastern Standard Time", "Victoria"),
        ("Brisbane", "Australia", "E. Australia Standard Time", "Queensland"),
        ("Perth", "Australia", "W. Australia Standard Time", "Western Australia"),
        ("Adelaide", "Australia", "Cen. Australia Standard Time", "South Australia"),
        ("Auckland", "New Zealand", "New Zealand Standard Time", "Wellington"),
        ("Suva", "Fiji", "Fiji Standard Time", "Pacific"),
        ("São Paulo", "Brazil", "E. South America Standard Time", "Sao Paulo Brasil"),
        ("Rio de Janeiro", "Brazil", "E. South America Standard Time", "Brasil"),
        ("Buenos Aires", "Argentina", "Argentina Standard Time", "South America"),
        ("Santiago", "Chile", "Pacific SA Standard Time", "South America"),
        ("Bogotá", "Colombia", "SA Pacific Standard Time", "Bogota South America"),
        ("Lima", "Peru", "SA Pacific Standard Time", "South America")
    };

    static string CleanTimeZoneName(TimeZoneInfo zone)
    {
        string name = string.IsNullOrWhiteSpace(zone.StandardName) ? zone.Id : zone.StandardName.Trim();
        if (name.Equals("Coordinated Universal Time", StringComparison.OrdinalIgnoreCase))
            return "UTC";
        if (name.EndsWith(" Standard Time", StringComparison.OrdinalIgnoreCase))
            name = name[..^" Standard Time".Length].Trim();
        else if (name.EndsWith(" Daylight Time", StringComparison.OrdinalIgnoreCase))
            name = name[..^" Daylight Time".Length].Trim();
        return string.IsNullOrWhiteSpace(name) ? zone.Id : name;
    }

    static bool MatchesClockSearch(WorldClockChoice item, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        string[] terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return terms.All(term => item.SearchText.Contains(term, StringComparison.CurrentCultureIgnoreCase));
    }

    void InitializeWorldClockChoices()
    {
        _worldClockChoices.Clear();
        DateTimeOffset now = DateTimeOffset.Now;
        var availableZones = TimeZoneInfo.GetSystemTimeZones();
        var zoneMap = availableZones.ToDictionary(zone => zone.Id, StringComparer.OrdinalIgnoreCase);
        var usedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var city in CuratedWorldCities)
        {
            if (!zoneMap.TryGetValue(city.ZoneId, out TimeZoneInfo? zone)) continue;
            string cityName = $"{city.City}, {city.Country}";
            string offsetText = $"UTC{FormatUtcOffset(zone.GetUtcOffset(now))}";
            string label = $"{cityName} · {offsetText}";
            if (!usedLabels.Add(label))
            {
                label = $"{cityName} ({zone.Id}) · {offsetText}";
                usedLabels.Add(label);
            }
            string toolTip = $"{cityName}\n{zone.DisplayName} · {offsetText}";
            string searchText = $"{cityName} {label} {offsetText} {city.Keywords} {zone.StandardName} {zone.DaylightName} {zone.DisplayName} {zone.Id}";
            _worldClockChoices.Add(new WorldClockChoice(label, city.ZoneId, searchText, toolTip, cityName));
        }

        foreach (TimeZoneInfo zone in availableZones)
        {
            string cleanName = CleanTimeZoneName(zone);
            string offsetText = $"UTC{FormatUtcOffset(zone.GetUtcOffset(now))}";
            string label = $"{cleanName} · {offsetText}";
            string cityName = cleanName;
            if (!usedLabels.Add(label))
            {
                cityName = $"{cleanName} ({zone.Id})";
                label = $"{cityName} · {offsetText}";
                usedLabels.Add(label);
            }
            string toolTip = $"{cleanName}\n{zone.DisplayName} · {offsetText}";
            string searchText = $"{cleanName} {label} {offsetText} {zone.StandardName} {zone.DaylightName} {zone.DisplayName} {zone.Id}";
            _worldClockChoices.Add(new WorldClockChoice(label, zone.Id, searchText, toolTip, cityName));
        }

        _worldClockChoices.Sort((left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(left.Label, right.Label));

        if (_st.WorldClockCities.Count == 0)
        {
            foreach (string id in _st.WorldClockIds.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                TimeZoneInfo? zone = availableZones.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (zone == null) continue;
                string cityName = CuratedWorldCities.FirstOrDefault(item => item.ZoneId.Equals(id, StringComparison.OrdinalIgnoreCase)).City;
                string label = string.IsNullOrWhiteSpace(cityName) ? CleanTimeZoneName(zone) : cityName;
                _st.WorldClockCities.Add(new WorldClockCity { Label = label, TimeZoneId = zone.Id });
            }
            if (_st.WorldClockCities.Count == 0)
            {
                TimeZoneInfo? colombo = availableZones.FirstOrDefault(zone => zone.Id == "Sri Lanka Standard Time");
                TimeZoneInfo? london = availableZones.FirstOrDefault(zone => zone.Id == "GMT Standard Time");
                if (colombo != null) _st.WorldClockCities.Add(new WorldClockCity { Label = "Colombo", TimeZoneId = colombo.Id });
                if (london != null) _st.WorldClockCities.Add(new WorldClockCity { Label = "London", TimeZoneId = london.Id });
            }
            _st.Save();
        }

        TimeZoneInfo localZone = TimeZoneInfo.Local;
        string localOffset = $"UTC{FormatUtcOffset(localZone.GetUtcOffset(now))}";
        var localChoice = new WorldClockChoice(
            "Local Time",
            "",
            $"local time system default reset {localZone.StandardName} {localZone.Id} {localOffset}",
            $"Local Time\n{localZone.StandardName} · {localOffset}",
            "Local Time");

        _worldClockReferences.Clear();
        _worldClockReferences.Add(localChoice);
        _worldClockReferences.AddRange(_worldClockChoices);

        _compareFromChoice = null;
        _compareToChoice = null;

        _updatingClockSearch = true;
        try
        {
            _clockCityView = new ListCollectionView(_worldClockChoices);
            ClockCityCombo.ItemsSource = _clockCityView;
            ClockCityCombo.SelectedIndex = -1;
            ClockCityCombo.Text = "";
            ClockCityCombo.Tag = "Search city or country...";
            ClockCityCombo.ToolTip = "Type to search a city, country, or time zone";

            _clockCompareFromView = new ListCollectionView(_worldClockChoices);
            ClockCompareFromCombo.ItemsSource = _clockCompareFromView;
            ClockCompareFromCombo.SelectedIndex = -1;
            ClockCompareFromCombo.Text = "";
            ClockCompareFromCombo.ToolTip = "Type to search a city, country, or time zone";

            _clockCompareToView = new ListCollectionView(_worldClockChoices);
            ClockCompareToCombo.ItemsSource = _clockCompareToView;
            ClockCompareToCombo.SelectedIndex = -1;
            ClockCompareToCombo.Text = "";
            ClockCompareToCombo.ToolTip = "Type to search a city, country, or time zone";
        }
        finally
        {
            _updatingClockSearch = false;
        }

        InitializeAlarms();
        UpdateClockFormatDisplay();
        ShowClockView(0);
    }

    void BuildWorldClockRows()
    {
        WorldClockList.Children.Clear();
        _worldClockLabels.Clear();
        foreach (WorldClockCity city in _st.WorldClockCities
                     .Where(item => !string.IsNullOrWhiteSpace(item.Label) && !string.IsNullOrWhiteSpace(item.TimeZoneId))
                     .GroupBy(item => item.Label, StringComparer.OrdinalIgnoreCase).Select(group => group.First()))
        {
            try { _ = TimeZoneInfo.FindSystemTimeZoneById(city.TimeZoneId); }
            catch (TimeZoneNotFoundException) { continue; }
            catch (InvalidTimeZoneException) { continue; }

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var infoPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
            infoPanel.Children.Add(new TextBlock
            {
                Text = city.Label,
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var zoneText = new TextBlock
            {
                FontSize = 10.5,
                Foreground = Br("#8C8E9A"),
                Margin = new Thickness(0, 1, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            infoPanel.Children.Add(zoneText);

            var badges = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
            var refBadge = new Border
            {
                Background = Br("#232632"),
                BorderBrush = Br("#3E4354"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 1, 5, 1),
                Visibility = Visibility.Collapsed,
                Child = new TextBlock
                {
                    Text = "REF",
                    FontSize = 9.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Br("#E6E7EE")
                }
            };
            badges.Children.Add(refBadge);
            infoPanel.Children.Add(badges);
            row.Children.Add(infoPanel);

            var timeText = new TextBlock
            {
                FontSize = 19,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right,
                Margin = new Thickness(6, 0, 6, 0)
            };
            Grid.SetColumn(timeText, 1);
            row.Children.Add(timeText);
            var removeButton = new Button
            {
                Content = "×",
                Tag = city.Label,
                Style = (Style)FindResource("Pill"),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(2, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Remove city"
            };
            removeButton.Click += ClockRemoveCity_Click;
            Grid.SetColumn(removeButton, 2);
            row.Children.Add(removeButton);
            var card = new Border
            {
                Background = Br("#111216"),
                BorderBrush = Br("#1E2026"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 7, 8, 7),
                Margin = new Thickness(0, 0, 0, 7),
                Child = row
            };
            WorldClockList.Children.Add(card);
            _worldClockLabels[city.Label] = (city.TimeZoneId, timeText, zoneText, refBadge, infoPanel);
        }

        if (_worldClockLabels.Count == 0)
            WorldClockList.Children.Add(new TextBlock
            {
                Text = "Add a city to see its local time.",
                FontSize = 13,
                Foreground = Br("#8C8E9A"),
                Margin = new Thickness(2, 8, 0, 0)
            });
        UpdateWorldClockPage();
    }

    void BuildCompareRows(DateTimeOffset now)
    {
        WorldClockList.Children.Clear();
        _worldClockLabels.Clear();
        _compareLabels.Clear();

        if (_compareFromChoice == null || _compareToChoice == null ||
            string.IsNullOrWhiteSpace(_compareFromChoice.TimeZoneId) ||
            string.IsNullOrWhiteSpace(_compareToChoice.TimeZoneId))
        {
            WorldClockList.Children.Add(new TextBlock
            {
                Text = "Select two cities from the dropdowns above to compare their times.",
                FontSize = 13,
                Foreground = Br("#8C8E9A"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 8, 0, 0)
            });
            return;
        }

        AddCompareRow(GetChoiceDisplayName(_compareFromChoice), _compareFromChoice.TimeZoneId);
        AddCompareRow(GetChoiceDisplayName(_compareToChoice), _compareToChoice.TimeZoneId);

        try
        {
            TimeZoneInfo zoneFrom = TimeZoneInfo.FindSystemTimeZoneById(_compareFromChoice.TimeZoneId);
            TimeZoneInfo zoneTo = TimeZoneInfo.FindSystemTimeZoneById(_compareToChoice.TimeZoneId);
            TimeSpan diff = zoneTo.GetUtcOffset(now) - zoneFrom.GetUtcOffset(now);
            string fromName = GetChoiceDisplayName(_compareFromChoice);
            string toName = GetChoiceDisplayName(_compareToChoice);
            string diffText = diff == TimeSpan.Zero
                ? "the same time"
                : $"{Math.Abs(diff.Hours)}h {Math.Abs(diff.Minutes)}m {(diff > TimeSpan.Zero ? "ahead" : "behind")}";
            string detail = diff == TimeSpan.Zero
                ? $"{toName} and {fromName} are at the same time"
                : $"{toName} is {diffText} of {fromName}";

            var diffTextBlock = new TextBlock
            {
                Text = detail,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Br("#E6E7EE"),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            WorldClockList.Children.Add(new Border
            {
                Background = Br("#1A1B22"),
                BorderBrush = Br("#2E3040"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 2, 0, 0),
                Child = diffTextBlock
            });
        }
        catch (TimeZoneNotFoundException) { }
        catch (InvalidTimeZoneException) { }
    }

    void AddCompareRow(string cityLabel, string zoneId)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var infoPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        infoPanel.Children.Add(new TextBlock
        {
            Text = cityLabel,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var zoneText = new TextBlock
        {
            FontSize = 10.5,
            Foreground = Br("#8C8E9A"),
            Margin = new Thickness(0, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        infoPanel.Children.Add(zoneText);
        row.Children.Add(infoPanel);

        var timeText = new TextBlock
        {
            FontSize = 19,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right,
            Margin = new Thickness(6, 0, 6, 0)
        };
        Grid.SetColumn(timeText, 1);
        row.Children.Add(timeText);

        var card = new Border
        {
            Background = Br("#111216"),
            BorderBrush = Br("#1E2026"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 7),
            Child = row
        };
        WorldClockList.Children.Add(card);
        _compareLabels[cityLabel] = (zoneId, timeText, zoneText, infoPanel);
    }

    void UpdateWorldClockPage()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        UpdateLocalTimeCard(now);

        foreach (var (cityLabel, labels) in _worldClockLabels)
        {
            try
            {
                TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(labels.ZoneId);
                DateTimeOffset cityTime = TimeZoneInfo.ConvertTime(now, zone);
                string utcText = $"UTC{FormatUtcOffset(zone.GetUtcOffset(now))}";

                labels.Time.Text = FormatClock(cityTime.DateTime);
                labels.ZoneText.Text = $"{CleanTimeZoneName(zone)} · {utcText}";
                // Never toggle badge visibility on each tick (prevents hover/compositor flicker).
                // Badge stays collapsed; only its text updates.
                SetToolTipIfChanged(labels.InfoPanel, $"{cityLabel}\n{zone.StandardName} · {utcText}");
            }
            catch (TimeZoneNotFoundException)
            {
                labels.Time.Text = "--:--";
                labels.ZoneText.Text = "Time zone unavailable";
                SetToolTipIfChanged(labels.InfoPanel, $"{cityLabel}\nTime zone unavailable");
            }
            catch (InvalidTimeZoneException)
            {
                labels.Time.Text = "--:--";
                labels.ZoneText.Text = "Time zone unavailable";
                SetToolTipIfChanged(labels.InfoPanel, $"{cityLabel}\nTime zone unavailable");
            }
        }

        foreach (var (cityLabel, labels) in _compareLabels)
        {
            try
            {
                TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(labels.ZoneId);
                DateTimeOffset cityTime = TimeZoneInfo.ConvertTime(now, zone);
                string utcText = $"UTC{FormatUtcOffset(zone.GetUtcOffset(now))}";

                labels.Time.Text = FormatClock(cityTime.DateTime);
                labels.ZoneText.Text = $"{CleanTimeZoneName(zone)} · {utcText}";
                SetToolTipIfChanged(labels.InfoPanel, $"{cityLabel}\n{zone.StandardName} · {utcText}");
            }
            catch (TimeZoneNotFoundException)
            {
                labels.Time.Text = "--:--";
                labels.ZoneText.Text = "Time zone unavailable";
                SetToolTipIfChanged(labels.InfoPanel, $"{cityLabel}\nTime zone unavailable");
            }
            catch (InvalidTimeZoneException)
            {
                labels.Time.Text = "--:--";
                labels.ZoneText.Text = "Time zone unavailable";
                SetToolTipIfChanged(labels.InfoPanel, $"{cityLabel}\nTime zone unavailable");
            }
        }
    }

    // Avoids reassigning an identical tooltip string every second (prevents tooltip hover churn).
    static void SetToolTipIfChanged(FrameworkElement element, string text)
    {
        if (!string.Equals(element.ToolTip as string, text, StringComparison.Ordinal))
            element.ToolTip = text;
    }

    // Updates only the text that actually changed on the LOCAL TIME card.
    // No re-binding, no Visibility toggling, no layout churn — prevents tick/hover flicker.
    void UpdateLocalTimeCard(DateTimeOffset now)
    {
        if (ClockLocalTimeText == null || ClockLocalDateText == null || ClockLocalZoneText == null) return;
        DateTime local = now.LocalDateTime;
        string timeText = FormatClock(local);
        string dateText = local.ToString("dddd, d MMMM yyyy", CultureInfo.InvariantCulture);
        TimeZoneInfo localZone = TimeZoneInfo.Local;
        string zoneText = $"{CleanTimeZoneName(localZone)} · UTC{FormatUtcOffset(localZone.GetUtcOffset(now))}";
        if (!string.Equals(ClockLocalTimeText.Text, timeText, StringComparison.Ordinal))
            ClockLocalTimeText.Text = timeText;
        if (!string.Equals(ClockLocalDateText.Text, dateText, StringComparison.Ordinal))
            ClockLocalDateText.Text = dateText;
        if (!string.Equals(ClockLocalZoneText.Text, zoneText, StringComparison.Ordinal))
            ClockLocalZoneText.Text = zoneText;
    }

    string FormatClock(DateTime time) => _st.ClockUse24Hour ? time.ToString("HH:mm") : time.ToString("h:mm tt", CultureInfo.InvariantCulture);

    string FormatAlarmTime(string value)
    {
        if (!DateTime.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time)) return value;
        return FormatClock(time);
    }

    static bool TryNormalizeAlarmTime(string value, out string normalized)
    {
        string[] formats = { "H:mm", "HH:mm", "h:mm tt", "hh:mm tt" };
        if (DateTime.TryParseExact(value.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTime time))
        {
            normalized = time.ToString("HH:mm", CultureInfo.InvariantCulture);
            return true;
        }
        normalized = "";
        return false;
    }

    static string FormatUtcOffset(TimeSpan offset) =>
        $"{(offset < TimeSpan.Zero ? "-" : "+")}{offset.Duration():hh\\:mm}";

    static string FormatOffsetDelta(TimeSpan delta)
    {
        TimeSpan amount = delta.Duration();
        return $"{(delta < TimeSpan.Zero ? "-" : "+")}{(int)amount.TotalHours}h {amount.Minutes:00}m";
    }

    static string FormatDayDifference(int days) => days switch
    {
        -1 => "Yesterday",
        0 => "Today",
        1 => "Tomorrow",
        < -1 => $"{Math.Abs(days)} days earlier",
        _ => $"{days} days later"
    };

    static TextBox? GetComboEditableTextBox(ComboBox combo) =>
        combo.Template?.FindName("PART_EditableTextBox", combo) as TextBox;

    static string GetChoiceDisplayName(WorldClockChoice choice) =>
        string.IsNullOrWhiteSpace(choice.CityName) ? choice.Label : choice.CityName;

    bool IsWorldClockCityAdded(WorldClockChoice choice)
    {
        string displayName = GetChoiceDisplayName(choice);
        return _st.WorldClockCities.Any(city =>
            city.Label.Equals(displayName, StringComparison.OrdinalIgnoreCase) ||
            city.Label.Equals(choice.Label, StringComparison.OrdinalIgnoreCase));
    }

    bool InsertWorldClockCityIfMissing(WorldClockChoice choice)
    {
        if (string.IsNullOrWhiteSpace(choice.TimeZoneId) || IsWorldClockCityAdded(choice)) return false;
        string displayName = GetChoiceDisplayName(choice);
        _st.WorldClockCities.Insert(0, new WorldClockCity { Label = displayName, TimeZoneId = choice.TimeZoneId });
        if (!_st.WorldClockIds.Contains(choice.TimeZoneId, StringComparer.OrdinalIgnoreCase))
            _st.WorldClockIds.Add(choice.TimeZoneId);
        return true;
    }

    void AddWorldClockChoice(WorldClockChoice choice)
    {
        if (string.IsNullOrWhiteSpace(choice.TimeZoneId)) return;
        string displayName = GetChoiceDisplayName(choice);
        if (!InsertWorldClockCityIfMissing(choice))
        {
            ShowBanner(displayName, 3, "Already on your world clock", "🕒");
            return;
        }
        _st.Save();
        BuildWorldClockRows();
    }

    WorldClockChoice? ResolveWorldClockChoice(ComboBox combo, IEnumerable<WorldClockChoice> source)
    {
        string query = (GetComboEditableTextBox(combo)?.Text ?? combo.Text).Trim();
        if (combo.SelectedItem is WorldClockChoice selected &&
            (string.IsNullOrWhiteSpace(query) || selected.Label.Equals(query, StringComparison.OrdinalIgnoreCase)))
            return selected;
        if (string.IsNullOrWhiteSpace(query)) return null;

        List<WorldClockChoice> items = source as List<WorldClockChoice> ?? source.ToList();
        return items.FirstOrDefault(item => item.Label.Equals(query, StringComparison.OrdinalIgnoreCase))
            ?? items.FirstOrDefault(item => item.CityName.Equals(query, StringComparison.OrdinalIgnoreCase))
            ?? items.FirstOrDefault(item => item.CityName.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
            ?? items.FirstOrDefault(item => item.Label.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
            ?? items.FirstOrDefault(item => MatchesClockCountry(item, query))
            ?? items.FirstOrDefault(item => MatchesClockSearch(item, query));
    }

    static bool MatchesClockCountry(WorldClockChoice item, string query)
    {
        int comma = item.CityName.IndexOf(',');
        if (comma < 0 || comma + 1 >= item.CityName.Length) return false;
        string country = item.CityName[(comma + 1)..].Trim();
        return country.Equals(query, StringComparison.OrdinalIgnoreCase) ||
               country.StartsWith(query, StringComparison.CurrentCultureIgnoreCase);
    }

    void ClockAddCity_Click(object sender, RoutedEventArgs e)
    {
        WorldClockChoice? primary = ResolveWorldClockChoice(ClockCityCombo, _worldClockChoices);
        if (primary == null)
        {
            string query = (GetComboEditableTextBox(ClockCityCombo)?.Text ?? ClockCityCombo.Text).Trim();
            if (!string.IsNullOrWhiteSpace(query))
                ShowBanner("Add city", 3, "No matching city found", "🕒");
            return;
        }
        AddWorldClockChoice(primary);
        SelectFirstWorldClockCity();
    }

    void SelectFirstWorldClockCity()
    {
        _updatingClockSearch = true;
        try
        {
            ClockCityCombo.IsDropDownOpen = false;
            ClockCityCombo.SelectedIndex = -1;
            ClockCityCombo.Text = "";
            if (GetComboEditableTextBox(ClockCityCombo) is TextBox tb) tb.Text = "";
            if (_clockCityView != null) _clockCityView.Filter = null;
            ClockCityCombo.ToolTip = "Type to search a city, country, or time zone";

            ClockCompareFromCombo.IsDropDownOpen = false;
            ClockCompareFromCombo.SelectedIndex = -1;
            ClockCompareFromCombo.Text = "";
            if (GetComboEditableTextBox(ClockCompareFromCombo) is TextBox tbf) tbf.Text = "";
            if (_clockCompareFromView != null) _clockCompareFromView.Filter = null;

            ClockCompareToCombo.IsDropDownOpen = false;
            ClockCompareToCombo.SelectedIndex = -1;
            ClockCompareToCombo.Text = "";
            if (GetComboEditableTextBox(ClockCompareToCombo) is TextBox tbt) tbt.Text = "";
            if (_clockCompareToView != null) _clockCompareToView.Filter = null;
        }
        finally
        {
            _updatingClockSearch = false;
        }
    }

    void ClockCompareAddCity_Click(object sender, RoutedEventArgs e)
    {
        UpdateCompareSelection();
    }

    void UpdateCompareSelection()
    {
        if (_cur != 1) return;
        BuildCompareRows(DateTimeOffset.Now);
    }

    void ClockRemoveCity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string label }) return;
        string? zoneId = _st.WorldClockCities.FirstOrDefault(city => city.Label.Equals(label, StringComparison.OrdinalIgnoreCase))?.TimeZoneId;
        _st.WorldClockCities.RemoveAll(existing => existing.Label.Equals(label, StringComparison.OrdinalIgnoreCase));
        if (zoneId != null && !_st.WorldClockCities.Any(city => city.TimeZoneId.Equals(zoneId, StringComparison.OrdinalIgnoreCase)))
            _st.WorldClockIds.RemoveAll(existing => existing.Equals(zoneId, StringComparison.OrdinalIgnoreCase));
        _st.Save();
        BuildWorldClockRows();
    }

    void ClockSearchCombo_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_skipNextClockTextSelectAll)
        {
            _skipNextClockTextSelectAll = false;
            return;
        }
        if (sender is ComboBox combo && GetComboEditableTextBox(combo) is TextBox tb)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => tb.SelectAll()));
    }

    void ClockSearchCombo_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ComboBox combo || GetComboEditableTextBox(combo) is not TextBox tb) return;
        if (e.OriginalSource is DependencyObject source && !IsDescendantOf(source, tb)) return;
        if (!tb.IsKeyboardFocused)
        {
            e.Handled = true;
            _skipNextClockTextSelectAll = true;
            tb.Focus();
            tb.SelectAll();
        }
    }

    void FilterClockCombo(ComboBox combo, ListCollectionView? view, bool isCompare)
    {
        if (_updatingClockSearch || view == null || GetComboEditableTextBox(combo) is not TextBox tb) return;
        if (!tb.IsKeyboardFocusWithin && !combo.IsDropDownOpen) return;

        string query = tb.Text;
        int caret = tb.CaretIndex;
        string trimmed = query.Trim();

        _updatingClockSearch = true;
        try
        {
            if (string.IsNullOrWhiteSpace(trimmed))
                view.Filter = null;
            else
                view.Filter = obj => obj is WorldClockChoice choice &&
                                     (isCompare && string.IsNullOrWhiteSpace(choice.TimeZoneId)
                                         ? choice.SearchText.Contains(trimmed, StringComparison.CurrentCultureIgnoreCase)
                                         : MatchesClockSearch(choice, trimmed));

            if (!isCompare && combo.SelectedItem is WorldClockChoice current &&
                !current.Label.Equals(query, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = -1;
            }

            if (!string.Equals(tb.Text, query, StringComparison.Ordinal))
            {
                tb.Text = query;
                tb.CaretIndex = Math.Clamp(caret, 0, query.Length);
            }

            if (tb.IsKeyboardFocusWithin)
                combo.IsDropDownOpen = !view.IsEmpty;
        }
        finally
        {
            _updatingClockSearch = false;
        }
    }

    void ClockCityCombo_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is ComboBox combo && ReferenceEquals(combo, ClockCityCombo))
            FilterClockCombo(ClockCityCombo, _clockCityView, isCompare: false);
    }

    void ClockCompareFromCombo_TextChanged(object sender, TextChangedEventArgs e)
    {
        FilterClockCombo(ClockCompareFromCombo, _clockCompareFromView, isCompare: false);
    }

    void ClockCompareToCombo_TextChanged(object sender, TextChangedEventArgs e)
    {
        FilterClockCombo(ClockCompareToCombo, _clockCompareToView, isCompare: false);
    }

    void ClockCityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingClockSearch) return;
        bool byArrowKey = Keyboard.IsKeyDown(Key.Up) || Keyboard.IsKeyDown(Key.Down);
        if (ClockCityCombo.SelectedItem is WorldClockChoice choice)
        {
            ClockCityCombo.ToolTip = choice.ToolTipText;
            if (!byArrowKey && _clockCityView != null)
            {
                _updatingClockSearch = true;
                try
                {
                    _clockCityView.Filter = null;
                    ClockCityCombo.Text = choice.Label;
                }
                finally { _updatingClockSearch = false; }
            }
        }
        else
        {
            ClockCityCombo.ToolTip = "Type to search a city, country, or time zone";
        }
    }

    void ClockCompareFromCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingClockSearch) return;
        if (ClockCompareFromCombo.SelectedItem is not WorldClockChoice choice) return;
        _compareFromChoice = choice;
        BuildCompareRows(DateTimeOffset.Now);
        if (!Keyboard.IsKeyDown(Key.Up) && !Keyboard.IsKeyDown(Key.Down))
        {
            _updatingClockSearch = true;
            try
            {
                if (_clockCompareFromView != null) _clockCompareFromView.Filter = null;
                ClockCompareFromCombo.Text = choice.Label;
                if (GetComboEditableTextBox(ClockCompareFromCombo) is TextBox tb) tb.Text = choice.Label;
            }
            finally { _updatingClockSearch = false; }
            ClockCompareFromCombo.IsDropDownOpen = false;
        }
    }

    void ClockCompareToCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingClockSearch) return;
        if (ClockCompareToCombo.SelectedItem is not WorldClockChoice choice) return;
        _compareToChoice = choice;
        BuildCompareRows(DateTimeOffset.Now);
        if (!Keyboard.IsKeyDown(Key.Up) && !Keyboard.IsKeyDown(Key.Down))
        {
            _updatingClockSearch = true;
            try
            {
                if (_clockCompareToView != null) _clockCompareToView.Filter = null;
                ClockCompareToCombo.Text = choice.Label;
                if (GetComboEditableTextBox(ClockCompareToCombo) is TextBox tb) tb.Text = choice.Label;
            }
            finally { _updatingClockSearch = false; }
            ClockCompareToCombo.IsDropDownOpen = false;
        }
    }

    void ClockCityCombo_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ClockAddCity_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && ClockCityCombo.IsDropDownOpen)
        {
            ClockCityCombo.IsDropDownOpen = false;
            e.Handled = true;
        }
    }

    void ClockCompareFromCombo_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            WorldClockChoice? match = ResolveWorldClockChoice(ClockCompareFromCombo, _worldClockChoices);
            if (match != null && !string.IsNullOrWhiteSpace(match.TimeZoneId))
            {
                _compareFromChoice = match;
                _updatingClockSearch = true;
                try { ClockCompareFromCombo.Text = match.Label; }
                finally { _updatingClockSearch = false; }
                ClockCompareFromCombo.IsDropDownOpen = false;
                BuildCompareRows(DateTimeOffset.Now);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && ClockCompareFromCombo.IsDropDownOpen)
        {
            ClockCompareFromCombo.IsDropDownOpen = false;
            e.Handled = true;
        }
    }

    void ClockCompareToCombo_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            WorldClockChoice? match = ResolveWorldClockChoice(ClockCompareToCombo, _worldClockChoices);
            if (match != null && !string.IsNullOrWhiteSpace(match.TimeZoneId))
            {
                _compareToChoice = match;
                _updatingClockSearch = true;
                try { ClockCompareToCombo.Text = match.Label; }
                finally { _updatingClockSearch = false; }
                ClockCompareToCombo.IsDropDownOpen = false;
                BuildCompareRows(DateTimeOffset.Now);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && ClockCompareToCombo.IsDropDownOpen)
        {
            ClockCompareToCombo.IsDropDownOpen = false;
            e.Handled = true;
        }
    }

    void ClockCityCombo_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ClockCityCombo.IsKeyboardFocusWithin || ClockCityCombo.IsDropDownOpen) return;
        if (_clockCityView != null) _clockCityView.Filter = null;
    }

    void ClockCompareFromCombo_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ClockCompareFromCombo.IsKeyboardFocusWithin || ClockCompareFromCombo.IsDropDownOpen) return;
        if (_clockCompareFromView != null) _clockCompareFromView.Filter = null;
        if (GetComboEditableTextBox(ClockCompareFromCombo) is TextBox tb && string.IsNullOrWhiteSpace(tb.Text))
            _compareFromChoice = null;
    }

    void ClockCompareToCombo_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ClockCompareToCombo.IsKeyboardFocusWithin || ClockCompareToCombo.IsDropDownOpen) return;
        if (_clockCompareToView != null) _clockCompareToView.Filter = null;
        if (GetComboEditableTextBox(ClockCompareToCombo) is TextBox tb && string.IsNullOrWhiteSpace(tb.Text))
            _compareToChoice = null;
    }

    void ClockCityCombo_DropDownOpened(object sender, EventArgs e)
    {
        if (sender is not ComboBox combo) return;
        if (!_updatingClockSearch && _clockCityView != null)
        {
            string text = GetComboEditableTextBox(combo)?.Text ?? combo.Text;
            if (string.IsNullOrWhiteSpace(text) ||
                (combo.SelectedItem is WorldClockChoice selected && selected.Label.Equals(text, StringComparison.OrdinalIgnoreCase)))
            {
                _updatingClockSearch = true;
                try { _clockCityView.Filter = null; }
                finally { _updatingClockSearch = false; }
            }
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            PositionClockCityPopup(combo);
            if (!_updatingClockSearch && GetComboEditableTextBox(combo) is TextBox tb && !tb.IsKeyboardFocused)
            {
                tb.Focus();
                tb.SelectAll();
            }
        }));
    }

    void ClockCompareFromCombo_DropDownOpened(object sender, EventArgs e)
    {
        if (sender is not ComboBox combo) return;
        if (!_updatingClockSearch && _clockCompareFromView != null)
        {
            string text = GetComboEditableTextBox(combo)?.Text ?? combo.Text;
            if (string.IsNullOrWhiteSpace(text) ||
                (combo.SelectedItem is WorldClockChoice selected && selected.Label.Equals(text, StringComparison.OrdinalIgnoreCase)))
            {
                _updatingClockSearch = true;
                try { _clockCompareFromView.Filter = null; }
                finally { _updatingClockSearch = false; }
            }
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            PositionClockCityPopup(combo);
            if (!_updatingClockSearch && GetComboEditableTextBox(combo) is TextBox tb && !tb.IsKeyboardFocused)
            {
                tb.Focus();
                tb.SelectAll();
            }
        }));
    }

    void ClockCompareToCombo_DropDownOpened(object sender, EventArgs e)
    {
        if (sender is not ComboBox combo) return;
        if (!_updatingClockSearch && _clockCompareToView != null)
        {
            string text = GetComboEditableTextBox(combo)?.Text ?? combo.Text;
            if (string.IsNullOrWhiteSpace(text) ||
                (combo.SelectedItem is WorldClockChoice selected && selected.Label.Equals(text, StringComparison.OrdinalIgnoreCase)))
            {
                _updatingClockSearch = true;
                try { _clockCompareToView.Filter = null; }
                finally { _updatingClockSearch = false; }
            }
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            PositionClockCityPopup(combo);
            if (!_updatingClockSearch && GetComboEditableTextBox(combo) is TextBox tb && !tb.IsKeyboardFocused)
            {
                tb.Focus();
                tb.SelectAll();
            }
        }));
    }

    void ClockCityCombo_DropDownClosed(object sender, EventArgs e)
    {
        if (_clockCityView != null && !ClockCityCombo.IsKeyboardFocusWithin)
            _clockCityView.Filter = null;
    }

    void ClockCompareFromCombo_DropDownClosed(object sender, EventArgs e)
    {
        if (_clockCompareFromView != null && !ClockCompareFromCombo.IsKeyboardFocusWithin)
            _clockCompareFromView.Filter = null;
    }

    void ClockCompareToCombo_DropDownClosed(object sender, EventArgs e)
    {
        if (_clockCompareToView != null && !ClockCompareToCombo.IsKeyboardFocusWithin)
            _clockCompareToView.Filter = null;
    }

    void ClockFormat_Click(object sender, RoutedEventArgs e)
    {
        _st.ClockUse24Hour = !_st.ClockUse24Hour;
        _st.Save();
        UpdateClockFormatDisplay();
    }

    void UpdateClockFormatDisplay()
    {
        if (ClockFormatButton == null) return;
        ClockFormatButton.Content = _st.ClockUse24Hour ? "24h" : "12h";
        ClockFormatButton.ToolTip = _st.ClockUse24Hour ? "Switch to 12-hour time" : "Switch to 24-hour time";
        AlarmTimeInput.ToolTip = _st.ClockUse24Hour ? "Alarm time (HH:mm)" : "Alarm time (h:mm)";
        if (_alarmAmPmComboInitialized && AlarmAmPmCombo != null)
            AlarmAmPmCombo.Visibility = _st.ClockUse24Hour ? Visibility.Collapsed : Visibility.Visible;
        if (TryReadNewAlarmTime(out string normalized))
            SetAlarmInputFrom24(normalized);
        else SetAlarmInputFrom24("07:00");
        UpdateWorldClockPage();
        BuildAlarmRows();
    }

    void SetAlarmInputFrom24(string hhmm)
    {
        if (AlarmTimeInput == null || AlarmAmPmCombo == null) return;
        if (!DateTime.TryParseExact(hhmm, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time)) return;
        _alarmAmPmComboInitialized = true;
        if (_st.ClockUse24Hour)
        {
            AlarmTimeInput.Text = time.ToString("HH:mm", CultureInfo.InvariantCulture);
            AlarmAmPmCombo.SelectedIndex = time.Hour >= 12 ? 1 : 0;
        }
        else
        {
            int hour12 = time.Hour % 12; if (hour12 == 0) hour12 = 12;
            AlarmTimeInput.Text = $"{hour12}:{time.Minute:00}";
            AlarmAmPmCombo.SelectedIndex = time.Hour >= 12 ? 1 : 0;
        }
    }

    (int Hour24, int Minute) ParseAlarm24(string hhmm)
    {
        if (DateTime.TryParseExact(hhmm, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t)) return (t.Hour, t.Minute);
        return (7, 0);
    }

    void PositionClockCityPopup(ComboBox combo)
    {
        if (!combo.IsDropDownOpen || ClockWorldCard.ActualWidth <= 0 ||
            combo.Template.FindName("PART_Popup", combo) is not System.Windows.Controls.Primitives.Popup popup)
            return;

        Point comboTop = combo.TranslatePoint(new Point(0, 0), ClockWorldCard);
        double cardWidth = ClockWorldCard.ActualWidth;
        double spaceAbove = Math.Max(0, comboTop.Y - 8);
        double spaceBelow = Math.Max(0, ClockWorldCard.ActualHeight - comboTop.Y - combo.ActualHeight - 8);
        bool placeAbove = spaceBelow < 110 && spaceAbove > spaceBelow;
        combo.MaxDropDownHeight = Math.Max(0, Math.Min(145, (placeAbove ? spaceAbove : spaceBelow) - 4));
        popup.Placement = placeAbove
            ? System.Windows.Controls.Primitives.PlacementMode.Top
            : System.Windows.Controls.Primitives.PlacementMode.Bottom;
        popup.VerticalOffset = 0;
        if (popup.Child is not FrameworkElement popupContent) return;

        double popupWidth = combo.ActualWidth;
        var typeface = new Typeface(combo.FontFamily, combo.FontStyle, combo.FontWeight, combo.FontStretch);
        double pixelsPerDip = VisualTreeHelper.GetDpi(combo).PixelsPerDip;
        foreach (object item in combo.Items)
        {
            string label = item?.ToString() ?? "";
            var measured = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                typeface, Math.Max(combo.FontSize, 12.5), combo.Foreground, pixelsPerDip);
            popupWidth = Math.Max(popupWidth, measured.WidthIncludingTrailingWhitespace + 30);
        }
        popupWidth = Math.Min(cardWidth - 28, Math.Ceiling(popupWidth));
        popupContent.Width = popupWidth;
        popupContent.MaxWidth = cardWidth - 28;
        double popupLeft = Math.Clamp(comboTop.X, 0, Math.Max(0, cardWidth - popupWidth));
        popup.HorizontalOffset = popupLeft - comboTop.X;
    }

    void ClockShowClocks_Click(object sender, RoutedEventArgs e) => ShowClockView(0);
    void ClockShowCompare_Click(object sender, RoutedEventArgs e) => ShowClockView(1);
    void ClockShowAlarms_Click(object sender, RoutedEventArgs e) => ShowClockView(2);

    void ShowClockView(int view)
    {
        if (ClockAlarmsView == null) return;

        // Switching tabs closes any open city dropdown and clears the search box.
        _updatingClockSearch = true;
        try
        {
            ClockCityCombo.IsDropDownOpen = false;
            ClockCompareFromCombo.IsDropDownOpen = false;
            ClockCompareToCombo.IsDropDownOpen = false;
            if (_clockCityView != null) _clockCityView.Filter = null;
            if (_clockCompareFromView != null) _clockCompareFromView.Filter = null;
            if (_clockCompareToView != null) _clockCompareToView.Filter = null;
        }
        finally { _updatingClockSearch = false; }
        SelectFirstWorldClockCity();

        bool clocks = view == 0;
        bool compare = view == 1;
        bool alarms = view == 2;
        ClockSectionTitle.Text = alarms ? "ALARMS" : compare ? "COMPARE" : "WORLD CLOCKS";
        ClockCitySelector.Visibility = clocks ? Visibility.Visible : Visibility.Collapsed;
        ClockComparePanel.Visibility = compare ? Visibility.Visible : Visibility.Collapsed;
        ClockClocksView.Visibility = alarms ? Visibility.Collapsed : Visibility.Visible;
        ClockAlarmsView.Visibility = alarms ? Visibility.Visible : Visibility.Collapsed;
        ClockClocksButton.Background = clocks ? Br("#343640") : Br("#1C1E28");
        ClockCompareButton.Background = compare ? Br("#343640") : Br("#1C1E28");
        ClockAlarmsButton.Background = alarms ? Br("#343640") : Br("#1C1E28");
        if (compare) BuildCompareRows(DateTimeOffset.Now);
        else if (clocks) BuildWorldClockRows();
    }
    void InitializeAlarms()
    {
        _alarms.Clear();
        LoadCustomRingtones();
        PruneMissingCustomRingtones();
        try
        {
            if (File.Exists(AlarmsFilePath))
            {
                List<AlarmEntry>? saved = System.Text.Json.JsonSerializer.Deserialize<List<AlarmEntry>>(File.ReadAllText(AlarmsFilePath));
                if (saved != null)
                    foreach (AlarmEntry alarm in saved)
                    {
                        if (!DateTime.TryParseExact(alarm.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) alarm.Time = "07:00";
                        if (string.IsNullOrWhiteSpace(alarm.Id)) alarm.Id = Guid.NewGuid().ToString("N");
                        if (string.IsNullOrWhiteSpace(alarm.Label)) alarm.Label = "Alarm";
                        if (string.IsNullOrWhiteSpace(alarm.Ringtone)) alarm.Ringtone = "Chime";
                        _alarms.Add(alarm);
                    }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            Debug.WriteLine($"Alarm data load failed: {ex.Message}");
        }
        RefreshRingtoneCombos();
        BuildAlarmRows();
        UpdateClockFormatDisplay();
    }

    // ---------- Persisted custom ringtones (AppData\MyNotch\ringtones.json + ringtones\) ----------

    void LoadCustomRingtones()
    {
        _customRingtones.Clear();
        try
        {
            if (!File.Exists(CustomRingtonesFilePath)) return;
            var saved = System.Text.Json.JsonSerializer.Deserialize<List<CustomRingtoneEntry>>(File.ReadAllText(CustomRingtonesFilePath));
            if (saved == null) return;
            foreach (CustomRingtoneEntry entry in saved)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Path)) continue;
                if (_customRingtones.Any(e => e.Path.Equals(entry.Path, StringComparison.OrdinalIgnoreCase))) continue;
                if (string.IsNullOrWhiteSpace(entry.Label)) entry.Label = Path.GetFileName(entry.Path);
                _customRingtones.Add(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            Debug.WriteLine($"Custom ringtones load failed: {ex.Message}");
        }
    }

    void SaveCustomRingtonesAtomic()
    {
        string? temporaryPath = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CustomRingtonesFilePath)!);
            temporaryPath = Path.Combine(Path.GetDirectoryName(CustomRingtonesFilePath)!, $"ringtones.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporaryPath, System.Text.Json.JsonSerializer.Serialize(_customRingtones, AlarmJsonOptions));
            if (File.Exists(CustomRingtonesFilePath)) File.Replace(temporaryPath, CustomRingtonesFilePath, null);
            else File.Move(temporaryPath, CustomRingtonesFilePath);
            temporaryPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            Debug.WriteLine($"Custom ringtones save failed: {ex.Message}");
        }
        finally
        {
            if (temporaryPath != null) try { File.Delete(temporaryPath); } catch { }
        }
    }

    bool IsSupportedRingtoneExtension(string path)
    {
        string ext = Path.GetExtension(path);
        return new[] { ".wav", ".mp3", ".m4a" }.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    // Copies the chosen file into AppData\MyNotch\ringtones and registers it persistently.
    string? RegisterCustomRingtone(string sourcePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath) || !IsSupportedRingtoneExtension(sourcePath)) return null;
            Directory.CreateDirectory(CustomRingtonesDirectory);
            string safeName = Path.GetFileName(sourcePath);
            string dest = Path.Combine(CustomRingtonesDirectory, safeName);
            // Copy if not already the same location; preserve the file if it already exists with same name.
            if (!dest.Equals(sourcePath, StringComparison.OrdinalIgnoreCase))
            {
                int n = 1;
                while (File.Exists(dest) && !FilesEqual(sourcePath, dest))
                {
                    string stem = Path.GetFileNameWithoutExtension(safeName);
                    dest = Path.Combine(CustomRingtonesDirectory, $"{stem} ({n++}){Path.GetExtension(safeName)}");
                }
                if (!File.Exists(dest)) File.Copy(sourcePath, dest, overwrite: false);
            }
            if (!_customRingtones.Any(e => e.Path.Equals(dest, StringComparison.OrdinalIgnoreCase)))
            {
                _customRingtones.Add(new CustomRingtoneEntry { Label = Path.GetFileName(dest), Path = dest });
                SaveCustomRingtonesAtomic();
            }
            return dest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Debug.WriteLine($"Custom ringtone copy failed: {ex.Message}");
            return null;
        }
    }

    static bool FilesEqual(string a, string b)
    {
        try
        {
            var fa = new FileInfo(a); var fb = new FileInfo(b);
            return fa.Length == fb.Length;
        }
        catch { return false; }
    }

    void RemoveCustomRingtone(string path)
    {
        int removed = _customRingtones.RemoveAll(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return;
        foreach (AlarmEntry alarm in _alarms.Where(a => a.Ringtone.Equals(path, StringComparison.OrdinalIgnoreCase)))
            alarm.Ringtone = "Chime";
        SaveCustomRingtonesAtomic();
        SaveAlarms();
        RefreshRingtoneCombos();
        BuildAlarmRows();
        UpdateAlarmAudio();
    }

    void PruneMissingCustomRingtones()
    {
        // Only drop entries whose copied file in AppData\MyNotch\ringtones has disappeared.
        int removed = _customRingtones.RemoveAll(e => !File.Exists(e.Path));
        if (removed == 0) return;
        SaveCustomRingtonesAtomic();
    }

    List<RingtoneChoice> BuildRingtoneChoices(string? includeCurrent = null, bool includeBrowse = true)
    {
        var list = BuiltInRingtones.ToList();
        foreach (CustomRingtoneEntry entry in _customRingtones)
        {
            string label = string.IsNullOrWhiteSpace(entry.Label) ? Path.GetFileName(entry.Path) : entry.Label;
            if (!File.Exists(entry.Path)) label += " (missing)";
            if (!list.Any(c => c.Source.Equals(entry.Path, StringComparison.OrdinalIgnoreCase)))
                list.Add(new RingtoneChoice(label, entry.Path));
        }
        if (!string.IsNullOrWhiteSpace(includeCurrent) &&
            !BuiltInRingtones.Any(item => item.Source.Equals(includeCurrent, StringComparison.OrdinalIgnoreCase)) &&
            !list.Any(c => c.Source.Equals(includeCurrent, StringComparison.OrdinalIgnoreCase)))
            list.Add(new RingtoneChoice(Path.GetFileName(includeCurrent) + (File.Exists(includeCurrent) ? "" : " (missing)"), includeCurrent));
        if (includeBrowse) list.Add(new RingtoneChoice("Browse...", BrowseRingtoneSource));
        return list;
    }

    void RefreshRingtoneCombos(string? topSelection = null)
    {
        if (ClockRingtoneCombo == null) return;
        string selected = topSelection ?? (ClockRingtoneCombo.SelectedItem as RingtoneChoice)?.Source ?? "Chime";
        var choices = BuildRingtoneChoices(includeCurrent: selected, includeBrowse: false);
        ClockRingtoneCombo.ItemsSource = choices;
        RingtoneChoice? match = choices.FirstOrDefault(c => c.Source.Equals(selected, StringComparison.OrdinalIgnoreCase));
        ClockRingtoneCombo.SelectedItem = match ?? choices[0];
    }

    void SaveAlarms()
    {
        string? temporaryPath = null;
        try
        {
            string directory = Path.GetDirectoryName(AlarmsFilePath)!;
            Directory.CreateDirectory(directory);
            temporaryPath = Path.Combine(directory, $"alarms.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporaryPath, System.Text.Json.JsonSerializer.Serialize(_alarms, AlarmJsonOptions));
            if (File.Exists(AlarmsFilePath)) File.Replace(temporaryPath, AlarmsFilePath, null);
            else File.Move(temporaryPath, AlarmsFilePath);
            temporaryPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            Debug.WriteLine($"Alarm data save failed: {ex.Message}");
        }
        finally
        {
            if (temporaryPath != null)
                try { File.Delete(temporaryPath); } catch { }
        }
    }

    void BuildAlarmRows()
    {
        AlarmList.Children.Clear();
        foreach (AlarmEntry alarm in _alarms.OrderBy(item => item.Time, StringComparer.Ordinal))
        {
            var card = new Border
            {
                Background = Br("#0D0E11"),
                BorderBrush = Br("#1E2026"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 7, 8, 7),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var layout = new Grid();
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_st.ClockUse24Hour ? 122 : 198) });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Time editing: non-editable Hour / Minute / AM-PM pickers (no free-text typing on existing alarms).
            layout.Children.Add(BuildAlarmTimePicker(alarm));

            var label = new TextBox { Text = alarm.Label, Tag = alarm.Id, Height = 28, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(5, 0, 5, 0), ToolTip = "Alarm label" };
            label.LostFocus += AlarmEdit_LostFocus;
            label.KeyDown += AlarmEdit_KeyDown;
            Grid.SetColumn(label, 1);
            layout.Children.Add(label);
            var enabled = new CheckBox { Content = "On", IsChecked = alarm.Enabled, Foreground = Br("#D7D8E0"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Tag = alarm.Id };
            enabled.Checked += AlarmEnabled_Changed;
            enabled.Unchecked += AlarmEnabled_Changed;
            Grid.SetColumn(enabled, 2);
            layout.Children.Add(enabled);
            var sound = new CheckBox { Content = "Sound", IsChecked = alarm.SoundEnabled, Foreground = Br("#A3A5B1"), FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), Tag = alarm.Id };
            sound.Checked += AlarmSound_Changed;
            sound.Unchecked += AlarmSound_Changed;
            Grid.SetColumn(sound, 3);
            layout.Children.Add(sound);

            var secondRow = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            secondRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            secondRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var ringtone = new ComboBox
            {
                ItemsSource = BuildRingtoneChoices(alarm.Ringtone, includeBrowse: true),
                Height = 28,
                MaxDropDownHeight = 140,
                SelectedValuePath = "Source",
                SelectedValue = alarm.Ringtone,
                Tag = alarm.Id,
                ToolTip = "Alarm ringtone"
            };
            ringtone.SelectionChanged += AlarmRingtone_Changed;
            secondRow.Children.Add(ringtone);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var delete = new Button { Content = "Delete", Tag = alarm.Id, Style = (Style)FindResource("Pill"), Padding = new Thickness(6, 3, 6, 3), FontSize = 10 };
            delete.Click += AlarmDelete_Click;
            actions.Children.Add(delete);
            Grid.SetColumn(actions, 1);
            secondRow.Children.Add(actions);
            Grid.SetColumnSpan(secondRow, 4);
            Grid.SetRow(secondRow, 1);
            layout.Children.Add(secondRow);
            card.Child = layout;
            AlarmList.Children.Add(card);
        }
        if (_alarms.Count == 0)
            AlarmList.Children.Add(new TextBlock { Text = "No alarms yet. Add one above.", Foreground = Br("#8C8E9A"), FontSize = 12, Margin = new Thickness(2, 8, 0, 0) });
    }

    // Builds the non-editable time picker for an existing alarm card:
    // Hour combo + Minute combo + (12h mode only) AM/PM combo. Every change saves atomically.
    StackPanel BuildAlarmTimePicker(AlarmEntry alarm)
    {
        var (hour24, minute) = ParseAlarm24(alarm.Time);
        bool use24 = _st.ClockUse24Hour;
        int hour12 = hour24 % 12; if (hour12 == 0) hour12 = 12;

        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var hourCombo = new ComboBox
            {
                Style = (Style)FindResource("CompactComboBox"),
                Width = 56,
                Height = 28,
                MaxDropDownHeight = 180,
                Tag = alarm.Id,
                ToolTip = "Alarm hour"
            };
        if (use24) for (int h = 0; h < 24; h++) hourCombo.Items.Add(new ComboBoxItem { Content = h.ToString("00", CultureInfo.InvariantCulture) });
        else for (int h = 1; h <= 12; h++) hourCombo.Items.Add(new ComboBoxItem { Content = h.ToString(CultureInfo.InvariantCulture) });
        hourCombo.SelectedIndex = use24 ? hour24 : hour12 - 1;
        panel.Children.Add(hourCombo);

        panel.Children.Add(new TextBlock
        {
            Text = ":",
            Foreground = Br("#A3A5B1"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0),
            IsHitTestVisible = false
        });

        var minuteCombo = new ComboBox
        {
            Style = (Style)FindResource("CompactComboBox"),
            Width = 56,
            Height = 28,
            MaxDropDownHeight = 180,
            Tag = alarm.Id,
            ToolTip = "Alarm minute"
        };
        for (int m = 0; m < 60; m++) minuteCombo.Items.Add(new ComboBoxItem { Content = m.ToString("00", CultureInfo.InvariantCulture) });
        minuteCombo.SelectedIndex = minute;
        panel.Children.Add(minuteCombo);

        ComboBox? ampmCombo = null;
        if (!use24)
        {
            ampmCombo = new ComboBox
            {
                Style = (Style)FindResource("CompactComboBox"),
                Width = 68,
                MinWidth = 64,
                Height = 28,
                Margin = new Thickness(4, 0, 0, 0),
                Tag = alarm.Id,
                ToolTip = "AM / PM"
            };
            ampmCombo.Items.Add(new ComboBoxItem { Content = "AM" });
            ampmCombo.Items.Add(new ComboBoxItem { Content = "PM" });
            ampmCombo.SelectedIndex = hour24 >= 12 ? 1 : 0;
            panel.Children.Add(ampmCombo);
        }

        // Apply the picked values to the alarm and persist atomically.
        void Apply()
        {
            if (hourCombo.SelectedIndex < 0 || minuteCombo.SelectedIndex < 0) return;
            int newHour24 = use24
                ? hourCombo.SelectedIndex
                : (hourCombo.SelectedIndex % 12) + ((ampmCombo?.SelectedIndex ?? 0) == 1 ? 12 : 0);
            int newMinute = minuteCombo.SelectedIndex;
            string newTime = $"{newHour24:00}:{newMinute:00}";
            if (alarm.Time == newTime) return;
            alarm.Time = newTime;
            alarm.LastFiredLocalDate = null;
            alarm.SnoozeUntilLocal = null;
            SaveAlarms();
            UpdateAlarmAudio();
            // Re-sort the list so the card moves to its new chronological position.
            BuildAlarmRows();
        }

        hourCombo.SelectionChanged += (_, _) => Apply();
        minuteCombo.SelectionChanged += (_, _) => Apply();
        if (ampmCombo != null) ampmCombo.SelectionChanged += (_, _) => Apply();

        return panel;
    }

    void AlarmEdit_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (sender is TextBox tb) Keyboard.ClearFocus();
        AlarmEdit_LostFocus(sender, new RoutedEventArgs());
        e.Handled = true;
    }

    void AlarmAdd_Click(object sender, RoutedEventArgs e)
    {
        // Strictly validate the top input: 12h mode requires a valid 1..12 hour (with the AM/PM combo),
        // 24h mode requires 0..23 hour. Anything else (e.g. "12:99", "abc", "25:00") is rejected.
        if (!TryReadNewAlarmTime(out string normalized))
        {
            ShowBanner("Alarm time", 3, _st.ClockUse24Hour ? "Use HH:mm, for example 19:30" : "Use h:mm (1-12), for example 7:30", "⏰");
            return;
        }
        _alarms.Add(new AlarmEntry
        {
            Time = normalized,
            Label = string.IsNullOrWhiteSpace(AlarmLabelInput.Text) ? "Alarm" : AlarmLabelInput.Text.Trim(),
            SoundEnabled = true,
            Ringtone = (ClockRingtoneCombo.SelectedItem as RingtoneChoice)?.Source ?? "Chime"
        });
        SaveAlarms();
        BuildAlarmRows();
    }

    bool TryReadNewAlarmTime(out string normalized)
    {
        normalized = "";
        string text = (AlarmTimeInput?.Text ?? "").Trim();
        var match = Regex.Match(text, @"^(\d{1,2})\s*[:.]\s*(\d{1,2})$");
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int hour)) return false;
        if (!int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minute)) return false;
        if (minute is < 0 or > 59) return false;
        int hour24;
        if (_st.ClockUse24Hour)
        {
            if (hour is < 0 or > 23) return false;
            hour24 = hour;
        }
        else
        {
            if (hour is < 1 or > 12) return false;
            bool isPm = (AlarmAmPmCombo?.SelectedIndex ?? 1) == 1;
            hour24 = (hour % 12) + (isPm ? 12 : 0);
        }
        normalized = $"{hour24:00}:{minute:00}";
        return true;
    }

    // Restricts the top add-alarm time box to digits, one ":", and at most 5 characters.
    void AlarmTimeInput_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not TextBox tb) return;
        foreach (char c in e.Text)
        {
            if (!char.IsDigit(c) && c != ':') { e.Handled = true; return; }
        }
        string candidate = tb.Text.Remove(tb.SelectionStart, tb.SelectionLength).Insert(tb.SelectionStart, e.Text);
        if (candidate.Length > 5 || candidate.Count(ch => ch == ':') > 1) e.Handled = true;
    }

    void AlarmTimeInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space) e.Handled = true;
    }

    AlarmEntry? FindAlarm(object? sender) => (sender as FrameworkElement)?.Tag is string id
        ? _alarms.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        : null;

    void AlarmEdit_LostFocus(object sender, RoutedEventArgs e)
    {
        if (FindAlarm(sender) is not AlarmEntry alarm || sender is not TextBox textBox) return;
        if (Equals(textBox.ToolTip, "Alarm label"))
        {
            string trimmed = string.IsNullOrWhiteSpace(textBox.Text) ? "Alarm" : textBox.Text.Trim();
            if (alarm.Label != trimmed) { alarm.Label = trimmed; textBox.Text = trimmed; }
        }
        else return;
        SaveAlarms();
        UpdateAlarmAudio();
    }

    void AlarmEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (FindAlarm(sender) is not AlarmEntry alarm || sender is not CheckBox checkBox) return;
        alarm.Enabled = checkBox.IsChecked == true;
        if (!alarm.Enabled)
        {
            _ringingAlarms.Remove(alarm.Id);
            alarm.SnoozeUntilLocal = null;
        }
        SaveAlarms();
        UpdateAlarmAudio();
        BuildAlarmRows();
    }

    void AlarmSound_Changed(object sender, RoutedEventArgs e)
    {
        if (FindAlarm(sender) is not AlarmEntry alarm || sender is not CheckBox checkBox) return;
        alarm.SoundEnabled = checkBox.IsChecked == true;
        if (alarm.SoundEnabled) _failedRingtoneAlarmIds.Remove(alarm.Id);
        SaveAlarms();
        UpdateAlarmAudio();
    }

    void AlarmRingtone_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox combo || FindAlarm(sender) is not AlarmEntry alarm || combo.SelectedItem is not RingtoneChoice choice) return;
        if (choice.Source == BrowseRingtoneSource)
        {
            string? picked = BrowseForRingtone();
            if (picked != null)
            {
                string? copied = RegisterCustomRingtone(picked);
                if (copied != null)
                {
                    alarm.Ringtone = copied;
                    _failedRingtoneAlarmIds.Remove(alarm.Id);
                    RefreshRingtoneCombos();
                    SaveAlarms();
                    UpdateAlarmAudio();
                }
            }
            BuildAlarmRows();
            return;
        }
        // "(missing)" entries are handled gracefully: fall back to Chime and clean the combo.
        if (choice.Label.EndsWith("(missing)", StringComparison.OrdinalIgnoreCase))
        {
            alarm.Ringtone = "Chime";
            _failedRingtoneAlarmIds.Remove(alarm.Id);
            SaveAlarms();
            UpdateAlarmAudio();
            BuildAlarmRows();
            return;
        }
        alarm.Ringtone = choice.Source;
        _failedRingtoneAlarmIds.Remove(alarm.Id);
        SaveAlarms();
        UpdateAlarmAudio();
    }

    void BrowseRingtone_Click(object sender, RoutedEventArgs e)
    {
        string? picked = BrowseForRingtone();
        if (picked == null) return;
        string? copied = RegisterCustomRingtone(picked);
        if (copied == null)
        {
            ShowBanner("Ringtone", 3, "Could not add that audio file", "♪");
            return;
        }
        RefreshRingtoneCombos(topSelection: copied);
        BuildAlarmRows();
    }

    string? BrowseForRingtone()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose an alarm ringtone",
            Filter = "Audio files (*.wav;*.mp3;*.m4a)|*.wav;*.mp3;*.m4a",
            CheckFileExists = true,
            Multiselect = false
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    void TestRingtone_Click(object sender, RoutedEventArgs e)
    {
        if (_ringingAlarms.Count > 0)
        {
            ShowBanner("Alarm is ringing", 3, "Turn the alarm Off or Delete it before testing a ringtone", "♪");
            return;
        }
        if (ClockRingtoneCombo.SelectedItem is not RingtoneChoice choice) return;
        StartAlarmAudio(choice.Source, null, test: true);
    }

    void UpdateAlarmAudio()
    {
        AlarmEntry? active = _alarms.FirstOrDefault(alarm => _ringingAlarms.Contains(alarm.Id) && alarm.Enabled && alarm.SoundEnabled && !_failedRingtoneAlarmIds.Contains(alarm.Id));
        if (active != null)
        {
            if (_playingAlarmId == active.Id && !_alarmRingtoneTestActive &&
                string.Equals(_playingRingtoneSource, active.Ringtone, StringComparison.OrdinalIgnoreCase)) return;
            StartAlarmAudio(active.Ringtone, active.Id, test: false);
        }
        else if (_playingAlarmId != null)
            StopAlarmAudio(closePlayer: true);
    }

    void StartAlarmAudio(string ringtone, string? alarmId, bool test)
    {
        string? path = ResolveRingtonePath(ringtone);
        if (path == null)
        {
            if (!test && alarmId != null) _failedRingtoneAlarmIds.Add(alarmId);
            if (!test) StopAlarmAudio(closePlayer: true);
            if (test) ShowBanner("Ringtone unavailable", 4, "Choose a supported WAV, MP3, or M4A file", "♪");
            return;
        }
        StopAlarmAudio(closePlayer: true);
        _playingAlarmId = alarmId;
        _playingRingtoneSource = ringtone;
        _alarmRingtoneTestActive = test;
        try
        {
            _alarmAudio.Volume = 0.85;
            _alarmAudio.Open(new Uri(path, UriKind.Absolute));
            if (test)
            {
                _alarmAudioTestTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _alarmAudioTestTimer.Tick += (_, _) => StopAlarmAudio(closePlayer: true);
                _alarmAudioTestTimer.Start();
            }
        }
        catch (Exception ex)
        {
            if (!test && alarmId != null) _failedRingtoneAlarmIds.Add(alarmId);
            StopAlarmAudio(closePlayer: true);
            if (test) ShowBanner("Ringtone unavailable", 4, ex.Message, "♪");
        }
    }

    string? ResolveRingtonePath(string ringtone)
    {
        if (BuiltInRingtones.Any(item => item.Source.Equals(ringtone, StringComparison.OrdinalIgnoreCase)))
            return EnsureBuiltInRingtone(ringtone);
        string extension = Path.GetExtension(ringtone);
        return File.Exists(ringtone) && extension is not null &&
               new[] { ".wav", ".mp3", ".m4a" }.Contains(extension, StringComparer.OrdinalIgnoreCase)
            ? ringtone
            : null;
    }

    static string? EnsureBuiltInRingtone(string name)
    {
        try
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch", "ringtones");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"{name.Replace(' ', '-')}.wav");
            if (File.Exists(path)) return path;

            (double Frequency, int DurationMs)[] notes = name switch
            {
                "Digital" => new[] { (1046.50, 110), (0.0, 65), (1318.51, 110), (0.0, 65), (1567.98, 220), (0.0, 120) },
                "Gentle Bell" => new[] { (523.25, 350), (659.25, 420), (783.99, 650), (0.0, 180) },
                _ => new[] { (659.25, 240), (783.99, 300), (1046.50, 550), (0.0, 180) }
            };
            const int sampleRate = 22050;
            var samples = new List<short>();
            foreach (var (frequency, durationMs) in notes)
            {
                int frames = sampleRate * durationMs / 1000;
                for (int frame = 0; frame < frames; frame++)
                {
                    double envelope = frequency <= 0 ? 0 : Math.Min(1, frame / (sampleRate * 0.015)) * Math.Exp(-2.4 * frame / frames);
                    double wave = frequency <= 0 ? 0 : Math.Sin(2 * Math.PI * frequency * frame / sampleRate);
                    samples.Add((short)(wave * envelope * 14000));
                }
            }
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);
            int dataLength = samples.Count * sizeof(short);
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + dataLength);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(sampleRate);
            writer.Write(sampleRate * sizeof(short));
            writer.Write((short)sizeof(short));
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(dataLength);
            foreach (short sample in samples) writer.Write(sample);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Debug.WriteLine($"Could not create built-in ringtone: {ex.Message}");
            return null;
        }
    }

    void AlarmAudio_MediaOpened(object? sender, EventArgs e)
    {
        if (_alarmRingtoneTestActive || (_playingAlarmId != null && _ringingAlarms.Contains(_playingAlarmId)))
            _alarmAudio.Play();
    }

    void AlarmAudio_MediaEnded(object? sender, EventArgs e)
    {
        if (_alarmRingtoneTestActive)
        {
            StopAlarmAudio(closePlayer: true);
            return;
        }
        if (_playingAlarmId != null && _ringingAlarms.Contains(_playingAlarmId))
        {
            _alarmAudio.Position = TimeSpan.Zero;
            _alarmAudio.Play();
        }
    }

    void AlarmAudio_MediaFailed(object? sender, ExceptionEventArgs e)
    {
        bool wasTest = _alarmRingtoneTestActive;
        if (!wasTest && _playingAlarmId != null) _failedRingtoneAlarmIds.Add(_playingAlarmId);
        StopAlarmAudio(closePlayer: true);
        if (wasTest) ShowBanner("Ringtone playback failed", 4, e.ErrorException.Message, "♪");
    }

    void StopAlarmAudio(bool closePlayer = false)
    {
        _alarmAudioTestTimer?.Stop();
        _alarmAudioTestTimer = null;
        _alarmRingtoneTestActive = false;
        _playingAlarmId = null;
        _playingRingtoneSource = null;
        try
        {
            _alarmAudio.Stop();
            if (closePlayer) _alarmAudio.Close();
        }
        catch { }
    }

    void AlarmDelete_Click(object sender, RoutedEventArgs e)
    {
        if (FindAlarm(sender) is not AlarmEntry alarm) return;
        _ringingAlarms.Remove(alarm.Id);
        _failedRingtoneAlarmIds.Remove(alarm.Id);
        // If this alarm was the sole user of a custom ringtone, drop the ringtone from the saved list.
        string ringtone = alarm.Ringtone;
        _alarms.Remove(alarm);
        bool isCustom = !BuiltInRingtones.Any(r => r.Source.Equals(ringtone, StringComparison.OrdinalIgnoreCase));
        if (isCustom && !_alarms.Any(a => a.Ringtone.Equals(ringtone, StringComparison.OrdinalIgnoreCase)))
        {
            RemoveCustomRingtone(ringtone);
            return;
        }
        SaveAlarms();
        BuildAlarmRows();
        UpdateAlarmAudio();
    }

    void CheckAlarms()
    {
        if (_alarms.Count == 0) return;
        DateTime now = DateTime.Now;
        bool changed = false;
        foreach (AlarmEntry alarm in _alarms.Where(item => item.Enabled).ToArray())
        {
            bool snoozedDue = alarm.SnoozeUntilLocal is DateTime snoozeUntil && now >= snoozeUntil;
            if (alarm.SnoozeUntilLocal is DateTime pending && now < pending) continue;
            bool scheduledNow = alarm.LastFiredLocalDate?.Date != now.Date && alarm.Time == now.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (!snoozedDue && !scheduledNow) continue;
            alarm.SnoozeUntilLocal = null;
            if (scheduledNow) alarm.LastFiredLocalDate = now.Date;
            _ringingAlarms.Add(alarm.Id);
            ShowToast("⏰", alarm.Label, snoozedDue ? "Snoozed alarm" : "Alarm", 10);
            changed = true;
        }
        if (changed)
        {
            SaveAlarms();
            BuildAlarmRows();
        }
        UpdateAlarmAudio();
    }

    // =====================================================
    // Translate (Google Translate endpoint + MyMemory fallback, atomic history)
    // =====================================================
    sealed class TranslateLanguageOption
    {
        public string Code { get; init; } = "";
        public string Name { get; init; } = "";
        public string Label => Code == "auto" ? "Auto-detect" : Name;
        public override string ToString() => Label;
    }

    sealed class TranslateHistoryEntry
    {
        public string SourceLang { get; set; } = "auto";
        public string TargetLang { get; set; } = "en";
        public string SourceText { get; set; } = "";
        public string TranslatedText { get; set; } = "";
        public DateTime Utc { get; set; }
        [JsonIgnore] public string InputPreview => Preview(SourceText);
        [JsonIgnore] public string OutputPreview => Preview(TranslatedText);
        [JsonIgnore] public string Meta => $"{LanguageLabel(SourceLang)} → {LanguageLabel(TargetLang)} · {Utc.ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.InvariantCulture)}";
        static string Preview(string value)
        {
            string flat = string.Join(" ", (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return flat.Length > 72 ? flat[..72] + "…" : flat;
        }
        static string LanguageLabel(string code) => code == "auto" ? "Auto" : (TranslateLanguages.FirstOrDefault(l => l.Code == code)?.Name ?? code.ToUpperInvariant());
    }

    sealed class TranslateStore
    {
        public string SourceLang { get; set; } = "auto";
        public string TargetLang { get; set; } = "ta";
        public List<TranslateHistoryEntry> Recent { get; set; } = new();
    }

    const int TranslateMaxHistory = 20;
    const int TranslateMaxChars = 5000;
    const int TranslateDebounceMs = 900;
    const int TranslateTimeoutSeconds = 12;

    static readonly TranslateLanguageOption[] TranslateLanguages =
    {
        new() { Code = "auto", Name = "Auto-detect" },
        new() { Code = "en", Name = "English" },
        new() { Code = "ta", Name = "Tamil" },
        new() { Code = "hi", Name = "Hindi" },
        new() { Code = "si", Name = "Sinhala" },
        new() { Code = "te", Name = "Telugu" },
        new() { Code = "ml", Name = "Malayalam" },
        new() { Code = "kn", Name = "Kannada" },
        new() { Code = "bn", Name = "Bengali" },
        new() { Code = "mr", Name = "Marathi" },
        new() { Code = "gu", Name = "Gujarati" },
        new() { Code = "pa", Name = "Punjabi" },
        new() { Code = "ur", Name = "Urdu" },
        new() { Code = "ar", Name = "Arabic" },
        new() { Code = "fr", Name = "French" },
        new() { Code = "de", Name = "German" },
        new() { Code = "es", Name = "Spanish" },
        new() { Code = "it", Name = "Italian" },
        new() { Code = "pt", Name = "Portuguese" },
        new() { Code = "ru", Name = "Russian" },
        new() { Code = "zh-CN", Name = "Chinese (Simplified)" },
        new() { Code = "ja", Name = "Japanese" },
        new() { Code = "ko", Name = "Korean" },
        new() { Code = "th", Name = "Thai" },
        new() { Code = "id", Name = "Indonesian" },
        new() { Code = "ms", Name = "Malay" },
        new() { Code = "tr", Name = "Turkish" },
        new() { Code = "nl", Name = "Dutch" },
        new() { Code = "pl", Name = "Polish" },
        new() { Code = "sv", Name = "Swedish" },
        new() { Code = "vi", Name = "Vietnamese" },
        new() { Code = "uk", Name = "Ukrainian" }
    };

    static readonly System.Text.Json.JsonSerializerOptions TranslateJsonOptions = new() { WriteIndented = true };
    static readonly HttpClient TranslateHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    static string TranslateFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch", "translate.json");

    readonly ObservableCollection<TranslateHistoryEntry> _translateRecent = new();
    readonly CancellationTokenSource _translateStop = new();
    CancellationTokenSource? _translateCts;
    CancellationTokenSource? _translateDebounceCts;
    DispatcherTimer? _translateSaveTimer;
    DispatcherTimer? _translateStatusTimer;
    bool _translateInitialized;
    bool _translateLoading;
    bool _translateSuppress;
    bool _translateShowRecent;
    string _translateLastSource = "";
    int _translateRequestId;

    bool IsTranslateDropdownOpen =>
        TranslateSourceCombo?.IsDropDownOpen == true || TranslateTargetCombo?.IsDropDownOpen == true;

    void InitializeTranslate()
    {
        _translateSuppress = true;
        try
        {
            TranslateSourceCombo.ItemsSource = TranslateLanguages;
            TranslateTargetCombo.ItemsSource = TranslateLanguages.Where(l => l.Code != "auto").ToList();
        }
        finally { _translateSuppress = false; }

        var store = LoadTranslateStore();
        string source = TranslateLanguages.Any(l => l.Code == store.SourceLang) ? store.SourceLang : "auto";
        string target = TranslateLanguages.Any(l => l.Code == store.TargetLang && l.Code != "auto") ? store.TargetLang : "ta";
        _translateSuppress = true;
        try
        {
            TranslateSourceCombo.SelectedItem = TranslateLanguages.First(l => l.Code == source);
            TranslateTargetCombo.SelectedItem = TranslateLanguages.First(l => l.Code == target);
            foreach (TranslateHistoryEntry entry in store.Recent.Take(TranslateMaxHistory))
            {
                entry.SourceText ??= "";
                entry.TranslatedText ??= "";
                entry.SourceLang = string.IsNullOrWhiteSpace(entry.SourceLang) ? "auto" : entry.SourceLang;
                entry.TargetLang = string.IsNullOrWhiteSpace(entry.TargetLang) ? "en" : entry.TargetLang;
                _translateRecent.Add(entry);
            }
        }
        finally { _translateSuppress = false; }

        TranslateRecentList.ItemsSource = _translateRecent;
        _translateSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _translateSaveTimer.Tick += (_, _) =>
        {
            _translateSaveTimer.Stop();
            SaveTranslateAtomic();
        };
        _translateInitialized = true;
        RefreshTranslateUi();
    }

    TranslateStore LoadTranslateStore()
    {
        try
        {
            if (!File.Exists(TranslateFilePath)) return new TranslateStore();
            var store = JsonSerializer.Deserialize<TranslateStore>(File.ReadAllText(TranslateFilePath), TranslateJsonOptions);
            if (store == null) return new TranslateStore();
            store.Recent ??= new List<TranslateHistoryEntry>();
            store.Recent.RemoveAll(e => e == null || (string.IsNullOrWhiteSpace(e.SourceText) && string.IsNullOrWhiteSpace(e.TranslatedText)));
            return store;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Trace.TraceError($"Translate load failed: {ex}");
            return new TranslateStore();
        }
    }

    void SaveTranslateAtomic()
    {
        if (!_translateInitialized) return;
        string? temporaryPath = null;
        try
        {
            var store = new TranslateStore
            {
                SourceLang = (TranslateSourceCombo.SelectedItem as TranslateLanguageOption)?.Code ?? "auto",
                TargetLang = (TranslateTargetCombo.SelectedItem as TranslateLanguageOption)?.Code ?? "ta",
                Recent = _translateRecent.Take(TranslateMaxHistory).ToList()
            };
            string directory = Path.GetDirectoryName(TranslateFilePath)!;
            Directory.CreateDirectory(directory);
            temporaryPath = Path.Combine(directory, $"translate.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(store, TranslateJsonOptions));
            if (File.Exists(TranslateFilePath)) File.Replace(temporaryPath, TranslateFilePath, null);
            else File.Move(temporaryPath, TranslateFilePath);
            temporaryPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Trace.TraceError($"Translate save failed: {ex}");
        }
        finally
        {
            if (temporaryPath != null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceError($"Translate temporary-file cleanup failed: {ex}");
                }
            }
        }
    }

    void ScheduleTranslateSave()
    {
        _translateSaveTimer?.Stop();
        _translateSaveTimer?.Start();
    }

    void FlushTranslateSave()
    {
        _translateSaveTimer?.Stop();
        SaveTranslateAtomic();
    }

    void StopTranslateWork()
    {
        _translateDebounceCts?.Cancel();
        _translateDebounceCts?.Dispose();
        _translateDebounceCts = null;
        CancelTranslateRequest();
        _translateStatusTimer?.Stop();
        _translateStatusTimer = null;
        _translateStop.Cancel();
    }

    void CancelTranslateRequest()
    {
        _translateCts?.Cancel();
        _translateCts?.Dispose();
        _translateCts = null;
    }

    void OnTranslateTabShown()
    {
        RefreshTranslateUi();
        if (!_translateShowRecent) TranslateInput.Focus();
    }

    string SelectedSourceCode => (TranslateSourceCombo.SelectedItem as TranslateLanguageOption)?.Code ?? "auto";
    string SelectedTargetCode => (TranslateTargetCombo.SelectedItem as TranslateLanguageOption)?.Code ?? "ta";

    void TranslateLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_translateSuppress) return;
        RefreshTranslateUi();
        ScheduleTranslateSave();
        ScheduleDebouncedTranslate();
    }

    void TranslateInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshTranslateUi();
        ScheduleDebouncedTranslate();
    }

    void TranslateInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            _ = RunTranslationAsync(manual: true);
        }
    }

    void TranslatePaste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
            if (string.IsNullOrEmpty(text))
            {
                SetTranslateStatus("Clipboard has no text to paste.", "#F0B35A");
                return;
            }
            MarkClipboardHandled();
            TranslateInput.Text = text;
            TranslateInput.Focus();
            TranslateInput.CaretIndex = text.Length;
        }
        catch (Exception ex) when (ex is ExternalException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            SetTranslateStatus("Could not read the clipboard: " + ex.Message, "#FF7C9C");
        }
    }

    void TranslateClear_Click(object sender, RoutedEventArgs e)
    {
        _translateDebounceCts?.Cancel();
        CancelTranslateRequest();
        _translateLoading = false;
        _translateLastSource = "";
        TranslateInput.Text = "";
        TranslateOutput.Text = "";
        SetTranslateStatus("Cleared.", "#8C8E9A");
        RefreshTranslateUi();
        TranslateInput.Focus();
    }

    void TranslateSwap_Click(object sender, RoutedEventArgs e)
    {
        _translateSuppress = true;
        try
        {
            string source = SelectedSourceCode;
            string target = SelectedTargetCode;
            if (source == "auto")
            {
                // Auto-detect cannot be a target: use the last manual source, or English as a sensible default.
                string fallback = (TranslateTargetCombo.SelectedItem as TranslateLanguageOption)?.Code == "en" ? "ta" : "en";
                TranslateSourceCombo.SelectedItem = TranslateLanguages.FirstOrDefault(l => l.Code == target);
                TranslateTargetCombo.SelectedItem = TranslateLanguages.FirstOrDefault(l => l.Code == fallback);
            }
            else
            {
                TranslateSourceCombo.SelectedItem = TranslateLanguages.FirstOrDefault(l => l.Code == target);
                TranslateTargetCombo.SelectedItem = TranslateLanguages.FirstOrDefault(l => l.Code == source);
            }
        }
        finally { _translateSuppress = false; }

        string input = TranslateInput.Text;
        string output = TranslateOutput.Text;
        TranslateInput.Text = output;
        TranslateOutput.Text = input;
        _translateLastSource = output;
        SetTranslateStatus("Swapped languages.", "#8C8E9A");
        RefreshTranslateUi();
        ScheduleTranslateSave();
    }

    void TranslateGo_Click(object sender, RoutedEventArgs e) => _ = RunTranslationAsync(manual: true);

    void TranslateCopy_Click(object sender, RoutedEventArgs e)
    {
        string text = TranslateOutput.Text;
        if (string.IsNullOrEmpty(text))
        {
            SetTranslateStatus("Nothing to copy yet.", "#F0B35A");
            return;
        }
        try
        {
            Clipboard.SetText(text);
            MarkClipboardHandled();
            SetTranslateStatus("Copied translation to clipboard.", "#5AD18F");
        }
        catch (Exception ex) when (ex is ExternalException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            SetTranslateStatus("Could not copy: " + ex.Message, "#FF7C9C");
        }
    }

    void TranslateRecentToggle_Click(object sender, RoutedEventArgs e)
    {
        _translateShowRecent = !_translateShowRecent;
        if (_translateShowRecent && _translateRecent.Count == 0)
        {
            _translateShowRecent = false;
            SetTranslateStatus("No recent translations yet.", "#8C8E9A");
        }
        RefreshTranslateUi();
    }

    void TranslateRecent_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TranslateRecentList.SelectedItem is not TranslateHistoryEntry entry) return;
        _translateSuppress = true;
        try
        {
            TranslateSourceCombo.SelectedItem = TranslateLanguages.FirstOrDefault(l => l.Code == entry.SourceLang)
                ?? TranslateLanguages[0];
            TranslateTargetCombo.SelectedItem = TranslateLanguages.FirstOrDefault(l => l.Code == entry.TargetLang && l.Code != "auto")
                ?? TranslateLanguages.First(l => l.Code == "en");
        }
        finally { _translateSuppress = false; }
        TranslateInput.Text = entry.SourceText;
        TranslateOutput.Text = entry.TranslatedText;
        _translateLastSource = entry.SourceText;
        _translateShowRecent = false;
        TranslateRecentList.SelectedItem = null;
        SetTranslateStatus($"Restored recent translation ({entry.Meta}).", "#8C8E9A");
        RefreshTranslateUi();
    }

    void RefreshTranslateUi()
    {
        if (TranslateInput == null) return;
        string input = TranslateInput.Text ?? "";
        string output = TranslateOutput.Text ?? "";
        bool placeholderVisible = input.Length == 0 && !TranslateInput.IsKeyboardFocused;
        TranslateInputPlaceholder.Visibility = placeholderVisible ? Visibility.Visible : Visibility.Collapsed;
        TranslateOutputPlaceholder.Visibility = output.Length == 0 && !_translateLoading ? Visibility.Visible : Visibility.Collapsed;
        TranslateOutputPlaceholder.Text = _translateLoading ? "Translating..." : "Translation appears here";
        TranslateOutputView.Visibility = _translateShowRecent ? Visibility.Collapsed : Visibility.Visible;
        TranslateRecentList.Visibility = _translateShowRecent ? Visibility.Visible : Visibility.Collapsed;
        TranslateRecentButton.Content = _translateShowRecent ? "Back" : "Recent";
        TranslateGoButton.Content = _translateLoading ? "Cancel" : "Translate";
        TranslateGoButton.ToolTip = _translateLoading ? "Cancel the current translation" : "Translate now (Ctrl+Enter)";
        TranslateCopyButton.IsEnabled = output.Length > 0 && !_translateLoading;
        TranslateOutputHeader.Text = _translateLoading
            ? "TRANSLATION · WORKING..."
            : $"TRANSLATION · {LanguageName(SelectedTargetCode).ToUpperInvariant()}";
        TranslateRecentButton.ToolTip = _translateRecent.Count == 0
            ? "Recent translations (none yet)"
            : $"Show {_translateRecent.Count} recent translations";
    }

    static string LanguageName(string code) =>
        code == "auto" ? "Auto" : TranslateLanguages.FirstOrDefault(l => l.Code == code)?.Name ?? code;

    void SetTranslateStatus(string message, string colorHex)
    {
        if (TranslateStatus == null) return;
        TranslateStatus.Text = message;
        TranslateStatus.Foreground = Br(colorHex);
        _translateStatusTimer?.Stop();
    }

    // Debounced automatic translation while typing (skips the call when nothing changed).
    void ScheduleDebouncedTranslate()
    {
        if (!_translateInitialized) return;
        _translateDebounceCts?.Cancel();
        _translateDebounceCts?.Dispose();
        _translateDebounceCts = null;
        string text = (TranslateInput.Text ?? "").Trim();
        if (text.Length == 0)
        {
            // Emptying the box cancels any in-flight request and clears stale output.
            if (_translateLoading) { CancelTranslateRequest(); _translateLoading = false; }
            if (TranslateOutput.Text.Length > 0) TranslateOutput.Text = "";
            _translateLastSource = "";
            RefreshTranslateUi();
            return;
        }
        if (text == _translateLastSource) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_translateStop.Token);
        _translateDebounceCts = cts;
        _ = DebouncedTranslateAsync(cts.Token);
    }

    async Task DebouncedTranslateAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TranslateDebounceMs, token);
            token.ThrowIfCancellationRequested();
            await RunTranslationAsync(manual: false);
        }
        catch (OperationCanceledException) { }
    }

    async Task RunTranslationAsync(bool manual)
    {
        string text = (TranslateInput.Text ?? "").Trim();
        if (text.Length == 0)
        {
            if (manual)
            {
                SetTranslateStatus("Enter some text to translate first.", "#F0B35A");
                TranslateInput.Focus();
            }
            return;
        }

        // A click on Translate while a request is running behaves as Cancel.
        if (_translateLoading && manual)
        {
            CancelTranslateRequest();
            _translateLoading = false;
            SetTranslateStatus("Translation cancelled.", "#8C8E9A");
            RefreshTranslateUi();
            return;
        }

        if (text.Length > TranslateMaxChars) text = text[..TranslateMaxChars];
        string source = SelectedSourceCode;
        string target = SelectedTargetCode;
        if (source == target)
        {
            // Same language on both sides: nothing to call, echo the text as the result.
            TranslateOutput.Text = text;
            _translateLastSource = text;
            SetTranslateStatus("Source and target are the same language.", "#8C8E9A");
            RefreshTranslateUi();
            return;
        }
        if (!manual && text == _translateLastSource) return;

        int requestId = ++_translateRequestId;
        CancelTranslateRequest();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_translateStop.Token);
        _translateCts = cts;
        _translateLoading = true;
        SetTranslateStatus($"Translating to {LanguageName(target)}...", "#A1A1AA");
        RefreshTranslateUi();

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(TranslateTimeoutSeconds));
            string translated = await TranslateTextAsync(text, source, target, timeout.Token);
            if (requestId != _translateRequestId || cts.IsCancellationRequested) return;

            TranslateOutput.Text = translated;
            _translateLastSource = (TranslateInput.Text ?? "").Trim();
            _translateLoading = false;
            AddTranslateHistory(source, target, text, translated);
            SetTranslateStatus($"Translated • {LanguageName(source)} → {LanguageName(target)} • {translated.Length} chars", "#5AD18F");
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (ReferenceEquals(_translateStatusTimer, timer)) _translateStatusTimer = null;
                if (!_translateLoading && TranslateStatus.Text.StartsWith("Translated •", StringComparison.Ordinal))
                    SetTranslateStatus("Ready", "#8C8E9A");
            };
            _translateStatusTimer = timer;
            timer.Start();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Replaced by a newer request, cancelled by the user, or the window is closing.
            if (requestId == _translateRequestId && !_translateStop.IsCancellationRequested)
            {
                _translateLoading = false;
                SetTranslateStatus("Translation cancelled.", "#8C8E9A");
            }
        }
        catch (OperationCanceledException)
        {
            if (requestId == _translateRequestId)
            {
                _translateLoading = false;
                SetTranslateStatus("Request timed out. Check your connection and try again.", "#FF7C9C");
            }
        }
        catch (TranslateServiceException ex)
        {
            if (requestId == _translateRequestId)
            {
                _translateLoading = false;
                SetTranslateStatus(ex.Message, ex.Offline ? "#F0B35A" : "#FF7C9C");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            if (requestId == _translateRequestId)
            {
                _translateLoading = false;
                SetTranslateStatus("Offline or unreachable. Check your internet connection.", "#F0B35A");
            }
        }
        finally
        {
            if (requestId == _translateRequestId) RefreshTranslateUi();
        }
    }

    void AddTranslateHistory(string source, string target, string input, string output)
    {
        TranslateHistoryEntry? existing = _translateRecent.FirstOrDefault(e =>
            e.SourceLang == source && e.TargetLang == target && e.SourceText == input && e.TranslatedText == output);
        if (existing != null) _translateRecent.Remove(existing);
        _translateRecent.Insert(0, new TranslateHistoryEntry
        {
            SourceLang = source,
            TargetLang = target,
            SourceText = input,
            TranslatedText = output,
            Utc = DateTime.UtcNow
        });
        while (_translateRecent.Count > TranslateMaxHistory) _translateRecent.RemoveAt(_translateRecent.Count - 1);
        ScheduleTranslateSave();
    }

    sealed class TranslateServiceException : Exception
    {
        public bool Offline { get; }
        public TranslateServiceException(string message, bool offline = false) : base(message) => Offline = offline;
    }

    // Google's public gtx endpoint first; MyMemory is the fallback when Google is blocked or rate-limits.
    static async Task<string> TranslateTextAsync(string text, string source, string target, CancellationToken token)
    {
        Exception? googleError = null;
        try
        {
            string url =
                "https://translate.googleapis.com/translate_a/single?client=gtx&sl=" + Uri.EscapeDataString(source) +
                "&tl=" + Uri.EscapeDataString(target) + "&dt=t&dj=1&q=" + Uri.EscapeDataString(text);
            using var response = await TranslateHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            string body = await response.Content.ReadAsStringAsync(token);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Google Translate returned {(int)response.StatusCode}");
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("sentences", out JsonElement sentences) && sentences.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (JsonElement sentence in sentences.EnumerateArray())
                {
                    if (sentence.TryGetProperty("trans", out JsonElement trans) && trans.ValueKind == JsonValueKind.String)
                        sb.Append(trans.GetString());
                }
                string result = sb.ToString().Trim();
                if (result.Length > 0) return result;
            }
            throw new HttpRequestException("Google Translate returned an empty result.");
        }
        catch (HttpRequestException ex) { googleError = ex; }
        catch (JsonException ex) { googleError = ex; }

        // Fallback: MyMemory (free, no key). Auto-detect is resolved with a source=auto query.
        try
        {
            string pair = source == "auto" ? $"auto|{target}" : $"{source}|{target}";
            string url = "https://api.mymemory.translated.net/get?q=" + Uri.EscapeDataString(text) +
                "&langpair=" + Uri.EscapeDataString(pair);
            using var response = await TranslateHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            string body = await response.Content.ReadAsStringAsync(token);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Fallback translate returned {(int)response.StatusCode}", googleError);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("responseData", out JsonElement data) &&
                data.TryGetProperty("translatedText", out JsonElement translated) &&
                translated.ValueKind == JsonValueKind.String)
            {
                string result = translated.GetString()?.Trim() ?? "";
                if (result.Length > 0 && !result.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase)) return result;
            }
            if (doc.RootElement.TryGetProperty("responseStatus", out JsonElement status) && status.ValueKind == JsonValueKind.String)
                throw new HttpRequestException("Fallback translate: " + status.GetString(), googleError);
            throw new HttpRequestException("Fallback translate returned an empty result.", googleError);
        }
        catch (HttpRequestException fallbackError)
        {
            Trace.TraceError($"Translation failed. Google: {googleError?.Message} | Fallback: {fallbackError.Message}");
            bool networkFailure = fallbackError.InnerException is HttpRequestException or IOException
                || googleError?.InnerException is HttpRequestException or IOException;
            throw new TranslateServiceException(
                networkFailure
                    ? "Offline or unreachable. Check your internet connection."
                    : "Translation service unavailable right now. Try again in a moment.",
                offline: networkFailure);
        }
        catch (JsonException)
        {
            throw new TranslateServiceException("Translation service returned an unexpected response.");
        }
    }
}
