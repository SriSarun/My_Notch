using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Numerics;
using System.Text;
using System.Text.Json.Serialization;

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
            DetachClipboardListener();
        }

        Notch.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Collapsed;
        Application.Current.Shutdown();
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
    bool _timerRunning;
    DateTime _timerEnd;
    int _pomo; // 0 none, 1 focus, 2 break

    string FormatRemaining()
    {
        var r = _timerEnd - DateTime.Now;
        if (r < TimeSpan.Zero) r = TimeSpan.Zero;
        return $"{(int)r.TotalMinutes:00}:{r.Seconds:00}";
    }

    void TimerStart_Click(object sender, RoutedEventArgs e)
    {
        if (!double.TryParse(TimerMin.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) || m <= 0) return;
        _pomo = 0; _timerEnd = DateTime.Now.AddMinutes(m); _timerRunning = true;
    }

    void TimerPomo_Click(object sender, RoutedEventArgs e)
    {
        _pomo = 1; _timerEnd = DateTime.Now.AddMinutes(25); _timerRunning = true;
        ShowBanner("Focus", 4, "25 minutes", "⏱");
    }

    void TimerStop_Click(object sender, RoutedEventArgs e) { _timerRunning = false; _pomo = 0; TimerText.Text = "--:--"; }

    void TimerTick()
    {
        if (!_timerRunning) return;
        TimerText.Text = FormatRemaining();
        if (DateTime.Now < _timerEnd) return;
        if (_pomo == 1) { _pomo = 2; _timerEnd = DateTime.Now.AddMinutes(5); ShowBanner("Focus done", 12, "Break for 5 minutes", "⏱"); }
        else if (_pomo == 2) { _pomo = 1; _timerEnd = DateTime.Now.AddMinutes(25); ShowBanner("Break over", 12, "Back to focus", "⏱"); }
        else { _timerRunning = false; TimerText.Text = "--:--"; ShowBanner("Timer finished", 12, "", "⏱"); }
    }

    // =====================================================
    // Reminders and events
    // =====================================================
    void RefreshEvents()
    {
        var upcoming = _st.Events.Where(x => !x.Done && x.When >= DateTime.Now)
            .OrderBy(x => x.When).ToList();
        EventList.ItemsSource = upcoming;
        var next = upcoming.FirstOrDefault();
        NextText.Text = next != null ? $"Next: {next.Text}, {next.When:ddd HH:mm}"
            : GetNextHolidayText() ?? "No upcoming events";
    }

    string? GetNextHolidayText()
    {
        var holidays = _holidays
            .Where(x => x.Date.Date >= DateTime.Today)
            .OrderBy(x => x.Date)
            .Take(2)
            .ToList();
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

    void EventAdd_Click(object sender, RoutedEventArgs e)
    {
        var text = EventText.Text.Trim();
        if (text.Length == 0) return;
        DateTime when;
        var w = EventWhen.Text.Trim();
        if (double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out var mins)) when = DateTime.Now.AddMinutes(mins);
        else if (!DateTime.TryParse(w, out when)) { ShowBanner("Use minutes (15) or a date and time", 5); return; }
        _st.Events.Add(new EventItem { Text = text, When = when });
        _st.Save();
        EventText.Clear();
        RefreshEvents();
    }

    void EventDel_Click(object sender, RoutedEventArgs e)
    {
        if (EventList.SelectedItem is not EventItem it) return;
        _st.Events.Remove(it); _st.Save(); RefreshEvents();
    }

    void CheckEvents()
    {
        bool changed = false;
        foreach (var x in _st.Events.Where(v => !v.Done && v.When <= DateTime.Now).ToList())
        {
            x.Done = true; changed = true;
            ShowBanner("Reminder", 20, x.Text, "⏰");
        }
        if (changed) { _st.Save(); RefreshEvents(); }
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
            ApplyHolidayList(GetBuiltInHolidays(year));
            _holidayFallbackLoaded = true;
        }

        if (_liveHolidaysLoaded || _holidaysLoading || DateTime.UtcNow < _nextHolidayRetryUtc) return;
        _holidaysLoading = true;

        try
        {
            var liveHolidays = new List<HolidayItem>();
            bool allYearsHaveData = true;
            foreach (int holidayYear in new[] { year, year + 1 })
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

            if (liveHolidays.Count > 0)
                ApplyHolidayList(liveHolidays.Concat(GetBuiltInHolidays(year)).ToList());

            if (allYearsHaveData)
            {
                _liveHolidaysLoaded = true;
                _holidayRetryCount = 0;
                _nextHolidayRetryUtc = DateTime.MinValue;
            }
            else
            {
                ScheduleHolidayRetry($"Holiday data is not yet available for both {year} and {year + 1}.");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or
                                    TaskCanceledException or InvalidOperationException or IOException)
        {
            ScheduleHolidayRetry("Live holiday loading failed.", ex);
            HolidayText.Text = _holidays.Count == 0 ? "Offline holiday calendar"
                : string.Join("\n", _holidays.Take(4).Select(h => $"{h.Date:dd/MM/yyyy}   {h.Name}"));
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
        _holidays.Clear();
        _holidays.AddRange(holidays
            .Where(x => x.Date.Date >= DateTime.Today && !string.IsNullOrWhiteSpace(x.Name))
            .GroupBy(x => x.Date.Date)
            .Select(group => group.First())
            .OrderBy(x => x.Date));
        HolidayText.Text = _holidays.Count == 0 ? "None found"
            : string.Join("\n", _holidays.Take(4).Select(h => $"{h.Date:dd/MM/yyyy}   {h.Name}"));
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
        if (!string.Equals(_st.HolidayAlertDate, today, StringComparison.Ordinal))
        {
            _st.HolidayAlertDate = today;
            _st.HolidayAlertCount = 0;
            _st.HolidayAlertLastShownUtc = null;
            _st.HolidayAlertSlotsMinutes = GenerateHolidayAlertSlots();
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
        _st.HolidayAlertCount++;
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

    void BannerShow_Click(object sender, RoutedEventArgs e)
    {
        var t = BannerBox.Text.Trim();
        if (t.Length > 0) ShowBanner(t, 3600);
    }

    void BannerClear_Click(object sender, RoutedEventArgs e)
    {
        _bannerIcon = _bannerTitle = _bannerSub = null;
        _bannerUntil = DateTime.MinValue;
        RefreshCollapsed();
    }

    // =====================================================
    // Screenshot and OCR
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

    async void Shot_Click(object sender, RoutedEventArgs e)
    {
        var r = await PickRegion();
        if (r == null) return;
        var (x, y, w, h) = r.Value;
        var bmp = Capture(x, y, w, h);
        try { Clipboard.SetImage(bmp); MarkClipboardHandled(); }
        catch (Exception ex) { Settings.LogClipboardError("write image", ex); }
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "MyNotch");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"shot-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(file);
            enc.Save(fs);
            ShowBanner("Screenshot saved", 4);
        }
        catch { ShowBanner("Screenshot copied", 3); }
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
    // Speed test and latency
    // =====================================================
    readonly Queue<long> _pings = new();

    async void Speed_Click(object sender, RoutedEventArgs e)
    {
        SpeedText.Text = "Testing...";
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var sw = Stopwatch.StartNew();
            using var resp = await client.GetAsync("https://speed.cloudflare.com/__down?bytes=20000000", HttpCompletionOption.ResponseHeadersRead);
            using var st = await resp.Content.ReadAsStreamAsync();
            var buf = new byte[81920];
            long total = 0; int n;
            while ((n = await st.ReadAsync(buf)) > 0) total += n;
            sw.Stop();
            double mbps = total * 8 / 1e6 / sw.Elapsed.TotalSeconds;
            SpeedText.Text = $"Download {mbps:F1} Mbps  ({total / 1e6:F0} MB in {sw.Elapsed.TotalSeconds:F1} s)";
        }
        catch (Exception ex) { SpeedText.Text = "Failed: " + ex.Message; }
    }

    async Task PingOnce()
    {
        try
        {
            using var p = new System.Net.NetworkInformation.Ping();
            var r = await p.SendPingAsync("1.1.1.1", 1000);
            long ms = r.Status == System.Net.NetworkInformation.IPStatus.Success ? r.RoundtripTime : -1;
            _pings.Enqueue(ms);
            while (_pings.Count > 24) _pings.Dequeue();
            LatencyText.Text = ms < 0 ? "Latency: timeout" : $"Latency: {ms} ms";
            LatencyPanel.Children.Clear();
            foreach (var v in _pings)
            {
                LatencyPanel.Children.Add(new Rectangle
                {
                    Width = 6,
                    Margin = new Thickness(0, 0, 2, 0),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Height = v < 0 ? 50 : Math.Clamp(v / 3.0, 3, 50),
                    Fill = v < 0 ? Brushes.IndianRed : (Brush)Resources["Accent"]
                });
            }
        }
        catch { }
    }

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
    int _convRequestId;
    readonly List<UnitConversionRecent> _unitRecents = new();
    readonly List<UnitConversionRecent> _unitSearchHistory = new();
    readonly Dictionary<string, (TextBlock Time, TextBlock Offset)> _worldClockLabels = new(StringComparer.OrdinalIgnoreCase);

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

    async void Conv_Changed(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        int requestId = ++_convRequestId;
        var m = Regex.Match(ConvInput.Text.Trim(), @"^([\d.,\-]+)\s*([a-zA-Z]+)\s*(?:to|in|->)\s*([a-zA-Z]+)$", RegexOptions.IgnoreCase);
        if (!m.Success) { ConvResult.Text = "5 km to mi,  100 usd to inr,  30 c to f"; return; }
        if (!double.TryParse(m.Groups[1].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return;
        string a = m.Groups[2].Value.ToLowerInvariant(), b = m.Groups[3].Value.ToLowerInvariant();
        string? res = null;
        var temps = new[] { "c", "f", "k" };
        if (temps.Contains(a) && temps.Contains(b)) res = $"{FromC(ToC(v, a), b):0.##} {b.ToUpperInvariant()}";
        else if (Units.TryGetValue(a, out var ua) && Units.TryGetValue(b, out var ub) && ua.cat == ub.cat) res = $"{v * ua.f / ub.f:0.####} {b}";
        else if (a.Length == 3 && b.Length == 3)
        {
            ConvResult.Text = "Loading rates...";
            if (_rates == null) await LoadRates();
            if (requestId != _convRequestId) return;
            if (TryConvertCurrency(v, a, b, out double converted))
                res = $"{converted:0.##} {b.ToUpperInvariant()}";
            else if (_ratesError != null)
                res = "Live currency rates unavailable";
        }
        ConvResult.Text = res ?? "Unknown units";
    }

    // =====================================================
    // Weather, world clock, Bluetooth battery
    // =====================================================
    bool _weatherLoaded, _weatherLoading;
    int _weatherRequestId, _weatherView;
    WeatherSnapshot? _weatherSnapshot;

    sealed record WeatherHour(DateTime Time, double TemperatureC, int Code);
    sealed record WeatherDay(DateTime Date, double LowC, double HighC, int Code, string Sunrise, string Sunset);
    sealed record WeatherSnapshot(
        string City, double TemperatureC, double FeelsLikeC, double Humidity, double WindKmh,
        int Code, bool IsDay, double TodayHighC, double TodayLowC, DateTime Updated,
        IReadOnlyList<WeatherHour> Hours, IReadOnlyList<WeatherDay> Days);

    void WeatherGo_Click(object sender, RoutedEventArgs e)
    {
        _st.City = CityBox.Text.Trim();
        _st.Save();
        WeatherCityName.Text = string.IsNullOrWhiteSpace(_st.City) ? "Choose a city" : _st.City;
        CityBox.Visibility = Visibility.Collapsed;
        WeatherGoBtn.Visibility = Visibility.Collapsed;
        WeatherChangeCityBtn.Visibility = Visibility.Visible;
        _weatherLoaded = false;
        _weatherSnapshot = null;
        _ = LoadWeather();
    }

    void WeatherChangeCity_Click(object sender, RoutedEventArgs e)
    {
        CityBox.Text = _st.City;
        CityBox.Visibility = Visibility.Visible;
        WeatherGoBtn.Visibility = Visibility.Visible;
        WeatherChangeCityBtn.Visibility = Visibility.Collapsed;
        CityBox.Focus();
        CityBox.SelectAll();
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
                $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&current=temperature_2m,apparent_temperature,relative_humidity_2m,wind_speed_10m,weather_code,is_day&hourly=temperature_2m,weather_code&daily=temperature_2m_max,temperature_2m_min,weather_code,sunrise,sunset&forecast_days=5&timezone=auto");
            var w = await Http.GetStringAsync(url);
            using var wd = JsonDocument.Parse(w);
            if (requestId != _weatherRequestId) return;
            var cur = wd.RootElement.GetProperty("current");
            var hourly = wd.RootElement.GetProperty("hourly");
            var daily = wd.RootElement.GetProperty("daily");

            var hourlyTimes = hourly.GetProperty("time").EnumerateArray().Select(ParseWeatherTime).ToArray();
            var hourlyTemps = hourly.GetProperty("temperature_2m").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            var hourlyCodes = hourly.GetProperty("weather_code").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            int hourCount = Math.Min(hourlyTimes.Length, Math.Min(hourlyTemps.Length, hourlyCodes.Length));
            var hours = Enumerable.Range(0, hourCount)
                .Select(i => new WeatherHour(hourlyTimes[i], hourlyTemps[i], hourlyCodes[i])).ToArray();

            var dailyTimes = daily.GetProperty("time").EnumerateArray().Select(ParseWeatherTime).ToArray();
            var dailyLows = daily.GetProperty("temperature_2m_min").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            var dailyHighs = daily.GetProperty("temperature_2m_max").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            var dailyCodes = daily.GetProperty("weather_code").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var sunrises = daily.GetProperty("sunrise").EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
            var sunsets = daily.GetProperty("sunset").EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
            int dayCount = new[] { dailyTimes.Length, dailyLows.Length, dailyHighs.Length, dailyCodes.Length, sunrises.Length, sunsets.Length }.Min();
            var days = Enumerable.Range(0, dayCount)
                .Select(i => new WeatherDay(dailyTimes[i], dailyLows[i], dailyHighs[i], dailyCodes[i], sunrises[i], sunsets[i]))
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
                days);
            WeatherCityName.Text = name;
            _weatherLoaded = true;
            RenderWeather();
        }
        catch
        {
            if (requestId != _weatherRequestId) return;
            _weatherLoaded = false;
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
        WeatherUpdatedText.Text = $"Updated {weather.Updated:HH:mm}\nWeather data by Open-Meteo";
        HomeWeatherIcon.Text = WeatherGlyph(weather.Code, weather.IsDay);
        HomeWeatherCity.Text = weather.City;
        HomeWeatherCondition.Text = WeatherName(weather.Code);
        HomeWeatherTemp.Text = FormatTemperature(weather.TemperatureC);
        HomeWeatherRange.Text = $"H {FormatTemperature(weather.TodayHighC)} · L {FormatTemperature(weather.TodayLowC)}";
        WeatherDetailsText.Text =
            $"Feels like {FormatTemperature(weather.FeelsLikeC)}  ·  Humidity {weather.Humidity:0}%\n" +
            $"Wind {weather.WindKmh:0.#} km/h\n" +
            $"Sunrise {weather.Days.FirstOrDefault()?.Sunrise.Split('T').LastOrDefault()}  ·  " +
            $"Sunset {weather.Days.FirstOrDefault()?.Sunset.Split('T').LastOrDefault()}";

        HourlyWeatherPanel.Children.Clear();
        int start = weather.Hours.ToList().FindIndex(h => h.Time >= weather.Updated);
        if (start < 0) start = 0;
        for (int i = start; i < Math.Min(weather.Hours.Count, start + 6); i++)
        {
            var hour = weather.Hours[i];
            AddWeatherCard(HourlyWeatherPanel, i == start ? "Now" : hour.Time.ToString("HH:mm"),
                WeatherGlyph(hour.Code), FormatTemperature(hour.TemperatureC));
        }

        FiveDayWeatherPanel.Children.Clear();
        for (int i = 0; i < Math.Min(weather.Days.Count, 5); i++)
        {
            var day = weather.Days[i];
            AddWeatherCard(FiveDayWeatherPanel, i == 0 ? "Today" : day.Date.ToString("ddd"),
                WeatherGlyph(day.Code), FormatTemperature(day.HighC), FormatTemperature(day.LowC));
        }
    }

    static void AddWeatherCard(Panel panel, string label, string icon, string primary, string? secondary = null)
    {
        var card = new StackPanel
        {
            Width = secondary == null ? 48 : 56,
            Margin = new Thickness(2, 0, 2, 0),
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
        panel.Children.Add(card);
    }

    static readonly (string Name, string Id)[] Zones =
    {
        ("New York", "Eastern Standard Time"), ("London", "GMT Standard Time"), ("Dubai", "Arabian Standard Time"),
        ("India", "India Standard Time"), ("Singapore", "Singapore Standard Time"), ("Tokyo", "Tokyo Standard Time")
    };

    void UpdateWorld()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{"Local",-11}{DateTime.Now:HH:mm}");
        foreach (var (n, id) in Zones)
        {
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(id);
                sb.AppendLine($"{n,-11}{TimeZoneInfo.ConvertTime(DateTime.Now, tz):HH:mm}");
            }
            catch { }
        }
        WorldText.Text = sb.ToString();
    }

    void InitializeWorldClockChoices()
    {
        ClockCityCombo.ItemsSource = Zones.Select(zone => zone.Name).ToArray();
        ClockCityCombo.SelectedIndex = 0;
        if (_st.WorldClockIds.Count == 0)
        {
            _st.WorldClockIds.Add("Eastern Standard Time");
            _st.WorldClockIds.Add("GMT Standard Time");
        }
    }

    void BuildWorldClockRows()
    {
        WorldClockList.Children.Clear();
        _worldClockLabels.Clear();
        foreach (string id in _st.WorldClockIds.Distinct(StringComparer.OrdinalIgnoreCase).Take(6))
        {
            var zone = Zones.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(zone.Id)) continue;

            var row = new Grid { Margin = new Thickness(0, 0, 0, 7) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var description = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            description.Children.Add(new TextBlock
            {
                Text = zone.Name,
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White
            });
            var offsetText = new TextBlock { FontSize = 12, Foreground = Br("#8C8E9A"), Margin = new Thickness(0, 1, 0, 0) };
            description.Children.Add(offsetText);
            row.Children.Add(description);

            var timeText = new TextBlock
            {
                FontSize = 21,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 6, 0)
            };
            Grid.SetColumn(timeText, 1);
            row.Children.Add(timeText);

            var removeButton = new Button
            {
                Content = "×",
                Tag = id,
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
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 7, 8, 7),
                Child = row
            };
            WorldClockList.Children.Add(card);
            _worldClockLabels[id] = (timeText, offsetText);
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

    void UpdateWorldClockPage()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        ClockLocalTimeText.Text = now.ToLocalTime().ToString("HH:mm");
        ClockLocalDateText.Text = now.ToLocalTime().ToString("dddd, d MMMM yyyy");
        var localZone = TimeZoneInfo.Local;
        ClockLocalZoneText.Text = $"{localZone.StandardName}  ·  UTC{FormatUtcOffset(localZone.GetUtcOffset(now))}";

        foreach (var (id, labels) in _worldClockLabels)
        {
            try
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                var local = TimeZoneInfo.ConvertTime(now, zone);
                labels.Time.Text = local.ToString("HH:mm");
                labels.Offset.Text = $"{zone.StandardName}  ·  UTC{FormatUtcOffset(zone.GetUtcOffset(now))}";
            }
            catch (TimeZoneNotFoundException)
            {
                labels.Time.Text = "--:--";
                labels.Offset.Text = "Time zone unavailable";
            }
            catch (InvalidTimeZoneException)
            {
                labels.Time.Text = "--:--";
                labels.Offset.Text = "Time zone unavailable";
            }
        }
    }

    static string FormatUtcOffset(TimeSpan offset) =>
        $"{(offset < TimeSpan.Zero ? "-" : "+")}{offset.Duration():hh\\:mm}";

    void ClockAddCity_Click(object sender, RoutedEventArgs e)
    {
        if (ClockCityCombo.SelectedItem is not string city) return;
        var zone = Zones.FirstOrDefault(item => item.Name.Equals(city, StringComparison.Ordinal));
        if (string.IsNullOrEmpty(zone.Id)) return;
        if (_st.WorldClockIds.Contains(zone.Id, StringComparer.OrdinalIgnoreCase))
        {
            ShowBanner(city, 3, "Already on your world clock", "🕒");
            return;
        }
        if (_st.WorldClockIds.Count >= 6)
        {
            ShowBanner("World clock", 3, "Up to six cities can be shown", "🕒");
            return;
        }

        _st.WorldClockIds.Add(zone.Id);
        _st.Save();
        BuildWorldClockRows();
    }

    void ClockRemoveCity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        _st.WorldClockIds.RemoveAll(existing => existing.Equals(id, StringComparison.OrdinalIgnoreCase));
        _st.Save();
        BuildWorldClockRows();
    }

    async void BtRefresh_Click(object sender, RoutedEventArgs e)
    {
        BtText.Text = "Reading...";
        var o = await Ps("Get-PnpDevice -Class Bluetooth -PresentOnly | ForEach-Object { $p = Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName '{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2' -ErrorAction SilentlyContinue; if ($p -and $p.Data) { $_.FriendlyName + '|' + $p.Data } }");
        var lines = o.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Select(l => l.Split('|')).Where(a => a.Length == 2).Select(a => $"{a[0]}: {a[1]}%").ToList();
        BtText.Text = lines.Count > 0 ? string.Join("\n", lines) : "No device reports battery level";
    }
}
