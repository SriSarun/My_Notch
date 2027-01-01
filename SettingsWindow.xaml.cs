namespace MyNotch;

public partial class SettingsWindow : Window
{
    readonly Action<Settings> _applySettings;
    readonly Action _resetPosition;
    readonly Action _exitApp;
    readonly Func<Task<bool>> _enableNotifications;
    readonly Settings _settings;
    bool _loading = true;

    public SettingsWindow(Settings settings, Action<Settings> applySettings, Action resetPosition, Action exitApp, Func<Task<bool>> enableNotifications)
    {
        ShowInTaskbar = false;
        IntPtr affinityHandle = IntPtr.Zero;
        SourceInitialized += (_, _) =>
        {
            affinityHandle = new WindowInteropHelper(this).Handle;
            CaptureExclusion.RegisterWindow(affinityHandle);
        };
        Closed += (_, _) => CaptureExclusion.UnregisterWindow(affinityHandle);
        InitializeComponent();
        _applySettings = applySettings;
        _resetPosition = resetPosition;
        _exitApp = exitApp;
        _enableNotifications = enableNotifications;
        _settings = settings;

        ThemeCombo.SelectedIndex = NormalizeIndex(settings.Theme, ThemeCombo.Items.Count);
        EyeCombo.SelectedIndex = NormalizeIndex(settings.EyeStyle, EyeCombo.Items.Count);
        ScaleSlider.Value = settings.NotchScale > 0
            ? Math.Clamp(settings.NotchScale, ScaleSlider.Minimum, ScaleSlider.Maximum)
            : settings.ScaleIndex switch { 0 => 0.8, 1 => 0.9, _ => 1.0 };
        WidthSlider.Value = Math.Clamp(settings.NotchWidth, WidthSlider.Minimum, WidthSlider.Maximum);
        HeightSlider.Value = Math.Clamp(settings.NotchHeight, HeightSlider.Minimum, HeightSlider.Maximum);
        VisibilityCombo.SelectedIndex = NormalizeIndex(Array.IndexOf(new[] { "Always", "Smart", "Minimal", "Hidden" }, settings.VisibilityMode), VisibilityCombo.Items.Count);
        NotchStyleCombo.SelectedIndex = NormalizeIndex(Array.IndexOf(new[] { "Line", "Notch", "Island" }, settings.NotchStyle), NotchStyleCombo.Items.Count);
        EdgeLightCheck.IsChecked = settings.EdgeLightEnabled;
        EdgeLightStyleCombo.SelectedIndex = NormalizeIndex(settings.EdgeLightStyle, EdgeLightStyleCombo.Items.Count);
        AnimationCombo.SelectedIndex = NormalizeIndex(settings.AnimationSpeed, AnimationCombo.Items.Count);
        CityTextBox.Text = settings.City;
        StartupCheck.IsChecked = settings.Startup;
        InvisibleCheck.IsChecked = settings.Invisible;
        EyesEnabledCheck.IsChecked = settings.EyesEnabled;

        TimeBatteryPillCheck.IsChecked = settings.TimeBatteryPillEnabled;
        SetChoiceCards(new[] { VisibilityAlways, VisibilitySmart, VisibilityMinimal, VisibilityHidden }, VisibilityCombo.SelectedIndex);
        SetChoiceCards(new[] { StyleClassic, StyleRounded, StyleSoft }, NotchStyleCombo.SelectedIndex);
        SetChoiceCards(new[] { EdgeComet, EdgeTwin, EdgeBreathe }, EdgeLightStyleCombo.SelectedIndex);
        SetChoiceCards(new[] { EyeVayli, EyeHoney, EyeJade, EyeBubble }, EyeCombo.SelectedIndex);
        SetChoiceCards(new[] { ColorWhite, ColorGreen, ColorAmber, ColorPink, ColorPurple, ColorCyan, ColorRed, ColorOrange, ColorLime, ColorTeal, ColorIndigo, ColorSoftWhite }, ThemeCombo.SelectedIndex);
        _loading = false;
        ShowSettingsSection(1);
    }

    static int NormalizeIndex(int index, int count) => count <= 0 || index < 0 ? 0 : index % count;

    static void SetChoiceCards(RadioButton[] choices, int selectedIndex)
    {
        for (int i = 0; i < choices.Length; i++)
            choices[i].IsChecked = i == selectedIndex;
    }

    void OptionCard_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton choice || !int.TryParse(choice.Tag?.ToString(), out int index)) return;

        switch (choice.GroupName)
        {
            case "Visibility": VisibilityCombo.SelectedIndex = index; break;
            case "NotchStyle": NotchStyleCombo.SelectedIndex = index; break;
            case "EdgeLight": EdgeLightStyleCombo.SelectedIndex = index; break;
            case "Eyes": EyeCombo.SelectedIndex = index; break;
            case "Theme": ThemeCombo.SelectedIndex = index; break;
        }
    }

    void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading) ApplyLiveSettings();
    }

    void Setting_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) ApplyLiveSettings();
    }

    void Setting_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_loading) ApplyLiveSettings();
    }

    void Scale_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ScaleValueText != null) ScaleValueText.Text = $"{ScaleSlider.Value:P0}";
        if (!_loading) ApplyLiveSettings();
    }

    void Size_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (WidthValueText != null) WidthValueText.Text = $"{WidthSlider.Value:0} px";
        if (HeightValueText != null) HeightValueText.Text = $"{HeightSlider.Value:0} px";
        if (!_loading) ApplyLiveSettings();
    }

    void ApplyLiveSettings()
    {
        var scale = ScaleSlider.Value;
        try
        {
            _settings.Theme = ThemeCombo.SelectedIndex;
            _settings.EyeStyle = EyeCombo.SelectedIndex;
            _settings.ScaleIndex = Math.Clamp((int)Math.Round((scale - 0.8) / 0.1), 0, 2);
            _settings.NotchScale = scale;
            _settings.VisibilityMode = new[] { "Always", "Smart", "Minimal", "Hidden" }[VisibilityCombo.SelectedIndex];
            _settings.AutoHideFullscreen = _settings.VisibilityMode == "Smart";
            _settings.NotchStyle = new[] { "Line", "Notch", "Island" }[NotchStyleCombo.SelectedIndex];
            _settings.EdgeLightEnabled = EdgeLightCheck.IsChecked == true;
            _settings.EdgeLightStyle = EdgeLightStyleCombo.SelectedIndex;
            _settings.AnimationSpeed = AnimationCombo.SelectedIndex;
            _settings.EnableAnimations = _settings.AnimationSpeed != 0;
            _settings.NotchWidth = WidthSlider.Value;
            _settings.NotchHeight = HeightSlider.Value;
            _settings.City = CityTextBox.Text.Trim();
            _settings.Startup = StartupCheck.IsChecked == true;
            _settings.Invisible = InvisibleCheck.IsChecked == true;
            _settings.EyesEnabled = EyesEnabledCheck.IsChecked == true;

            _settings.TimeBatteryPillEnabled = TimeBatteryPillCheck.IsChecked == true;
            _applySettings(_settings);
            _loading = true;
            InvisibleCheck.IsChecked = _settings.Invisible;
            _loading = false;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not apply this setting. " + ex.Message, "MyNotch Settings",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    void SettingsNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && int.TryParse(button.Tag?.ToString(), out int section))
            ShowSettingsSection(section);
    }

    void SettingsWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Key == Key.K)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    async void EnableNotifications_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        button.IsEnabled = false;
        try
        {
            button.Content = await _enableNotifications()
                ? "Windows notifications: On"
                : "Enable Windows notifications";
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    void SearchSettings_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SearchBox.Text)) return;

        string query = SearchBox.Text.Trim();
        int section = query.Contains("eye", StringComparison.OrdinalIgnoreCase)
            || query.Contains("style", StringComparison.OrdinalIgnoreCase)
            || query.Contains("size", StringComparison.OrdinalIgnoreCase)
            || query.Contains("animation", StringComparison.OrdinalIgnoreCase)
            || query.Contains("visible", StringComparison.OrdinalIgnoreCase)
            || query.Contains("notch", StringComparison.OrdinalIgnoreCase)
            || query.Contains("edge", StringComparison.OrdinalIgnoreCase)
            || query.Contains("colour", StringComparison.OrdinalIgnoreCase)
            || query.Contains("color", StringComparison.OrdinalIgnoreCase)
            || query.Contains("theme", StringComparison.OrdinalIgnoreCase) ? 1
            : query.Contains("appearance", StringComparison.OrdinalIgnoreCase) ? 2
            : query.Contains("weather", StringComparison.OrdinalIgnoreCase)
                || query.Contains("city", StringComparison.OrdinalIgnoreCase) ? 3
            : query.Contains("privacy", StringComparison.OrdinalIgnoreCase)
                || query.Contains("share", StringComparison.OrdinalIgnoreCase) ? 4
            : query.Contains("about", StringComparison.OrdinalIgnoreCase)
                || query.Contains("battery", StringComparison.OrdinalIgnoreCase)
                || query.Contains("shortcut", StringComparison.OrdinalIgnoreCase) ? 5
            : 0;

        ShowSettingsSection(section);
    }

    void ShowSettingsSection(int section)
    {
        GeneralPage.Visibility = section == 0 ? Visibility.Visible : Visibility.Collapsed;
        NotchPage.Visibility = section == 1 ? Visibility.Visible : Visibility.Collapsed;
        AppearancePage.Visibility = section == 2 ? Visibility.Visible : Visibility.Collapsed;
        WeatherPage.Visibility = section == 3 ? Visibility.Visible : Visibility.Collapsed;
        PrivacyPage.Visibility = section == 4 ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = section == 5 ? Visibility.Visible : Visibility.Collapsed;

        var navButtons = new[] { NavGeneral, NavNotch, NavAppearance, NavWeather, NavPrivacy, NavAbout };
        for (int i = 0; i < navButtons.Length; i++)
        {
            bool selected = i == section;
            navButtons[i].Background = selected ? new SolidColorBrush(Color.FromRgb(39, 39, 42)) : Brushes.Transparent;
            navButtons[i].Foreground = selected ? Brushes.White : new SolidColorBrush(Color.FromRgb(208, 208, 211));
            navButtons[i].FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    void Done_Click(object sender, RoutedEventArgs e) => Close();

    void ModeNotch_Click(object sender, RoutedEventArgs e) => ApplyWindowMode("Notch");
    void ModeDesktop_Click(object sender, RoutedEventArgs e) => ApplyWindowMode("Desktop");

    void ApplyWindowMode(string mode)
    {
        _settings.WindowMode = mode;
        _settings.Save();
        // Let the modal dialog finish closing (it owns the main window) before the main
        // window is recreated for the new chrome.
        Close();
        if (Application.Current is App app)
            app.Dispatcher.BeginInvoke(new Action(app.ReloadMainWindow),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    void ResetPosition_Click(object sender, RoutedEventArgs e) => _resetPosition();

    void Exit_Click(object sender, RoutedEventArgs e) => _exitApp();
}
