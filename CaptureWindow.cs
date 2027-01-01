namespace MyNotch;

// Full-screen overlay: drag a rectangle. Result is in screen pixels.
public class CaptureWindow : Window
{
    public (int x, int y, int w, int h)? Result;
    readonly Canvas _c = new();
    readonly Border _sel = new();
    Point _start;
    bool _drag;

    public CaptureWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(70, 0, 0, 0));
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
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        Cursor = Cursors.Cross;
        _sel.BorderBrush = Brushes.White;
        _sel.BorderThickness = new Thickness(1);
        _sel.Background = new SolidColorBrush(Color.FromArgb(34, 255, 255, 255));
        _sel.Visibility = Visibility.Collapsed;
        _c.Children.Add(_sel);
        Content = _c;

        MouseLeftButtonDown += (_, ev) => { _start = ev.GetPosition(_c); _drag = true; _sel.Visibility = Visibility.Visible; CaptureMouse(); };
        MouseMove += (_, ev) =>
        {
            if (!_drag) return;
            var p = ev.GetPosition(_c);
            Canvas.SetLeft(_sel, Math.Min(_start.X, p.X));
            Canvas.SetTop(_sel, Math.Min(_start.Y, p.Y));
            _sel.Width = Math.Abs(p.X - _start.X);
            _sel.Height = Math.Abs(p.Y - _start.Y);
        };
        MouseLeftButtonUp += (_, ev) =>
        {
            if (!_drag) return;
            _drag = false;
            ReleaseMouseCapture();
            var p = ev.GetPosition(_c);
            double x = Math.Min(_start.X, p.X), y = Math.Min(_start.Y, p.Y);
            double w = Math.Abs(p.X - _start.X), h = Math.Abs(p.Y - _start.Y);
            if (w >= 5 && h >= 5)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                Result = ((int)((Left + x) * dpi.DpiScaleX), (int)((Top + y) * dpi.DpiScaleY),
                          (int)(w * dpi.DpiScaleX), (int)(h * dpi.DpiScaleY));
            }
            Close();
        };
        KeyDown += (_, ev) => { if (ev.Key == Key.Escape) Close(); };
        Loaded += (_, _) => { Activate(); Focus(); };
    }
}
