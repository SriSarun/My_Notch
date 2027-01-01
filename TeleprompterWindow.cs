namespace MyNotch;

public class TeleprompterWindow : Window
{
    readonly ScrollViewer _sv;
    readonly DispatcherTimer _t;
    double _speed = 0.6;
    bool _run = true;

    public TeleprompterWindow(string text)
    {
        FontFamily = new FontFamily("Times New Roman");
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(220, 0, 0, 0));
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
        Width = 640; Height = 170;
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = 50;

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 8, 10, 4) };
        bar.Children.Add(MakeBtn("Pause", (b, _) => { _run = !_run; ((Button)b).Content = _run ? "Pause" : "Play"; }));
        bar.Children.Add(MakeBtn("Slower", (_, _) => _speed = Math.Max(0.1, _speed - 0.2)));
        bar.Children.Add(MakeBtn("Faster", (_, _) => _speed += 0.2));
        bar.Children.Add(MakeBtn("Top", (_, _) => _sv!.ScrollToVerticalOffset(0)));
        bar.Children.Add(MakeBtn("Close", (_, _) => Close()));
        Grid.SetRow(bar, 0);
        grid.Children.Add(bar);

        var tb = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(text) ? "Paste your script in the Tools tab, then open the teleprompter." : text,
            Foreground = Brushes.White, FontSize = 26, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(24, 40, 24, 200)
        };
        _sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Content = tb };
        Grid.SetRow(_sv, 1);
        grid.Children.Add(_sv);
        Content = grid;

        MouseLeftButtonDown += (_, ev) => { if (ev.ButtonState == MouseButtonState.Pressed && ev.OriginalSource is not Button) DragMove(); };
        _t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _t.Tick += (_, _) => { if (_run) _sv.ScrollToVerticalOffset(_sv.VerticalOffset + _speed); };
        _t.Start();
        Closed += (_, _) => _t.Stop();
    }

    static Button MakeBtn(string text, RoutedEventHandler click)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(10, 3, 10, 3) };
        b.Click += click;
        return b;
    }
}
