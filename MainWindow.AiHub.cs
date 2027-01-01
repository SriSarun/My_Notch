namespace MyNotch;

using System.ComponentModel;

public partial class MainWindow
{
    const int AiHubTabIndex = 13;

    static readonly Uri GeminiUri = new("https://gemini.google.com");
    static readonly Uri ChatGptUri = new("https://chatgpt.com");
    static readonly Uri CopilotUri = new("https://copilot.microsoft.com");

    string _selectedAiProvider = "Gemini";
    AiHubWindow? _aiHubWindow;
    DispatcherTimer? _aiSyncTimer;
    bool _aiHostHooksAttached;

    AiHubWindow EnsureAiHubWindow()
    {
        if (_aiHubWindow == null)
        {
            _aiHubWindow = new AiHubWindow(
                this,
                _selectedAiProvider,
                status =>
                {
                    if (AiNavigationStatus != null)
                        AiNavigationStatus.Text = status;
                },
                canGoBack =>
                {
                    if (AiBackBtn != null) AiBackBtn.IsEnabled = canGoBack;
                });
        }
        AttachAiHubHostHooks();
        return _aiHubWindow;
    }

    void AttachAiHubHostHooks()
    {
        if (_aiHostHooksAttached) return;
        _aiHostHooksAttached = true;

        LocationChanged += (_, _) => SyncAiHubOverlay();
        SizeChanged += (_, _) => SyncAiHubOverlay();
        if (AiWebViewHost != null)
            AiWebViewHost.LayoutUpdated += (_, _) => SyncAiHubOverlay();

        _aiSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _aiSyncTimer.Tick += (_, _) => SyncAiHubOverlay();
        _aiSyncTimer.Start();
    }

    bool ShouldShowAiHubOverlay =>
        _cur == AiHubTabIndex && (_open || IsDesktopMode) && IsVisible && WindowState != WindowState.Minimized;

    void SyncAiHubOverlay()
    {
        if (_aiHubWindow == null) return;
        if (!ShouldShowAiHubOverlay)
        {
            _aiHubWindow.HideDocked();
            return;
        }
        if (AiWebViewHost != null && AiWebViewHost.IsVisible && AiWebViewHost.ActualWidth >= 20 && AiWebViewHost.ActualHeight >= 20)
        {
            _aiHubWindow.UpdateBoundsFrom(AiWebViewHost);
            if (!_aiHubWindow.IsVisible)
                _aiHubWindow.ShowDocked(AiWebViewHost, _selectedAiProvider, navigateIfSame: false, focusChat: false);
        }
    }

    Task EnsureAiHubInitializedAsync()
    {
        UpdateAiProviderButtons();

        // Keep MyNotch open when using AI Hub so typing inside the docked chat never collapses the notch.
        if (!_pinned && !IsDesktopMode) SetPinned(true);

        try
        {
            var win = EnsureAiHubWindow();
            UpdateAiZoomText();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                try
                {
                    if (ShouldShowAiHubOverlay && AiWebViewHost != null)
                        win.ShowDocked(AiWebViewHost, _selectedAiProvider, navigateIfSame: false, focusChat: true);
                }
                catch (Exception ex)
                {
                    if (AiStatusText != null) AiStatusText.Text = $"Could not open {_selectedAiProvider}: {ex.Message}";
                    if (AiNavigationStatus != null) AiNavigationStatus.Text = "AI Hub error";
                    StartupDiagnostics.Log($"AI Hub ShowDocked failed: {ex}");
                }
            }));
        }
        catch (Exception ex)
        {
            if (AiStatusText != null) AiStatusText.Text = $"Could not initialize AI Hub: {ex.Message}";
            if (AiNavigationStatus != null) AiNavigationStatus.Text = "AI Hub init failed";
            StartupDiagnostics.Log($"AI Hub init failed: {ex}");
        }
        return Task.CompletedTask;
    }

    void SelectAiProvider(string provider)
    {
        _selectedAiProvider = provider;
        UpdateAiProviderButtons();
        if (!_pinned && !IsDesktopMode) SetPinned(true);

        var win = EnsureAiHubWindow();
        if (AiWebViewHost != null && AiWebViewHost.IsVisible)
            win.ShowDocked(AiWebViewHost, provider, navigateIfSame: false, focusChat: true);
        else
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (ShouldShowAiHubOverlay && AiWebViewHost != null)
                    win.ShowDocked(AiWebViewHost, provider, navigateIfSame: false, focusChat: true);
            }));
    }

    Uri GetSelectedAiProviderUri() => _selectedAiProvider switch
    {
        "ChatGPT" => ChatGptUri,
        "Copilot" => CopilotUri,
        _ => GeminiUri
    };

    void UpdateAiProviderButtons()
    {
        SetAiProviderButton(AiGeminiBtn, _selectedAiProvider == "Gemini");
        SetAiProviderButton(AiChatGptBtn, _selectedAiProvider == "ChatGPT");
        SetAiProviderButton(AiCopilotBtn, _selectedAiProvider == "Copilot");
    }

    void SetAiProviderButton(Button button, bool selected)
    {
        button.Background = selected ? Br("#FFFFFF") : Br("#1E2026");
        button.Foreground = selected ? Br("#09090B") : Br("#E6E7EE");
    }

    void AiGemini_Click(object sender, RoutedEventArgs e) => SelectAiProvider("Gemini");
    void AiChatGpt_Click(object sender, RoutedEventArgs e) => SelectAiProvider("ChatGPT");
    void AiCopilot_Click(object sender, RoutedEventArgs e) => SelectAiProvider("Copilot");

    void AiBack_Click(object sender, RoutedEventArgs e) => _aiHubWindow?.GoBack();

    void AiZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _aiHubWindow?.AdjustZoom(-0.05);
        UpdateAiZoomText();
    }

    void AiZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _aiHubWindow?.AdjustZoom(0.05);
        UpdateAiZoomText();
    }

    void AiZoomReset_Click(object sender, RoutedEventArgs e)
    {
        _aiHubWindow?.ResetZoom();
        UpdateAiZoomText();
    }

    void UpdateAiZoomText()
    {
        if (AiZoomResetBtn == null || _aiHubWindow == null) return;
        AiZoomResetBtn.Content = $"{Math.Round(_aiHubWindow.ZoomFactor * 100)}%";
    }

    void AiReload_Click(object sender, RoutedEventArgs e)
    {
        var win = EnsureAiHubWindow();
        if (ShouldShowAiHubOverlay && AiWebViewHost != null)
        {
            if (!win.IsVisible)
                win.ShowDocked(AiWebViewHost, _selectedAiProvider, navigateIfSame: false, focusChat: true);
            else
                win.ReloadCurrent();
        }
    }

    void AiOpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(GetSelectedAiProviderUri().AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            if (AiNavigationStatus != null)
                AiNavigationStatus.Text = "Could not open the default browser";
            StartupDiagnostics.Log($"AI Hub could not open {_selectedAiProvider} in the default browser: {ex}");
        }
    }

    void ShutdownAiHub()
    {
        _aiSyncTimer?.Stop();
        _aiSyncTimer = null;
        if (_aiHubWindow == null) return;
        _aiHubWindow.Shutdown();
        _aiHubWindow = null;
    }
}
