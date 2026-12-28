namespace MyNotch;

using System.Diagnostics;
using System.Text.Json.Serialization;

public class LaunchItem
{
    public string Name { get; set; } = "";
    public string Target { get; set; } = "";
    public override string ToString() => Name;
}

public class EventItem
{
    public string Text { get; set; } = "";
    public DateTime When { get; set; }
    public bool Done { get; set; }
    public override string ToString() => $"{When:dd MMM HH:mm}  {Text}";

    [JsonIgnore]
    public DateTime EffectiveWhen => When.Kind == DateTimeKind.Utc ? When.ToLocalTime() : When;

    public EventItem ToLocalStorage() => new()
    {
        Text = Text,
        When = EffectiveWhen,
        Done = Done
    };
}

/// <summary>Row model for the Focus &amp; Time reminders side list (time remaining updates live).</summary>
public sealed class ReminderRow : System.ComponentModel.INotifyPropertyChanged
{
    public EventItem Item { get; }

    public ReminderRow(EventItem item) => Item = item;

    public string Text => Item.Text;
    public bool Done => Item.Done;
    public string WhenText => Item.EffectiveWhen.ToString("ddd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    public string RemainingText => FormatRemaining(Item.Done, Item.EffectiveWhen, DateTime.Now);
    public string StatusLine => $"{RemainingText} · {WhenText}";
    public string ToggleLabel => Done ? "Restore" : "Done";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Re-notifies the time-dependent bindings (called once per second by the slow tick).</summary>
    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(RemainingText)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(WhenText)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StatusLine)));
    }

    public static string FormatRemaining(bool done, DateTime when, DateTime now)
    {
        if (done) return "Done";
        TimeSpan span = when - now;
        if (span.TotalSeconds <= 0) return "Due now";
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays}d {span.Hours}h";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
        if (span.TotalMinutes >= 1) return $"{(int)span.TotalMinutes}m {span.Seconds:00}s";
        return $"{Math.Max(0, span.Seconds)}s";
    }
}

public sealed class UnitConversionRecent
{
    public string Category { get; set; } = "Currency";
    public double Value { get; set; }
    public string InputText { get; set; } = "";
    public string From { get; set; } = "USD";
    public string To { get; set; } = "INR";
    public string Result { get; set; } = "";
}

public sealed class WorldClockCity
{
    public string Label { get; set; } = "";
    public string TimeZoneId { get; set; } = "";
    public override string ToString() => Label;
}

public sealed class AlarmEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Time { get; set; } = "07:00";
    public string Label { get; set; } = "Alarm";
    public bool Enabled { get; set; } = true;
    public bool SoundEnabled { get; set; } = true;
    public string Ringtone { get; set; } = "Chime";
    public DateTime? LastFiredLocalDate { get; set; }
    public DateTime? SnoozeUntilLocal { get; set; }
}

public class Settings
{
    public int Theme { get; set; } = 0;
    public bool ThemeDefaultMigrated { get; set; }
    public int EyeStyle { get; set; }
    public int ScaleIndex { get; set; } = 2;
    public double NotchScale { get; set; } = 1.0;
    public double NotchWidth { get; set; } = 180;
    public double NotchHeight { get; set; } = 34;
    public double? NotchLeft { get; set; }
    public double? NotchTop { get; set; }
    public string City { get; set; } = "";
    public bool WeatherFahrenheit { get; set; }
    public List<string> WeatherRecentCities { get; set; } = new();
    public List<string> WeatherPinnedCities { get; set; } = new() { "Palampiddi" };
    public List<string> WorldClockIds { get; set; } = new() { "Eastern Standard Time", "GMT Standard Time" };
    public List<WorldClockCity> WorldClockCities { get; set; } = new();
    public string WorldClockReferenceLabel { get; set; } = "";
    public string WorldClockReferenceTimeZoneId { get; set; } = "";
    public bool ClockUse24Hour { get; set; }
    public bool Invisible { get; set; }
    public string Notes { get; set; } = "";
    public bool Startup { get; set; }
    public bool EyesEnabled { get; set; } = true;
    public bool TimeBatteryPillEnabled { get; set; } = true;
    public bool MusicInNotch { get; set; }
    public bool EdgeLightEnabled { get; set; }
    public int EdgeLightStyle { get; set; }
    public int AnimationSpeed { get; set; } = 1;

    public string VisibilityMode { get; set; } = "Smart";
    public string WindowMode { get; set; } = "Notch";
    public double? DesktopLeft { get; set; }
    public double? DesktopTop { get; set; }
    public double? DesktopWidth { get; set; }
    public double? DesktopHeight { get; set; }
    public bool DesktopMaximized { get; set; }
    public bool TrayHintShown { get; set; }
    public string NotchStyle { get; set; } = "Notch";
    public bool EnableAnimations { get; set; } = true;
    public bool ShowToastIcons { get; set; } = true;
    public bool AutoHideFullscreen { get; set; } = true;
    public string HolidayAlertDate { get; set; } = "";
    public int HolidayAlertCount { get; set; }
    public List<int> HolidayAlertSlotsMinutes { get; set; } = new();
    public DateTime? HolidayAlertLastShownUtc { get; set; }

    public List<LaunchItem> Launch { get; set; } = new();
    public List<EventItem> Events { get; set; } = new();
    public List<string> Pinned { get; set; } = new();
    public Dictionary<string, double> CurrencyRates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime? CurrencyRatesUpdatedAt { get; set; }
    public List<UnitConversionRecent> UnitRecents { get; set; } = new();

    static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch");
    static string FilePath => Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath))
                ?? throw new JsonException("The settings document contains no settings object.");
            settings.HolidayAlertCount = Math.Clamp(settings.HolidayAlertCount, 0, 3);
            settings.HolidayAlertSlotsMinutes ??= new List<int>();
            settings.CurrencyRates ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            settings.UnitRecents ??= new List<UnitConversionRecent>();
            settings.WeatherRecentCities ??= new List<string>();
            settings.WeatherPinnedCities ??= new List<string>();
            if (settings.WeatherPinnedCities.Count == 0)
                settings.WeatherPinnedCities.Add("Palampiddi");
            settings.WeatherRecentCities.RemoveAll(string.IsNullOrWhiteSpace);
            settings.WeatherPinnedCities.RemoveAll(string.IsNullOrWhiteSpace);
            settings.WorldClockIds ??= new List<string>();
            settings.WorldClockCities ??= new List<WorldClockCity>();
            if (settings.WindowMode is not ("Notch" or "Desktop")) settings.WindowMode = "Notch";
            return settings;
        }
        catch (FileNotFoundException)
        {
            return new Settings();
        }
        catch (DirectoryNotFoundException)
        {
            return new Settings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            LogPersistenceError("load", ex);
        }
        return new Settings();
    }

    public void Save()
    {
        string? temporaryPath = null;
        try
        {
            Directory.CreateDirectory(Dir);
            temporaryPath = Path.Combine(Dir, $"settings.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this));
            if (File.Exists(FilePath))
                File.Replace(temporaryPath, FilePath, null);
            else
                File.Move(temporaryPath, FilePath);
            temporaryPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            LogPersistenceError("save", ex);
        }
        finally
        {
            if (temporaryPath != null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogPersistenceError("temporary-file cleanup", ex);
                }
            }
        }
    }

    static void LogPersistenceError(string operation, Exception exception)
    {
        string message = $"Settings {operation} failed: {exception}";
        Trace.TraceError(message);
        try
        {
            Directory.CreateDirectory(Dir);
            File.AppendAllText(
                Path.Combine(Dir, "settings-errors.log"),
                $"{DateTime.UtcNow:O} {message}{Environment.NewLine}");
        }
        catch (Exception logException) when (logException is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError($"Could not write settings error log: {logException}");
        }
    }

    internal static void LogClipboardError(string operation, Exception exception) =>
        LogPersistenceError($"clipboard {operation}", exception);

    internal static void LogStartupError(string operation, Exception exception) =>
        LogPersistenceError($"startup {operation}", exception);
}
