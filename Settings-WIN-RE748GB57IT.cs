namespace MyNotch;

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
}

public class Settings
{
    public int Theme { get; set; } = 0;
    public int EyeStyle { get; set; }
    public int ScaleIndex { get; set; } = 2;
    public double NotchScale { get; set; } = 1.0;
    public double NotchWidth { get; set; } = 180;
    public double NotchHeight { get; set; } = 34;
    public double? NotchLeft { get; set; }
    public double? NotchTop { get; set; }
    public string City { get; set; } = "";
    public bool WeatherFahrenheit { get; set; }
    public List<string> WorldClockIds { get; set; } = new() { "Eastern Standard Time", "GMT Standard Time" };
    public bool Invisible { get; set; }
    public string Notes { get; set; } = "";
    public bool Startup { get; set; }
    public bool EyesEnabled { get; set; } = true;
    public bool MusicInNotch { get; set; }
    public bool EdgeLightEnabled { get; set; }
    public int EdgeLightStyle { get; set; }
    public int AnimationSpeed { get; set; } = 1;

    public string VisibilityMode { get; set; } = "Smart";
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

    static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch");
    static string FilePath => Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
                if (settings.Theme < 0) settings.Theme = 0;
                if (string.IsNullOrWhiteSpace(settings.NotchStyle)
                    || string.Equals(settings.NotchStyle, "Line", StringComparison.OrdinalIgnoreCase))
                    settings.NotchStyle = "Notch";
                settings.EdgeLightEnabled = false;
                settings.AnimationSpeed = Math.Clamp(settings.AnimationSpeed, 0, 2);
                settings.EnableAnimations = settings.AnimationSpeed != 0;
                settings.HolidayAlertCount = Math.Clamp(settings.HolidayAlertCount, 0, 3);
                settings.HolidayAlertSlotsMinutes ??= new List<int>();
                return settings;
            }
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch { }
    }
}
