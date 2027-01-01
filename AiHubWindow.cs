namespace MyNotch;

using System.ComponentModel;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

/// <summary>
/// Frameless, borderless, taskbar-hidden WebView2 surface locked pixel-for-pixel onto the
/// AI Hub rectangle inside MyNotch. Because it uses AllowsTransparency=False while owned by
/// MainWindow, WebView2 renders natively at full 60 FPS GPU quality inside the MyNotch overlay
/// without opening a separate visible window or browser.
/// </summary>
public sealed class AiHubWindow : Window
{
    static readonly Uri GeminiUri = new("https://gemini.google.com");
    static readonly Uri ChatGptUri = new("https://chatgpt.com");
    static readonly Uri CopilotUri = new("https://copilot.microsoft.com");
    static string AiUserDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyNotch", "webview-ai");

    readonly Action<string> _onStatusChanged;
    readonly Action<bool> _onNavStateChanged;

    readonly WebView2 _webView = new();
    readonly TextBlock _loadingText = new();
    readonly Border _loadingOverlay = new();

    const double DefaultZoomFactor = 0.70;
    const double MinZoomFactor = 0.25;
    const double MaxZoomFactor = 1.50;

    string _provider = "Gemini";
    double _zoomFactor = DefaultZoomFactor;
    bool _initialized;
    bool _initializing;
    bool _closingForShutdown;
    IntPtr _affinityHandle;

    static SolidColorBrush Br(string hex) => new((Color)ColorConverter.ConvertFromString(hex));

    public string SelectedProvider => _provider;
    public double ZoomFactor => _zoomFactor;
    public bool IsWebViewReady => _webView.CoreWebView2 != null;
    public bool CanGoBack => _webView.CoreWebView2?.CanGoBack == true;

    public AiHubWindow(
        Window owner,
        string initialProvider,
        Action<string> onStatusChanged,
        Action<bool> onNavStateChanged)
    {
        Owner = owner;
        _provider = initialProvider;
        _onStatusChanged = onStatusChanged;
        _onNavStateChanged = onNavStateChanged;

        Title = "MyNotch AI Surface";
        FontFamily = new FontFamily("Segoe UI");
        Background = Br("#0D0E11");
        WindowStyle = WindowStyle.None;
        AllowsTransparency = false; // Critical: lets WebView2 render crisply at 60 FPS
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = true;
        Topmost = owner.Topmost;
        Width = 640;
        Height = 250;

        SourceInitialized += (_, _) =>
        {
            _affinityHandle = new WindowInteropHelper(this).Handle;
            // Hide from Alt+Tab (WS_EX_TOOLWINDOW) so it behaves like part of MyNotch.
            int exStyle = GetWindowLong(_affinityHandle, GwlExStyle);
            SetWindowLong(_affinityHandle, GwlExStyle, exStyle | WsExToolWindow);
            CaptureExclusion.RegisterWindow(_affinityHandle);
        };
        Closing += AiHubWindow_Closing;
        Closed += (_, _) =>
        {
            if (_affinityHandle != IntPtr.Zero)
                CaptureExclusion.UnregisterWindow(_affinityHandle);
            _affinityHandle = IntPtr.Zero;
            try { _webView.Dispose(); } catch { }
        };

        var root = new Grid { Background = Br("#0D0E11") };

        _webView.HorizontalAlignment = HorizontalAlignment.Stretch;
        _webView.VerticalAlignment = VerticalAlignment.Stretch;
        _webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 13, 14, 17);
        root.Children.Add(_webView);

        _loadingOverlay.Background = Br("#0D0E11");
        _loadingOverlay.HorizontalAlignment = HorizontalAlignment.Stretch;
        _loadingOverlay.VerticalAlignment = VerticalAlignment.Stretch;
        _loadingText.Text = $"Loading {_provider}…";
        _loadingText.Foreground = Br("#D4D4D8");
        _loadingText.FontSize = 13;
        _loadingText.TextAlignment = TextAlignment.Center;
        _loadingText.TextWrapping = TextWrapping.Wrap;
        _loadingText.HorizontalAlignment = HorizontalAlignment.Center;
        _loadingText.VerticalAlignment = VerticalAlignment.Center;
        _loadingText.Margin = new Thickness(18);
        _loadingOverlay.Child = _loadingText;
        root.Children.Add(_loadingOverlay);

        Content = root;
    }

    const int GwlExStyle = -20;
    const int WsExToolWindow = 0x00000080;

    [DllImport("user32.dll", SetLastError = true)]
    static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    void AiHubWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_closingForShutdown) return;
        e.Cancel = true;
        Hide();
    }

    public void Shutdown()
    {
        _closingForShutdown = true;
        Close();
    }

    public void UpdateBoundsFrom(FrameworkElement hostElement)
    {
        if (hostElement == null || !hostElement.IsVisible) return;
        if (hostElement.ActualWidth < 20 || hostElement.ActualHeight < 20) return;

        PresentationSource? source = PresentationSource.FromVisual(hostElement);
        if (source?.CompositionTarget == null) return;

        Point topLeftPx = hostElement.PointToScreen(new Point(0, 0));
        Point bottomRightPx = hostElement.PointToScreen(new Point(hostElement.ActualWidth, hostElement.ActualHeight));

        Matrix fromDevice = source.CompositionTarget.TransformFromDevice;
        Point topLeft = fromDevice.Transform(topLeftPx);
        Point bottomRight = fromDevice.Transform(bottomRightPx);

        double w = Math.Max(20, bottomRight.X - topLeft.X);
        double h = Math.Max(20, bottomRight.Y - topLeft.Y);

        if (Math.Abs(Left - topLeft.X) > 0.5) Left = topLeft.X;
        if (Math.Abs(Top - topLeft.Y) > 0.5) Top = topLeft.Y;
        if (Math.Abs(Width - w) > 0.5) Width = w;
        if (Math.Abs(Height - h) > 0.5) Height = h;
    }

    public void ShowDocked(FrameworkElement hostElement, string provider, bool navigateIfSame = false, bool focusChat = true)
    {
        bool providerChanged = !string.Equals(_provider, provider, StringComparison.OrdinalIgnoreCase);
        _provider = provider;

        UpdateBoundsFrom(hostElement);
        if (Owner != null) Topmost = Owner.Topmost;
        if (!IsVisible) Show();
        UpdateBoundsFrom(hostElement);

        if (!_initialized)
        {
            _ = EnsureInitializedAsync();
            return;
        }

        if (_webView.CoreWebView2 != null && (providerChanged || navigateIfSame))
            NavigateToCurrentProvider();

        if (focusChat)
        {
            Activate();
            _webView.Focus();
        }
    }

    public void HideDocked()
    {
        if (IsVisible) Hide();
    }

    public void ReloadCurrent()
    {
        if (_webView.CoreWebView2 != null)
        {
            _onStatusChanged($"Reloading {_provider}…");
            _webView.CoreWebView2.Reload();
        }
        else
        {
            _ = EnsureInitializedAsync();
        }
    }

    public void AdjustZoom(double delta)
    {
        _zoomFactor = Math.Clamp(Math.Round(_zoomFactor + delta, 2), MinZoomFactor, MaxZoomFactor);
        ApplyZoom();
    }

    public void ResetZoom()
    {
        _zoomFactor = DefaultZoomFactor;
        ApplyZoom();
    }

    void ApplyZoom()
    {
        try
        {
            if (_webView.CoreWebView2 != null)
                _webView.ZoomFactor = _zoomFactor;
        }
        catch { }
    }

    public void GoBack()
    {
        if (_webView.CoreWebView2?.CanGoBack == true)
            _webView.CoreWebView2.GoBack();
        _onNavStateChanged(CanGoBack);
    }

    public async Task<bool> InsertPromptAsync(string prompt)
    {
        if (_webView.CoreWebView2 == null) return false;
        try
        {
            string jsonPrompt = JsonSerializer.Serialize(prompt);
            string script = $$"""
                (() => {
                    const text = {{jsonPrompt}};
                    const candidates = [
                        document.querySelector('rich-textarea div[contenteditable="true"]'),
                        document.querySelector('div[contenteditable="true"][role="textbox"]'),
                        document.querySelector('#prompt-textarea'),
                        document.querySelector('textarea'),
                        document.querySelector('[contenteditable="true"]')
                    ].filter(el => el && el.offsetParent !== null);
                    const el = candidates[0];
                    if (!el) return false;
                    el.focus();
                    if (el.tagName === 'TEXTAREA' || el.tagName === 'INPUT') {
                        const setter = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(el), 'value')?.set;
                        if (setter) setter.call(el, text); else el.value = text;
                        el.dispatchEvent(new Event('input', { bubbles: true }));
                        return true;
                    }
                    document.execCommand('selectAll', false, null);
                    const ok = document.execCommand('insertText', false, text);
                    el.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: text }));
                    return ok || (el.innerText && el.innerText.length > 0);
                })();
                """;
            string result = await _webView.CoreWebView2.ExecuteScriptAsync(script);
            Activate();
            _webView.Focus();
            return string.Equals(result?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    async Task EnsureInitializedAsync()
    {
        if (_initialized || _initializing) return;
        _initializing = true;
        _loadingOverlay.Visibility = Visibility.Visible;
        _loadingText.Text = $"Starting {_provider} inside MyNotch…";
        _onStatusChanged($"Starting {_provider}…");

        try
        {
            Directory.CreateDirectory(AiUserDataDirectory);
            CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: AiUserDataDirectory);

            await _webView.EnsureCoreWebView2Async(env);
            _initialized = true;

            _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            _webView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = true;
            // Match MyNotch's matte dark theme on Gemini, ChatGPT, and Copilot automatically.
            _webView.CoreWebView2.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;
            // Slim matte-dark scrollbar so pages look clean inside the compact notch box.
            await _webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync("""
                (() => {
                    const addStyle = () => {
                        if (document.getElementById('mynotch-compact-style')) return;
                        const s = document.createElement('style');
                        s.id = 'mynotch-compact-style';
                        s.textContent = `
                            ::-webkit-scrollbar { width: 6px; height: 6px; }
                            ::-webkit-scrollbar-track { background: #0D0E11; }
                            ::-webkit-scrollbar-thumb { background: #2E313B; border-radius: 3px; }
                            ::-webkit-scrollbar-thumb:hover { background: #464A58; }
                        `;
                        (document.head || document.documentElement).appendChild(s);
                    };
                    if (document.readyState === 'loading')
                        document.addEventListener('DOMContentLoaded', addStyle, { once: true });
                    else
                        addStyle();
                })();
                """);
            ApplyZoom();
            _webView.CoreWebView2.NavigationStarting += (_, _) =>
            {
                _onStatusChanged($"Loading {_provider}…");
            };
            _webView.CoreWebView2.NavigationCompleted += WebView_NavigationCompleted;
            _webView.CoreWebView2.DocumentTitleChanged += (_, _) =>
            {
                string t = _webView.CoreWebView2?.DocumentTitle ?? "";
                if (!string.IsNullOrWhiteSpace(t))
                    _onStatusChanged($"{_provider} · {t}");
            };
            // Auto-allow mic / camera / clipboard so Gemini voice & paste work inside MyNotch.
            _webView.CoreWebView2.PermissionRequested += (_, args) =>
            {
                if (args.PermissionKind is CoreWebView2PermissionKind.Microphone
                    or CoreWebView2PermissionKind.Camera
                    or CoreWebView2PermissionKind.ClipboardRead)
                {
                    args.State = CoreWebView2PermissionState.Allow;
                }
            };

            _loadingOverlay.Visibility = Visibility.Collapsed;
            NavigateToCurrentProvider();
            _webView.Focus();
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            _loadingOverlay.Visibility = Visibility.Visible;
            _loadingText.Text = "Microsoft Edge WebView2 Runtime is missing. Install the Evergreen Runtime to chat inside MyNotch.";
            _onStatusChanged("WebView2 runtime missing");
            StartupDiagnostics.Log($"AiHubSurface WebView2 missing: {ex}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or COMException)
        {
            _loadingOverlay.Visibility = Visibility.Visible;
            _loadingText.Text = $"Could not load {_provider}. Click Reload to try again.";
            _onStatusChanged("WebView2 init failed");
            StartupDiagnostics.Log($"AiHubSurface init failed: {ex}");
        }
        finally
        {
            _initializing = false;
        }
    }

    void WebView_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        _loadingOverlay.Visibility = Visibility.Collapsed;
        ApplyZoom();
        _onStatusChanged(e.IsSuccess
            ? $"{_provider} ready"
            : $"{_provider} failed ({e.WebErrorStatus})");
        _onNavStateChanged(CanGoBack);
    }

    void NavigateToCurrentProvider()
    {
        if (_webView.CoreWebView2 == null) return;
        _loadingOverlay.Visibility = Visibility.Collapsed;
        _onStatusChanged($"Loading {_provider}…");
        _webView.CoreWebView2.Navigate(GetProviderUri().AbsoluteUri);
        _onNavStateChanged(CanGoBack);
    }

    Uri GetProviderUri() => _provider switch
    {
        "ChatGPT" => ChatGptUri,
        "Copilot" => CopilotUri,
        _ => GeminiUri
    };
}
