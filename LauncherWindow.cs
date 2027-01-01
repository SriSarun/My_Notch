namespace MyNotch;

// Alt+Space search box: apps, files, math.
public class LauncherWindow : Window
{
    record Item(string Display, string Target, bool IsMath);

    static List<(string Name, string Path)>? _apps;
    readonly TextBox _box = new();
    readonly ListBox _list = new();
    int _ver;

    public LauncherWindow()
    {
        FontFamily = new FontFamily("Times New Roman");
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        IntPtr affinityHandle = IntPtr.Zero;
        SourceInitialized += (_, _) =>
        {
            affinityHandle = new WindowInteropHelper(this).Handle;
            CaptureExclusion.RegisterWindow(affinityHandle);
        };
        Closed += (_, _) => CaptureExclusion.UnregisterWindow(affinityHandle);
        SizeToContent = SizeToContent.Height;
        Width = 560;
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = SystemParameters.PrimaryScreenHeight * 0.22;

        _box.FontSize = 20;
        _box.Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1B, 0x22));
        _box.Foreground = Brushes.White;
        _box.CaretBrush = Brushes.White;
        _box.BorderThickness = new Thickness(0);
        _box.Padding = new Thickness(10, 8, 10, 8);

        _list.Background = Brushes.Transparent;
        _list.Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xE7, 0xEE));
        _list.BorderThickness = new Thickness(0);
        _list.FontSize = 15;
        _list.MaxHeight = 260;
        _list.DisplayMemberPath = "Display";
        _list.Visibility = Visibility.Collapsed;
        _list.Margin = new Thickness(0, 8, 0, 0);

        var sp = new StackPanel();
        sp.Children.Add(_box);
        sp.Children.Add(_list);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x15, 0x1B)),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(14),
            Child = sp
        };

        _box.TextChanged += async (_, _) => await Search();
        PreviewKeyDown += OnKey;
        Deactivated += (_, _) => { try { Close(); } catch { } };
        Loaded += (_, _) => { Activate(); _box.Focus(); };
    }

    void OnKey(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Key.Down && _list.Items.Count > 0) { _list.SelectedIndex = Math.Min(_list.Items.Count - 1, _list.SelectedIndex + 1); e.Handled = true; }
        else if (e.Key == Key.Up && _list.Items.Count > 0) { _list.SelectedIndex = Math.Max(0, _list.SelectedIndex - 1); e.Handled = true; }
        else if (e.Key == Key.Enter) { Run(); e.Handled = true; }
    }

    void Run()
    {
        if (_list.SelectedItem is not Item it) return;
        try
        {
            if (it.IsMath) Clipboard.SetText(it.Target);
            else Process.Start(new ProcessStartInfo(it.Target) { UseShellExecute = true });
        }
        catch { }
        Close();
    }

    async Task Search()
    {
        var q = _box.Text.Trim();
        int v = ++_ver;
        if (q.Length == 0) { _list.Visibility = Visibility.Collapsed; return; }

        var items = new List<Item>();
        if (Regex.IsMatch(q, @"^[0-9+\-*/().% ]+$") && q.Any(char.IsDigit))
        {
            try
            {
                var r = new System.Data.DataTable().Compute(q, null);
                var txt = Convert.ToString(r, CultureInfo.InvariantCulture) ?? "";
                items.Add(new Item("= " + txt + "   (Enter to copy)", txt, true));
            }
            catch { }
        }

        _apps ??= await Task.Run(ScanApps);
        foreach (var a in _apps.Where(x => x.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(6))
            items.Add(new Item(a.Name, a.Path, false));

        if (q.Length >= 2 && q.IndexOfAny(new[] { '*', '?' }) < 0)
        {
            var files = await Task.Run(() => FindFiles(q));
            foreach (var f in files) items.Add(new Item(Path.GetFileName(f) + "   " + Path.GetDirectoryName(f), f, false));
        }

        if (v != _ver) return;
        _list.ItemsSource = items;
        _list.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (items.Count > 0) _list.SelectedIndex = 0;
    }

    static List<(string, string)> ScanApps()
    {
        var res = new List<(string, string)>();
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
        };
        foreach (var r in roots)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(r, "*.lnk", SearchOption.AllDirectories))
                    res.Add((Path.GetFileNameWithoutExtension(f), f));
            }
            catch { }
        }
        return res;
    }

    static List<string> FindFiles(string q)
    {
        var res = new List<string>();
        var opt = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        };
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*" + q + "*", opt))
                {
                    res.Add(f);
                    if (res.Count >= 6) return res;
                }
            }
            catch { }
        }
        return res;
    }
}
