using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Windows.Media.Imaging;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.IO.Path;
using System.Windows.Threading;

namespace ShaderDemo.Browser;

public partial class MainWindow
{
    private sealed class PlaygroundLine
    {
        public string Name { get; set; } = "Line";
        public double X0 { get; set; } = 140;
        public double Y0 { get; set; } = 180;
        public double X1 { get; set; } = 430;
        public double Y1 { get; set; } = 240;
        public double Radius { get; set; } = 8;
        public double Alpha { get; set; } = .9;
        public double Speed { get; set; } = 1;
        public double Phase { get; set; }
        public string Motion { get; set; } = "Static";
        public string Color { get; set; } = "#00D8DC";
    }

    private sealed class PlaygroundCue
    {
        public string Name { get; set; } = "Scene";
        public double Seconds { get; set; } = 5;
        public double Crossfade { get; set; } = 1.2;
        public List<PlaygroundLine> Lines { get; set; } = new();
    }

    private void ShowRoundLinePlayground()
    {
        const int maxLines = 200;
        var lines = new List<PlaygroundLine>();
        var cues = new List<PlaygroundCue>();
        var presetFactories = new Dictionary<string, (int Count, Func<int, PlaygroundLine> Factory)>();
        bool sequencing = false, exporting = false;
        double sequenceTime = 0;
        List<PlaygroundLine>? incomingLines = null;
        double incomingBlend = 0;
        static List<PlaygroundLine> CloneLines(IEnumerable<PlaygroundLine> source) =>
            source.Select(x => new PlaygroundLine { Name = x.Name, X0 = x.X0, Y0 = x.Y0,
                X1 = x.X1, Y1 = x.Y1, Radius = x.Radius, Alpha = x.Alpha,
                Speed = x.Speed, Phase = x.Phase, Motion = x.Motion, Color = x.Color }).ToList();
        var selected = -1;
        var playing = true;
        double time = 0;
        double sceneMinX = 0, sceneMinY = 0, sceneWidth = 680, sceneHeight = 600;
        bool showGrid = false, showAxes = false, showCenters = false, showGlow = true;
        bool rainbow = false, psychedelicPulse = false, psychedelicTwist = false, trails = false;
        double colorSpeed = 1.0, globalZoom = 1.0;
        var trailHistory = new Queue<List<(Point A, Point B, double Radius, Color Color, double Alpha)>>();
        const int maxTrailFrames = 9;
        var background = new SolidColorBrush(Color.FromRgb(17, 24, 39));
        var muted = new SolidColorBrush(Color.FromRgb(158, 178, 203));
        var window = new Window
        {
            Title = "RoundLine — Multi-Object Playground (Safe WPF)", Owner = this,
            Width = 1240, Height = 820, MinWidth = 880, MinHeight = 570,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.CanResizeWithGrip,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = background, Foreground = Brushes.White, FontFamily = new FontFamily("Segoe UI")
        };
        var root = new DockPanel { Margin = new Thickness(16) };
        window.Content = root;
        // Custom dark chrome. Keep the window opaque for reliable WPF rendering.
        var chrome = new Grid { Height = 39, Background = new SolidColorBrush(Color.FromRgb(25, 35, 53)), Margin = new Thickness(-16, -16, -16, 13) };
        chrome.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        chrome.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var chromeTitle = new TextBlock { Text = "✦  RoundLine  /  PLAYGROUND", Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(17, 0, 0, 0) };
        chrome.Children.Add(chromeTitle);
        chrome.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; else window.DragMove(); };
        var chromeButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(chromeButtons, 1); chrome.Children.Add(chromeButtons);
        Button ChromeButton(string glyph, Action action, bool close = false)
        {
            var b = new Button { Content = glyph, Width = 46, Height = 39, FontSize = 15, Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromRgb(close ? (byte)120 : (byte)35, close ? (byte)45 : (byte)50, close ? (byte)58 : (byte)72)), BorderThickness = new Thickness(0), Cursor = Cursors.Hand };
            b.Click += (_, _) => action(); chromeButtons.Children.Add(b); return b;
        }
        ChromeButton("—", () => window.WindowState = WindowState.Minimized);
        ChromeButton("□", () => window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        ChromeButton("×", () => window.Close(), true);
        DockPanel.SetDock(chrome, Dock.Top); root.Children.Add(chrome);
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(new TextBlock { Text = "RoundLine — Multi-Object Playground", FontSize = 24, FontWeight = FontWeights.Bold });
        header.Children.Add(new TextBlock { Text = "Safe WPF geometry • Select or drag lines • Each object has its own parameters • RoundLine.fxb is never loaded", Foreground = muted });
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        var footer = new TextBlock { Foreground = muted, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        var main = new Grid();
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        root.Children.Add(main);
        var canvas = new Canvas { Background = new SolidColorBrush(Color.FromRgb(25, 43, 59)), ClipToBounds = true, Margin = new Thickness(0, 0, 12, 0) };
        Grid.SetColumn(canvas, 0); main.Children.Add(canvas);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(scroll, 1); main.Children.Add(scroll);
        var panel = new StackPanel { Margin = new Thickness(8, 0, 8, 8) };
        scroll.Content = panel;
        TextBlock Label(string value)
        {
            var label = new TextBlock { Text = value, Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253)), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4) };
            panel.Children.Add(label); return label;
        }
        void StyleButton(Button b)
        {
            b.Foreground = Brushes.White;
            b.Background = new SolidColorBrush(Color.FromRgb(39, 57, 82));
            b.BorderBrush = new SolidColorBrush(Color.FromRgb(71, 104, 145));
            b.BorderThickness = new Thickness(1);
            b.Cursor = Cursors.Hand;
            var template = new ControlTemplate(typeof(Button));
            var border = new FrameworkElementFactory(typeof(Border));
            border.Name = "Shell";
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Button.BorderThicknessProperty));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(content); template.VisualTree = border;
            var hover = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty,
                new SolidColorBrush(Color.FromRgb(54, 83, 120)), "Shell"));
            template.Triggers.Add(hover);
            var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
            pressed.Setters.Add(new Setter(Border.BackgroundProperty,
                new SolidColorBrush(Color.FromRgb(29, 115, 153)), "Shell"));
            template.Triggers.Add(pressed);
            b.Template = template;
        }
        Button AddButton(string label, Action action)
        {
            var b = new Button { Content = label, Padding = new Thickness(11, 7, 11, 7), Margin = new Thickness(0, 0, 6, 6) };
            StyleButton(b);
            b.Click += (_, _) => action(); return b;
        }
        var top = new WrapPanel(); panel.Children.Add(top);
        var playButton = new Button { Content = "Pause", Padding = new Thickness(9, 6, 9, 6), Margin = new Thickness(0, 0, 6, 6), Background = new SolidColorBrush(Color.FromRgb(38, 52, 73)), Foreground = Brushes.White };
        StyleButton(playButton);
        top.Children.Add(playButton);
        var countText = new TextBlock { Foreground = muted, Margin = new Thickness(0, 4, 0, 8) };
        panel.Children.Add(countText);
        playButton.Click += (_, _) => { playing = !playing; playButton.Content = playing ? "Pause" : "Play"; countText.Text = $"{lines.Count} / {maxLines} objects   •   {(playing ? "Playing" : "Paused")}"; };
        var positionText = new TextBlock { Foreground = muted, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap };
        Label("Psychedelic FX — live, non-destructive");
        var effects = new WrapPanel(); panel.Children.Add(effects);
        CheckBox FxToggle(string label, bool initial, Action<bool> set)
        {
            var cb = new CheckBox { Content = label, IsChecked = initial, Foreground = Brushes.White,
                Margin = new Thickness(0, 3, 13, 6), VerticalAlignment = VerticalAlignment.Center };
            cb.Checked += (_, _) => { set(true); Render(); };
            cb.Unchecked += (_, _) => { set(false); trailHistory.Clear(); Render(); };
            effects.Children.Add(cb); return cb;
        }
        FxToggle("Rainbow cycle", false, v => rainbow = v);
        FxToggle("Breathing", false, v => psychedelicPulse = v);
        FxToggle("Twist", false, v => psychedelicTwist = v);
        FxToggle("Neon glow", true, v => showGlow = v);
        FxToggle("Echo trails", false, v => trails = v);
        Label("Colour cycle speed");
        var cycleSpeed = new Slider { Minimum = .05, Maximum = 5, Value = 1, Margin = new Thickness(4, 0, 12, 8) };
        cycleSpeed.ValueChanged += (_, _) => colorSpeed = cycleSpeed.Value;
        panel.Children.Add(cycleSpeed);
        Label("Canvas gizmos");
        var gizmos = new WrapPanel(); panel.Children.Add(gizmos);
        CheckBox Gizmo(string label, Action<bool> set)
        {
            var cb = new CheckBox { Content = label, Foreground = Brushes.White, Margin = new Thickness(0, 3, 14, 6) };
            cb.Checked += (_, _) => { set(true); Render(); };
            cb.Unchecked += (_, _) => { set(false); Render(); };
            gizmos.Children.Add(cb); return cb;
        }
        Gizmo("Grid", v => showGrid = v);
        Gizmo("Axes", v => showAxes = v);
        Gizmo("Object centres", v => showCenters = v);
        Label("Scene zoom");
        var zoomSlider = new Slider { Minimum = .5, Maximum = 2.5, Value = 1, Margin = new Thickness(4, 0, 12, 8) };
        zoomSlider.ValueChanged += (_, _) => { globalZoom = zoomSlider.Value; Render(); };
        panel.Children.Add(zoomSlider);
        Label("Scene presets");
        var presets = new WrapPanel(); panel.Children.Add(presets);
        var objects = new ListBox { Height = 145, Background = new SolidColorBrush(Color.FromRgb(24, 34, 52)), Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(59, 77, 102)) };
        Label("Scene objects — click to edit"); panel.Children.Add(objects);
        var objectButtons = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) }; panel.Children.Add(objectButtons);
        var nameBox = new TextBox { Background = new SolidColorBrush(Color.FromRgb(31, 45, 65)), Foreground = Brushes.White, BorderBrush = muted, Padding = new Thickness(7) };
        Label("Object name"); panel.Children.Add(nameBox);
        var motion = new ComboBox { Height = 32, Background = new SolidColorBrush(Color.FromRgb(38, 52, 73)), Foreground = Brushes.White };
        if (TryFindResource("DarkSourceFilter") is Style darkCombo) motion.Style = darkCombo;
        foreach (var name in new[] { "Static", "Rotate", "Pulse", "Orbit", "Wave", "Bounce" }) motion.Items.Add(new ComboBoxItem { Content = name });
        Label("Animation"); panel.Children.Add(motion);
        var sliderValues = new Dictionary<string, Slider>();
        Slider Slider(string label, double min, double max, double initial, Action<double> change)
        {
            Label(label);
            var row = new DockPanel();
            var value = new TextBlock { Width = 57, TextAlignment = TextAlignment.Right, Foreground = Brushes.White, Text = initial.ToString("F2") };
            DockPanel.SetDock(value, Dock.Right); row.Children.Add(value);
            var s = new Slider { Minimum = min, Maximum = max, Value = initial, Margin = new Thickness(0, 0, 10, 0) };
            s.ValueChanged += (_, _) => { value.Text = s.Value.ToString("F2"); change(s.Value); };
            row.Children.Add(s); panel.Children.Add(row); sliderValues[label] = s; return s;
        }
        bool updating = false;
        PlaygroundLine? Current() => selected >= 0 && selected < lines.Count ? lines[selected] : null;
        void Change(Action<PlaygroundLine> change)
        {
            if (updating || Current() is not { } line) return;
            change(line); Render();
        }
        Slider("Radius (px)", 1, 40, 8, v => Change(x => x.Radius = v));
        Slider("Opacity", .1, 1, .9, v => Change(x => x.Alpha = v));
        Slider("Speed", 0, 5, 1, v => Change(x => x.Speed = v));
        Slider("Phase", 0, 6.283, 0, v => Change(x => x.Phase = v));
        Label("Line colour");
        var swatches = new WrapPanel(); panel.Children.Add(swatches);
        // High-contrast rainbow first, then vivid extras, softer shades and neutrals.
        foreach (var hex in new[] {
            // Classic primary / secondary rainbow: easy to distinguish at a glance.
            "#FF0000", "#FF8000", "#FFFF00", "#00FF00", "#00FFFF", "#0000FF", "#8000FF", "#FF00FF",
            // Deep, saturated hues.
            "#B00000", "#B35A00", "#B3B300", "#008000", "#008B8B", "#0033B3", "#4B0082", "#B00080",
            // Bright contrasting accents.
            "#FF3366", "#FF6B00", "#FFD700", "#A3FF00", "#00FF88", "#00BFFF", "#4169E1", "#FF1493",
            // Softer shades for layered patterns.
            "#FF8080", "#FFC080", "#FFF799", "#A8F0A0", "#80E8DF", "#87CEFA", "#B39DFF", "#F4A0F4",
            // Original signature colours and neutrals.
            "#00D8DC", "#A78BFA", "#E6B800", "#FB7185", "#60A5FA", "#39FF14", "#FFFFFF", "#F5F5DC",
            "#CBD5E1", "#94A3B8", "#475569", "#111827", "#000000", "#FF0055", "#00FFCB", "#D946EF"
        })
        {
            var colorButton = new Button { Width = 29, Height = 25, Margin = new Thickness(0, 0, 4, 4), ToolTip = hex, Background = (Brush)new BrushConverter().ConvertFromString(hex)!, BorderBrush = Brushes.White, BorderThickness = new Thickness(1) };
            colorButton.Click += (_, _) => Change(x => x.Color = hex);
            swatches.Children.Add(colorButton);
        }
        Label("Endpoints / instanceData"); panel.Children.Add(positionText);
        var note = new TextBlock { Text = "Select a line, then drag either white endpoint on the canvas. Motion is relative to its saved endpoints.", Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(note);
        var files = new WrapPanel(); panel.Children.Add(files);
        string ScenePath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "FnaShaderDemo", "roundline-scene.json");
        void Refresh()
        {
            updating = true;
            objects.ItemsSource = null;
            objects.ItemsSource = lines.Select((x, i) => $"{i + 1:000}  {x.Name}  [{x.Motion}]").ToList();
            objects.SelectedIndex = selected;
            var x = Current();
            nameBox.Text = x?.Name ?? "";
            motion.SelectedIndex = x == null ? -1 : Math.Max(0, Array.IndexOf(new[] { "Static", "Rotate", "Pulse", "Orbit", "Wave", "Bounce" }, x.Motion));
            if (x != null)
            {
                sliderValues["Radius (px)"].Value = x.Radius;
                sliderValues["Opacity"].Value = x.Alpha;
                sliderValues["Speed"].Value = x.Speed;
                sliderValues["Phase"].Value = x.Phase;
            }
            countText.Text = $"{lines.Count} / {maxLines} objects   •   {(playing ? "Playing" : "Paused")}";
            updating = false;
            Render();
        }
        // Fit each axis independently so wide and tall presets use the whole canvas.
        // The mapping is inverted by World(), so endpoint dragging remains accurate.
        void FitScene()
        {
            if (lines.Count == 0)
            {
                sceneMinX = 0; sceneMinY = 0; sceneWidth = 680; sceneHeight = 600;
                return;
            }
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            foreach (var line in lines)
            {
                double cx = (line.X0 + line.X1) / 2;
                double cy = (line.Y0 + line.Y1) / 2;
                double halfLength = Math.Sqrt(Math.Pow(line.X1 - line.X0, 2) +
                    Math.Pow(line.Y1 - line.Y0, 2)) / 2;
                double pad = line.Radius * 1.8 + 5;
                if (line.Motion == "Rotate")
                {
                    // The line rotates about its midpoint, not the scene origin.
                    minX = Math.Min(minX, cx - halfLength - pad);
                    maxX = Math.Max(maxX, cx + halfLength + pad);
                    minY = Math.Min(minY, cy - halfLength - pad);
                    maxY = Math.Max(maxY, cy + halfLength + pad);
                }
                else
                {
                    double offsetX = line.Motion == "Orbit" ? 48 : 0;
                    double offsetY = line.Motion switch
                    {
                        "Orbit" => 48, "Wave" => 36, "Bounce" => 85, _ => 0
                    };
                    minX = Math.Min(minX, Math.Min(line.X0, line.X1) - offsetX - pad);
                    maxX = Math.Max(maxX, Math.Max(line.X0, line.X1) + offsetX + pad);
                    minY = Math.Min(minY, Math.Min(line.Y0, line.Y1) - offsetY - pad);
                    maxY = Math.Max(maxY, Math.Max(line.Y0, line.Y1) + offsetY + pad);
                }
            }
            // 4% padding per side; independently fit X and Y to the viewport.
            double width = Math.Max(40, maxX - minX);
            double height = Math.Max(40, maxY - minY);
            sceneWidth = width / .92;
            sceneHeight = height / .92;
            sceneMinX = (minX + maxX - sceneWidth) / 2;
            sceneMinY = (minY + maxY - sceneHeight) / 2;
        }
        (double ScaleX, double ScaleY, double RadiusScale, double OffsetX, double OffsetY) View()
        {
            double w = Math.Max(1, canvas.ActualWidth);
            double h = Math.Max(1, canvas.ActualHeight);
            double sx = w / sceneWidth * globalZoom;
            double sy = h / sceneHeight * globalZoom;
            double radiusScale = Math.Sqrt(sx * sy);
            return (sx, sy, radiusScale,
                (w - sceneWidth * sx) / 2 - sceneMinX * sx,
                (h - sceneHeight * sy) / 2 - sceneMinY * sy);
        }
        Point Screen(Point p)
        {
            var v = View();
            return new Point(p.X * v.ScaleX + v.OffsetX, p.Y * v.ScaleY + v.OffsetY);
        }
        Point World(Point p)
        {
            var v = View();
            return new Point((p.X - v.OffsetX) / v.ScaleX,
                (p.Y - v.OffsetY) / v.ScaleY);
        }
        Color DisplayColor(PlaygroundLine line, int index)
        {
            if (!rainbow) return (Color)ColorConverter.ConvertFromString(line.Color);
            double hue = ((index * .61803398875 + time * colorSpeed * .15 + line.Phase / (2 * Math.PI)) % 1 + 1) % 1;
            double h6 = hue * 6, f = h6 - Math.Floor(h6), q = 1 - f;
            return ((int)h6) switch
            {
                0 => Color.FromRgb(255, (byte)(f * 255), 0),
                1 => Color.FromRgb((byte)(q * 255), 255, 0),
                2 => Color.FromRgb(0, 255, (byte)(f * 255)),
                3 => Color.FromRgb(0, (byte)(q * 255), 255),
                4 => Color.FromRgb((byte)(f * 255), 0, 255),
                _ => Color.FromRgb(255, 0, (byte)(q * 255))
            };
        }
        (Point, Point) Endpoints(PlaygroundLine x)
        {
            var a = new Point(x.X0, x.Y0);
            var b = new Point(x.X1, x.Y1);
            double t = time * x.Speed + x.Phase;
            var c = new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            switch (x.Motion)
            {
                case "Rotate":
                    var cos = Math.Cos(t); var sin = Math.Sin(t);
                    return (new Point(c.X - dx * cos / 2 + dy * sin / 2, c.Y - dx * sin / 2 - dy * cos / 2),
                            new Point(c.X + dx * cos / 2 - dy * sin / 2, c.Y + dx * sin / 2 + dy * cos / 2));
                case "Pulse":
                    var scale = .55 + .45 * (1 + Math.Sin(t * 2)) / 2;
                    return (new Point(c.X - dx * scale / 2, c.Y - dy * scale / 2), new Point(c.X + dx * scale / 2, c.Y + dy * scale / 2));
                case "Orbit":
                    var ox = Math.Cos(t) * 48; var oy = Math.Sin(t) * 48;
                    return (new Point(a.X + ox, a.Y + oy), new Point(b.X + ox, b.Y + oy));
                case "Wave":
                    return (new Point(a.X, a.Y + Math.Sin(t) * 36), new Point(b.X, b.Y + Math.Sin(t + 2) * 36));
                case "Bounce":
                    var by = Math.Abs(Math.Sin(t)) * 85;
                    return (new Point(a.X, a.Y - by), new Point(b.X, b.Y - by));
                default: return (a, b);
            }
        }
        void Render()
        {
            if (!canvas.IsLoaded) return;
            canvas.Children.Clear();
            var v = View();
            if (showGrid)
            {
                // Grid follows the world coordinates, even while zoomed.
                double spacing = 50;
                double firstX = Math.Floor(sceneMinX / spacing) * spacing;
                double firstY = Math.Floor(sceneMinY / spacing) * spacing;
                var gridBrush = new SolidColorBrush(Color.FromArgb(45, 125, 163, 190));
                for (double x = firstX; x < sceneMinX + sceneWidth + spacing; x += spacing)
                {
                    double sx = Screen(new Point(x, 0)).X;
                    canvas.Children.Add(new Line { X1 = sx, Y1 = 0, X2 = sx, Y2 = canvas.ActualHeight,
                        Stroke = gridBrush, StrokeThickness = 1, IsHitTestVisible = false });
                }
                for (double y = firstY; y < sceneMinY + sceneHeight + spacing; y += spacing)
                {
                    double sy = Screen(new Point(0, y)).Y;
                    canvas.Children.Add(new Line { X1 = 0, Y1 = sy, X2 = canvas.ActualWidth, Y2 = sy,
                        Stroke = gridBrush, StrokeThickness = 1, IsHitTestVisible = false });
                }
            }
            if (showAxes)
            {
                var origin = Screen(new Point(sceneMinX + sceneWidth / 2, sceneMinY + sceneHeight / 2));
                var axisBrush = new SolidColorBrush(Color.FromArgb(100, 230, 230, 255));
                canvas.Children.Add(new Line { X1 = origin.X, Y1 = 0, X2 = origin.X, Y2 = canvas.ActualHeight, Stroke = axisBrush, StrokeDashArray = new DoubleCollection { 4, 6 }, IsHitTestVisible = false });
                canvas.Children.Add(new Line { X1 = 0, Y1 = origin.Y, X2 = canvas.ActualWidth, Y2 = origin.Y, Stroke = axisBrush, StrokeDashArray = new DoubleCollection { 4, 6 }, IsHitTestVisible = false });
            }
            var frame = new List<(Point A, Point B, double Radius, Color Color, double Alpha)>(lines.Count);
            for (int i = 0; i < lines.Count; i++)
            {
                var x = lines[i]; var (a, b) = Endpoints(x);
                if (psychedelicTwist)
                {
                    double angle = Math.Sin(time * .7 + x.Phase) * .35;
                    var c = new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                    Point Twist(Point p) => new(c.X + (p.X - c.X) * Math.Cos(angle) - (p.Y - c.Y) * Math.Sin(angle),
                        c.Y + (p.X - c.X) * Math.Sin(angle) + (p.Y - c.Y) * Math.Cos(angle));
                    a = Twist(a); b = Twist(b);
                }
                double pulse = psychedelicPulse ? .7 + .3 * (1 + Math.Sin(time * 3 + x.Phase)) : 1;
                frame.Add((Screen(a), Screen(b), x.Radius * v.RadiusScale * pulse, DisplayColor(x, i), x.Alpha * (incomingLines == null ? 1 : 1 - incomingBlend)));
            }
            if (incomingLines != null)
            {
                for (int i = 0; i < incomingLines.Count; i++)
                {
                    var x = incomingLines[i]; var (a, b) = Endpoints(x);
                    double pulse = psychedelicPulse ? .7 + .3 * (1 + Math.Sin(time * 3 + x.Phase)) : 1;
                    frame.Add((Screen(a), Screen(b), x.Radius * v.RadiusScale * pulse,
                        DisplayColor(x, i), x.Alpha * incomingBlend));
                }
            }
            void DrawLine(Point a, Point b, double radius, Color color, double alpha, bool glow)
            {
                if (glow)
                    canvas.Children.Add(new Line { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y,
                        Stroke = new SolidColorBrush(color), StrokeThickness = Math.Max(1, radius * 3.8),
                        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                        Opacity = alpha * .12, IsHitTestVisible = false });
                canvas.Children.Add(new Line { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y,
                    Stroke = new SolidColorBrush(color), StrokeThickness = Math.Max(.5, radius * 2),
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                    Opacity = alpha, IsHitTestVisible = false });
            }
            if (trails && !exporting)
            {
                trailHistory.Enqueue(frame);
                while (trailHistory.Count > maxTrailFrames) trailHistory.Dequeue();
                int age = 0;
                foreach (var oldFrame in trailHistory)
                {
                    double fade = (age + 1.0) / (trailHistory.Count + 1.0) * .27;
                    foreach (var item in oldFrame)
                        DrawLine(item.A, item.B, item.Radius, item.Color, item.Alpha * fade, false);
                    age++;
                }
            }
            else trailHistory.Clear();
            for (int i = 0; i < frame.Count; i++)
            {
                var f = frame[i];
                DrawLine(f.A, f.B, f.Radius, f.Color, f.Alpha, showGlow);
                if (showCenters)
                {
                    var center = new Ellipse { Width = 5, Height = 5, Fill = Brushes.White, Opacity = .6, IsHitTestVisible = false };
                    Canvas.SetLeft(center, (f.A.X + f.B.X) / 2 - 2.5);
                    Canvas.SetTop(center, (f.A.Y + f.B.Y) / 2 - 2.5); canvas.Children.Add(center);
                }
                if (i == selected && !exporting)
                {
                    foreach (var p in new[] { f.A, f.B })
                    {
                        var dot = new Ellipse { Width = 15, Height = 15, Fill = Brushes.White,
                            Stroke = Brushes.Black, StrokeThickness = 1.5, IsHitTestVisible = false };
                        Canvas.SetLeft(dot, p.X - 7.5); Canvas.SetTop(dot, p.Y - 7.5); canvas.Children.Add(dot);
                    }
                    var (a, b) = Endpoints(lines[i]);
                    positionText.Text = $"P0 ({a.X:F1}, {a.Y:F1})\nP1 ({b.X:F1}, {b.Y:F1})\nRho {(b - a).Length:F2}\nTheta {Math.Atan2(b.Y - a.Y, b.X - a.X):F3} rad";
                }
            }
            footer.Text = $"WPF reference only • {lines.Count} lines • t={time:F1}s • Zoom {globalZoom:F2}x • No GPU FXB execution";
        }
        void Select(int i) { selected = i; Refresh(); }
        objects.SelectionChanged += (_, _) => { if (!updating && objects.SelectedIndex >= 0) Select(objects.SelectedIndex); };
        nameBox.TextChanged += (_, _) =>
        {
            if (updating || Current() is not { } x) return;
            x.Name = nameBox.Text; // Refresh on lost focus to preserve caret position.
        };
        nameBox.LostFocus += (_, _) => { if (!updating) Refresh(); };
        motion.SelectionChanged += (_, _) =>
        {
            if (updating || Current() is not { } x || motion.SelectedItem is not ComboBoxItem item) return;
            x.Motion = item.Content.ToString() ?? "Static"; Refresh();
        };
        void Add(PlaygroundLine x)
        {
            if (lines.Count >= maxLines) return;
            lines.Add(x); selected = lines.Count - 1; Refresh();
        }
        objectButtons.Children.Add(AddButton("+ Add", () => Add(new PlaygroundLine { Name = $"Line {lines.Count + 1}", X0 = 90 + lines.Count * 8 % 360, Y0 = 100 + lines.Count * 11 % 300, X1 = 300 + lines.Count * 8 % 360, Y1 = 140 + lines.Count * 11 % 300 })));
        objectButtons.Children.Add(AddButton("Duplicate", () =>
        {
            if (Current() is not { } x || lines.Count >= maxLines) return;
            var copy = new PlaygroundLine { Name = x.Name + " copy", X0 = x.X0 + 18, Y0 = x.Y0 + 18, X1 = x.X1 + 18, Y1 = x.Y1 + 18, Radius = x.Radius, Alpha = x.Alpha, Speed = x.Speed, Phase = x.Phase, Motion = x.Motion, Color = x.Color };
            Add(copy);
        }));
        objectButtons.Children.Add(AddButton("Delete", () =>
        {
            if (Current() == null) return;
            lines.RemoveAt(selected); selected = Math.Min(selected, lines.Count - 1); Refresh();
        }));
        void Preset(string name, int count, Func<int, PlaygroundLine> factory)
        {
            presetFactories[name] = (count, factory);
            presets.Children.Add(AddButton(name, () =>
            {
                lines.Clear();
                for (int i = 0; i < Math.Min(count, maxLines); i++) lines.Add(factory(i));
                selected = lines.Count > 0 ? 0 : -1; time = 0; trailHistory.Clear(); FitScene(); Refresh();
            }));
        }
        string[] palette = { "#FF0000", "#00FF00", "#0000FF", "#FFFF00", "#00FFFF", "#FF00FF", "#FF8000", "#8000FF", "#00FF88", "#FF1493", "#FFD700", "#00BFFF" };
        Preset("Starburst", 16, i =>
        {
            var a = i * 2 * Math.PI / 16;
            return new PlaygroundLine { Name = $"Ray {i + 1}", X0 = 340 + Math.Cos(a) * 35, Y0 = 300 + Math.Sin(a) * 35, X1 = 340 + Math.Cos(a) * 170, Y1 = 300 + Math.Sin(a) * 170, Radius = 6, Color = palette[i % palette.Length], Motion = "Rotate", Speed = .15 };
        });
        Preset("Orbit", 24, i =>
        {
            var a = i * 2 * Math.PI / 24;
            return new PlaygroundLine { Name = $"Orbiter {i + 1}", X0 = 340 + Math.Cos(a) * 95, Y0 = 300 + Math.Sin(a) * 95, X1 = 340 + Math.Cos(a) * 145, Y1 = 300 + Math.Sin(a) * 145, Radius = 4, Color = palette[i % palette.Length], Motion = "Orbit", Speed = .4 + i % 5 * .1, Phase = a };
        });
        Preset("Wave field", 30, i => new PlaygroundLine { Name = $"Wave {i + 1}", X0 = 60 + i * 20, Y0 = 150, X1 = 60 + i * 20, Y1 = 450, Radius = 3, Color = palette[i % palette.Length], Motion = "Wave", Speed = 1.1, Phase = i * .27 });
        Preset("Constellation", 35, i =>
        {
            var a = i * 2 * Math.PI / 35; var b = (i + 7) * 2 * Math.PI / 35;
            return new PlaygroundLine { Name = $"Link {i + 1}", X0 = 340 + Math.Cos(a) * 190, Y0 = 300 + Math.Sin(a) * 190, X1 = 340 + Math.Cos(b) * 190, Y1 = 300 + Math.Sin(b) * 190, Radius = 2, Color = palette[i % palette.Length], Motion = "Pulse", Phase = a };
        });
        Preset("200 stress", 200, i => new PlaygroundLine { Name = $"Stress {i + 1}", X0 = 20 + (i * 41) % 620, Y0 = 20 + (i * 67) % 520, X1 = 20 + (i * 41) % 620 + 35, Y1 = 20 + (i * 67) % 520 + 30, Radius = 2, Alpha = .7, Color = palette[i % palette.Length], Motion = i % 2 == 0 ? "Wave" : "Rotate", Speed = .3 + i % 6 * .12, Phase = i * .19 });
        // Experimental presets use only the safe existing WPF motion modes.
        Preset("Neon vortex", 64, i =>
        {
            double a = i * Math.PI * 2 / 64, r = 35 + i * 2.8;
            return new PlaygroundLine { Name = $"Vortex {i + 1}", X0 = 340 + Math.Cos(a) * r, Y0 = 300 + Math.Sin(a) * r,
                X1 = 340 + Math.Cos(a + .7) * (r + 85), Y1 = 300 + Math.Sin(a + .7) * (r + 85),
                Radius = 2.5 + i % 5, Alpha = .82, Color = palette[i % palette.Length], Motion = "Rotate", Speed = .12 + i % 8 * .035, Phase = a };
        });
        Preset("Laser tunnel", 90, i =>
        {
            double a = i * Math.PI * 2 / 18, r = 18 + (i / 18) * 43;
            return new PlaygroundLine { Name = $"Tunnel {i + 1}", X0 = 340 + Math.Cos(a) * r, Y0 = 300 + Math.Sin(a) * r,
                X1 = 340 + Math.Cos(a) * (r + 85), Y1 = 300 + Math.Sin(a) * (r + 85),
                Radius = 1.8 + (i / 18), Alpha = .8, Color = palette[(i / 18 * 2 + i) % palette.Length], Motion = "Pulse", Speed = .8, Phase = i * .21 };
        });
        Preset("DNA helix", 84, i =>
        {
            double x = 65 + i * 6.5, a = i * .32;
            double y1 = 300 + Math.Sin(a) * 115, y2 = 300 - Math.Sin(a) * 115;
            return new PlaygroundLine { Name = $"Helix {i + 1}", X0 = x, Y0 = y1, X1 = x, Y1 = y2,
                Radius = 2.2, Alpha = .85, Color = palette[i % palette.Length], Motion = "Wave", Speed = 1.3, Phase = a };
        });
        Preset("Electric storm", 120, i =>
        {
            double x = 35 + (i * 73) % 610, y = 35 + (i * 97) % 495;
            return new PlaygroundLine { Name = $"Arc {i + 1}", X0 = x, Y0 = y, X1 = x + 15 + (i * 31) % 115, Y1 = y + (i % 2 == 0 ? 1 : -1) * (20 + (i * 19) % 90),
                Radius = 1.5 + i % 4, Alpha = .45 + i % 5 * .1, Color = palette[(i * 7) % palette.Length], Motion = "Wave", Speed = .7 + i % 9 * .18, Phase = i * .77 };
        });
        Preset("Kaleidoscope", 96, i =>
        {
            int ring = i / 16; double a = i % 16 * Math.PI / 8, r = 35 + ring * 31;
            return new PlaygroundLine { Name = $"Facet {i + 1}", X0 = 340 + Math.Cos(a) * r, Y0 = 300 + Math.Sin(a) * r,
                X1 = 340 + Math.Cos(a + Math.PI / 4) * (r + 48), Y1 = 300 + Math.Sin(a + Math.PI / 4) * (r + 48),
                Radius = 2 + ring * .65, Color = palette[(i + ring) % palette.Length], Motion = ring % 2 == 0 ? "Rotate" : "Pulse", Speed = .15 + ring * .07, Phase = a };
        });
        Preset("Meteor shower", 75, i =>
        {
            double x = 20 + (i * 103) % 630, y = 20 + (i * 59) % 520;
            return new PlaygroundLine { Name = $"Meteor {i + 1}", X0 = x, Y0 = y, X1 = x + 40 + i % 5 * 16, Y1 = y - 45 - i % 7 * 12,
                Radius = 2 + i % 5, Alpha = .6 + i % 4 * .1, Color = palette[i % palette.Length], Motion = "Orbit", Speed = .25 + i % 8 * .1, Phase = i * .43 };
        });
        Preset("Plasma grid", 100, i =>
        {
            int col = i % 10, row = i / 10; double x = 70 + col * 59, y = 65 + row * 50;
            return new PlaygroundLine { Name = $"Plasma {i + 1}", X0 = x - 17, Y0 = y, X1 = x + 17, Y1 = y,
                Radius = 3.5, Color = palette[(row + col) % palette.Length], Motion = "Rotate", Speed = .2 + row * .04, Phase = (row + col) * .35 };
        });
        Preset("Hyperspace", 180, i =>
        {
            double a = i * 2.399963229728653, r = 10 + Math.Sqrt(i / 180.0) * 245;
            return new PlaygroundLine { Name = $"Warp {i + 1}", X0 = 340 + Math.Cos(a) * r, Y0 = 300 + Math.Sin(a) * r,
                X1 = 340 + Math.Cos(a) * (r + 45), Y1 = 300 + Math.Sin(a) * (r + 45),
                Radius = 1.5 + i % 4, Alpha = .5 + i % 5 * .1, Color = palette[i % palette.Length], Motion = "Pulse", Speed = 1 + i % 6 * .2, Phase = i * .17 };
        });
        Preset("Rainbow cyclone", 120, i =>
        {
            double a = i * Math.PI * 2 / 120, r = 30 + i * 2.1;
            return new PlaygroundLine { Name = $"Cyclone {i + 1}", X0 = 340 + Math.Cos(a) * r,
                Y0 = 300 + Math.Sin(a) * r, X1 = 340 + Math.Cos(a + 1.2) * (r + 70),
                Y1 = 300 + Math.Sin(a + 1.2) * (r + 70), Radius = 2.5,
                Color = palette[i % palette.Length], Motion = "Rotate", Speed = .15 + (i % 9) * .03, Phase = a };
        });
        Preset("Mandala bloom", 144, i =>
        {
            double a = i * Math.PI * 2 / 24, ring = i / 24, r = 35 + ring * 38;
            return new PlaygroundLine { Name = $"Petal {i + 1}", X0 = 340 + Math.Cos(a) * r,
                Y0 = 300 + Math.Sin(a) * r, X1 = 340 + Math.Cos(a + .6) * (r + 65),
                Y1 = 300 + Math.Sin(a + .6) * (r + 65), Radius = 2.5 + ring * .3,
                Color = palette[(i + (int)ring) % palette.Length], Motion = ring % 2 == 0 ? "Pulse" : "Rotate",
                Speed = .25 + ring * .05, Phase = a };
        });
        Preset("Trippy lattice", 196, i =>
        {
            int col = i % 14, row = i / 14;
            double x = 65 + col * 43, y = 50 + row * 39;
            return new PlaygroundLine { Name = $"Lattice {i + 1}", X0 = x - 20, Y0 = y - 15,
                X1 = x + 20, Y1 = y + 15, Radius = 2.2, Alpha = .8,
                Color = palette[(col + row * 3) % palette.Length], Motion = "Rotate",
                Speed = .25 + (row % 4) * .11, Phase = (row + col) * .35 };
        });
        Preset("Prism explosion", 180, i =>
        {
            double a = i * 2.399963229728653, r = 18 + Math.Sqrt(i / 180.0) * 245;
            return new PlaygroundLine { Name = $"Prism {i + 1}", X0 = 340 + Math.Cos(a) * r,
                Y0 = 300 + Math.Sin(a) * r, X1 = 340 + Math.Cos(a + .45) * (r + 90),
                Y1 = 300 + Math.Sin(a + .45) * (r + 90), Radius = 1.7 + i % 4,
                Color = palette[i % palette.Length], Motion = "Pulse", Speed = 1 + i % 5 * .18, Phase = a };
        });
        Preset("Infinity ribbons", 110, i =>
        {
            double a = i * Math.PI * 2 / 110, x = 340 + Math.Sin(a) * 260;
            double y = 300 + Math.Sin(2 * a) * 190;
            return new PlaygroundLine { Name = $"Ribbon {i + 1}", X0 = x, Y0 = y,
                X1 = x + Math.Cos(a) * 45, Y1 = y + Math.Cos(2 * a) * 35,
                Radius = 3, Color = palette[i % palette.Length], Motion = "Wave", Speed = .65, Phase = a };
        });
        Preset("Chromatic rain", 160, i =>
        {
            double x = 35 + (i * 73) % 610, y = 25 + (i * 101) % 520;
            return new PlaygroundLine { Name = $"Drop {i + 1}", X0 = x, Y0 = y,
                X1 = x + Math.Sin(i * .9) * 24, Y1 = y + 35 + i % 6 * 14,
                Radius = 1.8 + i % 3, Color = palette[i % palette.Length], Motion = "Bounce",
                Speed = .5 + i % 7 * .14, Phase = i * .31 };
        });
        Label("Psychedelic Sequencer — keyframes & transitions");
        panel.Children.Add(new TextBlock { Text = "Capture the current scene or add a preset as a cue. Each cue holds for its duration, then crossfades into the next.",
            Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 7) });
        var cueList = new ListBox { Height = 105, Background = new SolidColorBrush(Color.FromRgb(24, 34, 52)),
            Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(59, 77, 102)) };
        panel.Children.Add(cueList);
        var cueActions = new WrapPanel { Margin = new Thickness(0, 6, 0, 2) }; panel.Children.Add(cueActions);
        var cuePreset = new ComboBox { Width = 175, Height = 32, Margin = new Thickness(0, 0, 6, 6),
            Background = new SolidColorBrush(Color.FromRgb(38, 52, 73)), Foreground = Brushes.White };
        if (TryFindResource("DarkSourceFilter") is Style presetStyle) cuePreset.Style = presetStyle;
        foreach (var key in presetFactories.Keys) cuePreset.Items.Add(key);
        cuePreset.SelectedItem = "Neon vortex";
        cueActions.Children.Add(cuePreset);
        var cueTiming = new WrapPanel(); panel.Children.Add(cueTiming);
        cueTiming.Children.Add(new TextBlock { Text = "Hold (s)", Foreground = muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 5) });
        var holdBox = new TextBox { Text = "5", Width = 44, Margin = new Thickness(0, 0, 12, 5),
            Background = new SolidColorBrush(Color.FromRgb(31, 45, 65)), Foreground = Brushes.White };
        cueTiming.Children.Add(holdBox);
        cueTiming.Children.Add(new TextBlock { Text = "Fade (s)", Foreground = muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 5) });
        var fadeBox = new TextBox { Text = "1.2", Width = 44, Margin = new Thickness(0, 0, 5, 5),
            Background = new SolidColorBrush(Color.FromRgb(31, 45, 65)), Foreground = Brushes.White };
        cueTiming.Children.Add(fadeBox);
        void StepDuration(TextBox target, double delta, double minimum, double maximum)
        {
            if (!double.TryParse(target.Text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value)) value = minimum;
            value = Math.Clamp(Math.Round((value + delta) * 10) / 10, minimum, maximum);
            target.Text = value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            if (cueList.SelectedIndex >= 0 && cueList.SelectedIndex < cues.Count)
            {
                if (ReferenceEquals(target, holdBox)) cues[cueList.SelectedIndex].Seconds = value;
                else cues[cueList.SelectedIndex].Crossfade = value;
                RefreshCues();
            }
        }
        cueTiming.Children.Add(AddButton("−", () => StepDuration(holdBox, -.5, .2, 120)));
        cueTiming.Children.Add(AddButton("+", () => StepDuration(holdBox, .5, .2, 120)));
        cueTiming.Children.Add(AddButton("Fade −", () => StepDuration(fadeBox, -.2, 0, 10)));
        cueTiming.Children.Add(AddButton("Fade +", () => StepDuration(fadeBox, .2, 0, 10)));

        double Duration(TextBox box, double fallback, double min, double max) =>
            double.TryParse(box.Text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, min, max) : fallback;
        bool refreshingCues = false;
        List<PlaygroundLine>? sceneBeforeCuePreview = null;
        void PreviewCue(int index)
        {
            if (index < 0 || index >= cues.Count || exporting) return;
            if (sceneBeforeCuePreview == null)
                sceneBeforeCuePreview = CloneLines(lines);
            holdBox.Text = cues[index].Seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            fadeBox.Text = cues[index].Crossfade.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            sequencing = false;
            incomingLines = null;
            incomingBlend = 0;
            lines.Clear();
            lines.AddRange(CloneLines(cues[index].Lines).Take(maxLines));
            selected = lines.Count > 0 ? 0 : -1;
            time = 0;
            trailHistory.Clear();
            FitScene();
            Refresh();
        }
        cueList.SelectionChanged += (_, _) =>
        {
            if (!refreshingCues && cueList.SelectedIndex >= 0)
                PreviewCue(cueList.SelectedIndex);
        };
        void RefreshCues()
        {
            int index = cueList.SelectedIndex;
            refreshingCues = true;
            try
            {
                cueList.ItemsSource = null;
                cueList.ItemsSource = cues.Select((c, i) => $"{i + 1:00}  {c.Name}  {c.Seconds:0.#}s  ↝ {c.Crossfade:0.#}s").ToList();
                cueList.SelectedIndex = cues.Count == 0 ? -1 : Math.Clamp(index, 0, cues.Count - 1);
            }
            finally { refreshingCues = false; }
        }
        void AddCue(string name, List<PlaygroundLine> snapshot)
        {
            if (cues.Count >= 32) { MessageBox.Show(window, "Maximum 32 cues."); return; }
            cues.Add(new PlaygroundCue { Name = name, Lines = CloneLines(snapshot),
                Seconds = Duration(holdBox, 5, .2, 120), Crossfade = Duration(fadeBox, 1.2, 0, 10) });
            RefreshCues();
            cueList.SelectedIndex = cues.Count - 1;
            PreviewCue(cues.Count - 1);
        }
        cueActions.Children.Add(AddButton("+ Preset cue", () =>
        {
            if (cuePreset.SelectedItem is not string name || !presetFactories.TryGetValue(name, out var p)) return;
            AddCue(name, Enumerable.Range(0, Math.Min(maxLines, p.Count)).Select(p.Factory).ToList());
        }));
        cueActions.Children.Add(AddButton("+ Current scene", () => AddCue("Custom scene", lines)));
        cueActions.Children.Add(AddButton("Return to scene", () =>
        {
            if (sceneBeforeCuePreview == null) return;
            sequencing = false;
            incomingLines = null; incomingBlend = 0;
            lines.Clear(); lines.AddRange(sceneBeforeCuePreview);
            sceneBeforeCuePreview = null;
            selected = lines.Count > 0 ? 0 : -1;
            trailHistory.Clear(); FitScene(); Refresh();
            refreshingCues = true;
            try { cueList.SelectedIndex = -1; }
            finally { refreshingCues = false; }
        }));
        cueActions.Children.Add(AddButton("Remove cue", () =>
        {
            if (cueList.SelectedIndex < 0) return;
            cues.RemoveAt(cueList.SelectedIndex); RefreshCues();
        }));
        cueActions.Children.Add(AddButton("↑", () =>
        {
            int i = cueList.SelectedIndex; if (i < 1) return;
            (cues[i - 1], cues[i]) = (cues[i], cues[i - 1]); RefreshCues(); cueList.SelectedIndex = i - 1;
        }));
        cueActions.Children.Add(AddButton("↓", () =>
        {
            int i = cueList.SelectedIndex; if (i < 0 || i >= cues.Count - 1) return;
            (cues[i + 1], cues[i]) = (cues[i], cues[i + 1]); RefreshCues(); cueList.SelectedIndex = i + 1;
        }));
        var sequenceActions = new WrapPanel(); panel.Children.Add(sequenceActions);
        Button sequenceButton = null!;
        sequenceButton = AddButton("▶ Play sequence", () =>
        {
            if (cues.Count == 0) { MessageBox.Show(window, "Add a cue first."); return; }
            sequencing = !sequencing;
            sequenceTime = 0;
            incomingLines = null; incomingBlend = 0;
            if (sequencing) { playing = true; playButton.Content = "Pause"; }
            sequenceButton.Content = sequencing ? "■ Stop sequence" : "▶ Play sequence";
        });
        sequenceActions.Children.Add(sequenceButton);
        string SequencePath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "FnaShaderDemo", "roundline-sequence.json");
        sequenceActions.Children.Add(AddButton("Save sequence", () =>
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(SequencePath())!);
                File.WriteAllText(SequencePath(), JsonSerializer.Serialize(cues, new JsonSerializerOptions { WriteIndented = true }));
                MessageBox.Show(window, SequencePath(), "Sequence saved"); }
            catch (Exception ex) { MessageBox.Show(window, ex.Message, "Save failed"); }
        }));
        sequenceActions.Children.Add(AddButton("Load sequence", () =>
        {
            try { var loaded = JsonSerializer.Deserialize<List<PlaygroundCue>>(File.ReadAllText(SequencePath())) ?? new();
                cues.Clear(); cues.AddRange(loaded.Where(c => c.Lines != null).Take(32)); RefreshCues(); }
            catch (Exception ex) { MessageBox.Show(window, ex.Message, "Load failed"); }
        }));
        // Timeline is deterministic: a cue's hold time includes its outgoing crossfade.
        double SequenceLength() => cues.Sum(c => Math.Max(.2, c.Seconds));
        void SeekSequence(double t)
        {
            if (cues.Count == 0) return;
            t = Math.Clamp(t, 0, Math.Max(0, SequenceLength() - .00001));
            int index = 0; double offset = t;
            while (index < cues.Count - 1 && offset >= Math.Max(.2, cues[index].Seconds))
                offset -= Math.Max(.2, cues[index++].Seconds);
            var cue = cues[index];
            var duration = Math.Max(.2, cue.Seconds);
            var fade = Math.Min(duration, Math.Max(0, cue.Crossfade));
            var next = (index + 1) % cues.Count;
            lines.Clear(); lines.AddRange(CloneLines(cue.Lines).Take(maxLines));
            incomingLines = fade > 0 && offset >= duration - fade
                ? CloneLines(cues[next].Lines).Take(maxLines).ToList() : null;
            incomingBlend = incomingLines == null ? 0 : (offset - (duration - fade)) / fade;
            selected = -1;
            // Fit to the union to prevent zoom jumps at the crossfade.
            var saved = incomingLines;
            if (saved != null) lines.AddRange(saved);
            FitScene();
            if (saved != null) lines.RemoveRange(lines.Count - saved.Count, saved.Count);
            Refresh();
        }
        sequenceActions.Children.Add(AddButton("Export Studio…", () =>
        {
            if (cues.Count == 0 || exporting) { MessageBox.Show(window, "Add a cue before exporting."); return; }
            var oldLines = CloneLines(lines); var oldSelected = selected; var oldTime = time;
            var oldPlaying = playing; var oldSequencing = sequencing;
            var oldIncoming = incomingLines; var oldBlend = incomingBlend;
            _ = ShowRoundLineExportDialog(window, canvas, SequenceLength(),
                beginExport: () => { exporting = true; playing = false; sequencing = false; },
                renderAtTime: t => { time = t; SeekSequence(t); Render(); },
                endExport: () =>
                {
                    lines.Clear(); lines.AddRange(oldLines); selected = oldSelected; time = oldTime;
                    playing = oldPlaying; sequencing = oldSequencing; exporting = false;
                    incomingLines = oldIncoming; incomingBlend = oldBlend;
                    sequenceButton.Content = sequencing ? "■ Stop sequence" : "▶ Play sequence";
                    FitScene(); Refresh();
                });
        }));
        Label("Scene files");
        var sceneFileStatus = new TextBlock { Foreground = muted, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 7) };
        void UpdateSceneFileStatus() => sceneFileStatus.Text =
            $"{(File.Exists(ScenePath()) ? "Saved scene available" : "No saved scene yet")}  •  {ScenePath()}";
        panel.Children.Add(sceneFileStatus);
        UpdateSceneFileStatus();
        files.Children.Add(AddButton("Save JSON", () =>
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(ScenePath())!); File.WriteAllText(ScenePath(), JsonSerializer.Serialize(lines, new JsonSerializerOptions { WriteIndented = true })); UpdateSceneFileStatus(); MessageBox.Show(window, ScenePath(), "Scene saved"); }
            catch (Exception ex) { MessageBox.Show(window, ex.Message, "Save failed"); }
        }));
        files.Children.Add(AddButton("Load JSON", () =>
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<List<PlaygroundLine>>(File.ReadAllText(ScenePath())) ?? new();
                lines.Clear(); lines.AddRange(loaded.Where(x => x != null).Take(maxLines)); selected = lines.Count > 0 ? 0 : -1; time = 0; trailHistory.Clear(); FitScene(); Refresh(); UpdateSceneFileStatus();
            }
            catch (Exception ex) { MessageBox.Show(window, ex.Message, "Load failed"); }
        }));
        // Endpoint editing uses the currently selected line's unanimated endpoints.
        int dragEndpoint = -1;
        canvas.MouseLeftButtonDown += (_, e) =>
        {
            var p = World(e.GetPosition(canvas));
            double best = 30; int nearest = -1, endpoint = -1;
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                var (a, b) = Endpoints(lines[i]);
                var da = (p - a).Length; var db = (p - b).Length;
                if (da < best) { best = da; nearest = i; endpoint = 0; }
                if (db < best) { best = db; nearest = i; endpoint = 1; }
            }
            if (nearest < 0) return;
            Select(nearest); dragEndpoint = endpoint;
            canvas.CaptureMouse();
        };
        canvas.MouseMove += (_, e) =>
        {
            if (dragEndpoint < 0 || e.LeftButton != MouseButtonState.Pressed || Current() is not { } x) return;
            var p = World(e.GetPosition(canvas));
            if (dragEndpoint == 0) { x.X0 = p.X; x.Y0 = p.Y; }
            else { x.X1 = p.X; x.Y1 = p.Y; }
            Render();
        };
        canvas.MouseLeftButtonUp += (_, _) => { dragEndpoint = -1; canvas.ReleaseMouseCapture(); };
        canvas.LostMouseCapture += (_, _) => dragEndpoint = -1;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        timer.Tick += (_, _) =>
        {
            if (!playing || exporting) return;
            time += timer.Interval.TotalSeconds;
            if (sequencing && cues.Count > 0)
            {
                sequenceTime = (sequenceTime + timer.Interval.TotalSeconds) % SequenceLength();
                SeekSequence(sequenceTime);
            }
            Render();
        };
        canvas.SizeChanged += (_, _) => Render();
        window.Loaded += (_, _) => { timer.Start(); Refresh(); };
        window.Closed += (_, _) => timer.Stop();
        lines.Add(new PlaygroundLine { Name = "Main line", Motion = "Static", Radius = 12 });
        selected = 0;
        FitScene();
        Refresh();
        window.Show();
    }
}
