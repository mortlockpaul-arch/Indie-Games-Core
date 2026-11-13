using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace IndieGames.BuildManager;

/// <summary>Compact audio conversion hub. Conversion work remains in MainWindow.</summary>
public sealed class AudioConversionWindow : Window
{
    private readonly Func<int> _selectedCount;
    private readonly TextBlock _selection;
    private readonly TextBox _extractor, _ffmpeg, _decoder;

    public AudioConversionWindow(
        Func<int> selectedCount,
        Action convertXnb, Action convertBanks, Action previewPcm, Action installPcm,
        Action repairXma, Action cancel,
        Func<string> getExtractor, Action<string> setExtractor,
        Func<string> getFfmpeg, Action<string> setFfmpeg,
        Func<string> getDecoder, Action<string> setDecoder)
    {
        _selectedCount = selectedCount;
        Title = "Audio Conversion | Indie Games Build Manager";
        Width = 1020; Height = 770; MinWidth = 760; MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = B("#0F1726"); Foreground = B("#E5ECF8");

        var root = new DockPanel { Margin = new Thickness(18, 15, 18, 12) };
        Content = root;

        var header = new StackPanel { Margin = new Thickness(2, 0, 2, 10) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        header.Children.Add(new TextBlock { Text = "Audio Conversion", FontSize = 24, FontWeight = FontWeights.Bold });
        header.Children.Add(new TextBlock { Text = "Convert Xbox sound effects and XACT wave banks for FNA.", Foreground = B("#A8B5C8"), FontSize = 12, Margin = new Thickness(0, 3, 0, 5) });
        _selection = new TextBlock { Foreground = B("#93C5FD"), FontSize = 12, FontWeight = FontWeights.SemiBold };
        header.Children.Add(_selection);
        RefreshSelection();

        var footer = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        footer.Children.Add(left);
        left.Children.Add(CreateButton("Apply Paths", SavePaths, "#334155", 112));
        left.Children.Add(CreateButton("Refresh Selection", RefreshSelection, "#334155", 142));
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(right, 1); footer.Children.Add(right);
        right.Children.Add(CreateButton("Cancel Conversion", cancel, "#92400E", 146));
        right.Children.Add(CreateButton("Close", Close, "#334155", 84));

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = true };
        root.Children.Add(scroll);
        var body = new StackPanel(); scroll.Content = body;

        var xma = Section("XMA2 SoundEffect repair", "Convert Xbox 360 XMA2 SoundEffect XNB files to Windows PCM. Originals are backed up; rebuild to deploy.");
        xma.ContentPanel.Children.Add(CreateButton("Repair XMA2 Audio", () => { SavePaths(); repairXma(); }, "#2563EB", 180));
        body.Children.Add(xma.Container);

        var xnb = Section("Songs and sound effects (XNB)", "Run Convert-XnbAudio.ps1 with the existing extractor and FFmpeg.");
        xnb.ContentPanel.Children.Add(CreateButton("Convert XNB Audio", () => { SavePaths(); convertXnb(); }, "#2563EB", 180));
        body.Children.Add(xnb.Container);

        var banks = Section("XACT wave banks (XWB / XSB)", "Convert wave banks and inspect the report before testing the game.");
        banks.ContentPanel.Children.Add(CreateButton("Convert Wave Banks", () => { SavePaths(); convertBanks(); }, "#2563EB", 180));
        body.Children.Add(banks.Container);

        var recovery = Section("Recover XMA2 / WMA wave banks", "Rebuild a PCM XWB from decoded WAV tracks. Preview first; installation backs up the original bank and preserves its metadata.");
        recovery.ContentPanel.Children.Add(CreateButton("Preview PCM Rebuild", previewPcm, "#334155", 180));
        recovery.ContentPanel.Children.Add(CreateButton("Install PCM Wave Bank", installPcm, "#2563EB", 190));
        body.Children.Add(recovery.Container);

        var tools = Section("Conversion tools", "Shared with Build Manager. Paths are applied when you run a conversion or choose Apply Paths.");
        _extractor = AddPath(tools.ContentPanel, "XNB extractor", getExtractor());
        _ffmpeg = AddPath(tools.ContentPanel, "FFmpeg", getFfmpeg());
        _decoder = AddPath(tools.ContentPanel, "vgmstream decoder", getDecoder());
        body.Children.Add(tools.Container);

        void SavePaths()
        {
            setExtractor((_extractor?.Text ?? string.Empty).Trim());
            setFfmpeg((_ffmpeg?.Text ?? string.Empty).Trim());
            setDecoder((_decoder?.Text ?? string.Empty).Trim());
        }
    }

    private void RefreshSelection() => _selection.Text = $"Selected projects in Build Manager: {_selectedCount()}";

    private static (Border Container, WrapPanel ContentPanel) Section(string title, string description)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 3) });
        stack.Children.Add(new TextBlock { Text = description, Foreground = B("#A8B5C8"), FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        stack.Children.Add(actions);
        var panel = new Border { Background = B("#19263B"), BorderBrush = B("#31435F"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11), Padding = new Thickness(15, 11, 15, 10), Margin = new Thickness(0, 0, 0, 9), Child = stack };
        return (panel, actions);
    }

    private static TextBox AddPath(Panel parent, string label, string value)
    {
        var line = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(138) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.Children.Add(new TextBlock { Text = label, Foreground = B("#CBD5E1"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var field = new TextBox { Text = value, Height = 29, FontSize = 11.5, VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(9, 2, 9, 2), Background = B("#101B2D"), Foreground = B("#E5E7EB"),
            BorderBrush = B("#475569"), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Stretch };
        Grid.SetColumn(field, 1); line.Children.Add(field);
        // WrapPanel does not stretch its children; use an explicit responsive host.
        var host = new Grid { Width = 680, MaxWidth = 680 };
        host.Children.Add(line);
        parent.Children.Add(host);
        return field;
    }

    private static System.Windows.Controls.Button CreateButton(string label, Action action, string background, double width)
    {
        var button = new System.Windows.Controls.Button { Content = label, Width = width, Height = 34, Margin = new Thickness(0, 0, 9, 2),
            Background = B(background), Foreground = Brushes.White, BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand, FontSize = 12, FontWeight = FontWeights.SemiBold };
        var template = new ControlTemplate(typeof(System.Windows.Controls.Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter); template.VisualTree = border;
        var hover = new Trigger { Property = System.Windows.Controls.Button.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(System.Windows.Controls.Button.OpacityProperty, 0.82)); template.Triggers.Add(hover);
        var disabled = new Trigger { Property = System.Windows.Controls.Button.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(System.Windows.Controls.Button.OpacityProperty, 0.45)); template.Triggers.Add(disabled);
        button.Template = template;
        button.Click += (_, _) => action();
        return button;
    }

    private static Brush B(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
}
