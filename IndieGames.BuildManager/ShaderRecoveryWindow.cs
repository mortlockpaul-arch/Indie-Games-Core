using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.Win32;

namespace IndieGames.BuildManager;

/// <summary>One UI for the existing shader services; execution stays in MainWindow's
/// ExecuteAsync pipeline so cancellation, safety prompts and logging are shared.</summary>
public sealed class ShaderRecoveryWindow : Window
{
    private readonly Action _cancel;
    private readonly Action<bool, bool, bool> _setOptions;
    private readonly Func<int> _selectedCount;
    private readonly RichTextBox _output = new();
    private readonly ShaderRecoveryReports _reports = new();
    private readonly StringBuilder _rawLog = new();
    private readonly CheckBox _recurse = new() { Content = "Include subfolders", IsChecked = true };
    private readonly CheckBox _overwrite = new() { Content = "Overwrite previous recovery outputs" };
    private readonly CheckBox _deploy = new() { Content = "Deploy verified candidates (backs up originals; confirmation required)" };
    private readonly TextBox _decompiler = new();
    private readonly TextBox _extractor = new();
    private readonly TextBox _script = new();
    private readonly TextBlock _summary = new();
    private readonly CheckBox _shaderOnly = new() { Content = "Show shader messages only" };
    private int _lineCount;

    // ShaderRecovery UI v2
    private readonly System.Collections.Generic.List<Control>
        _operationControls = new();

    private Button? _cancelButton;
    private bool _busy;
    private bool _cancelling;
    private readonly TextBlock _operationStatus = new();
    private readonly ProgressBar _operationProgress = new();

    public void SetOperationState(bool busy, bool cancelling = false)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(
                () => SetOperationState(busy, cancelling)));
            return;
        }

        _busy = busy;
        _cancelling = cancelling;

        foreach (var control in _operationControls)
            control.IsEnabled = !busy;

        if (_cancelButton != null)
        {
            _cancelButton.IsEnabled = busy && !cancelling;
            _cancelButton.Content = cancelling
                ? "Cancelling..."
                : "Cancel operation";
        }

        _operationStatus.Text = cancelling
            ? "Cancelling - waiting for safe shutdown"
            : busy ? "Operation running" : "Ready";

        _operationStatus.Foreground = Brush(
            cancelling ? "#F3C66A" :
            busy ? "#6BC7FF" : "#43D9B0");

        _operationProgress.IsIndeterminate = busy;
        _operationProgress.Visibility = busy
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public ShaderRecoveryWindow(Func<int> selectedCount, Action repair, Action recover,
        Action extract, Action package, Action cancel,
        Func<(bool recurse, bool overwrite, bool deploy)> getOptions,
        Action<bool, bool, bool> setOptions,
        Func<string> getDecompiler, Action<string> setDecompiler,
        Func<string> getExtractor, Action<string> setExtractor,
        Func<string> getScript, Action<string> setScript)
    {
        _selectedCount = selectedCount;
        _cancel = cancel;
        _setOptions = setOptions;
        Title = "Shader Recovery | IndieGames Build Manager";
        Width = 1060; Height = 790; MinWidth = 760; MinHeight = 560;
        Background = Brush("#101722"); Foreground = Brush("#E5E7EB");
        InstallRecoveryStyles();

        var initial = getOptions();
        _recurse.IsChecked = initial.recurse;
        _overwrite.IsChecked = initial.overwrite;
        _deploy.IsChecked = initial.deploy;
        _decompiler.Text = getDecompiler(); _extractor.Text = getExtractor(); _script.Text = getScript();
        _decompiler.TextChanged += (_, _) => setDecompiler(_decompiler.Text);
        _extractor.TextChanged += (_, _) => setExtractor(_extractor.Text);
        _script.TextChanged += (_, _) => setScript(_script.Text);
        void sync() => _setOptions(_recurse.IsChecked == true, _overwrite.IsChecked == true, _deploy.IsChecked == true);
        _recurse.Checked += (_, _) => sync(); _recurse.Unchecked += (_, _) => sync();
        _overwrite.Checked += (_, _) => sync(); _overwrite.Unchecked += (_, _) => sync();
        _deploy.Checked += (_, _) => sync(); _deploy.Unchecked += (_, _) => sync();

        var layout = new DockPanel { Margin = new Thickness(16) };
        Content = layout;
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(heading, Dock.Top); layout.Children.Add(heading);
        heading.Children.Add(new TextBlock { Text = "Shader Recovery", FontSize = 24, FontWeight = FontWeights.Bold, Foreground = Brush("#6BC7FF") });
        _summary.Text = "Select games in the main window. Known repairs install shaders with backups; recovery produces review artifacts.";
        _summary.Foreground = Brush("#A6ADBA"); _summary.TextWrapping = TextWrapping.Wrap;
        heading.Children.Add(_summary);

        var operations = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(operations, Dock.Top); layout.Children.Add(operations);
        AddButton(operations, "1  Repair known shaders", repair, "#315B75");
        AddButton(operations, "2  Inspect and Extract XNBs", extract, "#315B75");
        AddButton(operations, "3  Recover HLSL + compile", recover, "#315B75");
        AddButton(operations, "4  Package / deploy", package, "#276B57");
        _cancelButton = AddButton(
            operations,
            "Cancel operation",
            () =>
            {
                if (!_busy || _cancelling) return;

                SetOperationState(true, true);
                AppendLog("[CANCEL] Cancellation requested.");
                _cancel();
            },
            "#713B46",
            false);

        _cancelButton.IsEnabled = false;

        var options = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(options, Dock.Top); layout.Children.Add(options);
        foreach (var option in new[] { _recurse, _overwrite, _deploy })
        {
            option.Margin = new Thickness(0, 0, 18, 6);
            option.Foreground = Brush("#D6DEE9");
            options.Children.Add(option);
            _operationControls.Add(option);
        }
        var advanced = new Expander { Header = "Decompiler / extractor paths (advanced)", Foreground = Brush("#CBD5E1"), Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(advanced, Dock.Top); layout.Children.Add(advanced);
        var fields = new StackPanel { Margin = new Thickness(0, 6, 0, 6) };
        advanced.Content = fields;
        AddField(fields, "XnaEffectDecompiler project", _decompiler);
        AddField(fields, "XnbExtractor executable", _extractor);
        AddField(fields, "Convert-XnbEffects.ps1", _script);

        _operationControls.Add(_decompiler);
        _operationControls.Add(_extractor);
        _operationControls.Add(_script);

        var statusPanel = new StackPanel
        {
            Margin = new Thickness(0, 2, 0, 8)
        };

        DockPanel.SetDock(statusPanel, Dock.Top);
        layout.Children.Add(statusPanel);

        _operationStatus.FontSize = 12;
        _operationStatus.Margin = new Thickness(0, 0, 0, 5);
        statusPanel.Children.Add(_operationStatus);

        _operationProgress.Height = 4;
        _operationProgress.Foreground = Brush("#58B9FF");
        _operationProgress.Background = Brush("#253347");
        statusPanel.Children.Add(_operationProgress);

        SetOperationState(false);

        Closing += (_, e) =>
        {
            if (!_busy) return;

            e.Cancel = true;

            if (_cancelling) return;

            if (MessageBox.Show(
                this,
                "Cancel the current operation? The window will remain open until shutdown completes.",
                "Shader Recovery",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                SetOperationState(true, true);
                _cancel();
            }
        };

        var reports = _reports.CreatePanel();
        DockPanel.SetDock(reports, Dock.Top);
        layout.Children.Add(reports);

        var logBar = new DockPanel { Margin = new Thickness(0, 4, 0, 8) };
        DockPanel.SetDock(logBar, Dock.Top); layout.Children.Add(logBar);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(tools, Dock.Right); logBar.Children.Add(tools);
        _shaderOnly.Foreground = Brush("#D6DEE9"); _shaderOnly.Margin = new Thickness(0, 5, 12, 0);
        _shaderOnly.Checked += (_, _) => RebuildLog(); _shaderOnly.Unchecked += (_, _) => RebuildLog();
        tools.Children.Add(_shaderOnly);
        AddButton(tools, "Save log", SaveLog, "#344256", false);
        AddButton(tools, "Copy log", () => Clipboard.SetText(_rawLog.ToString()), "#344256", false);
        AddButton(tools, "Clear", () => { _rawLog.Clear(); _output.Document.Blocks.Clear(); _lineCount = 0; }, "#344256", false);
        logBar.Children.Add(new TextBlock { Text = "Live shared output", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("#6BC7FF") });

        _output.IsReadOnly = true; _output.IsUndoEnabled = false; _output.IsDocumentEnabled = false;
        _output.Background = Brush("#0B111B"); _output.Foreground = Brush("#D6DEE9");
        _output.BorderBrush = Brush("#344256"); _output.BorderThickness = new Thickness(1);
        _output.FontFamily = new FontFamily("Consolas"); _output.FontSize = 12;
        _output.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _output.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        _output.Document = new FlowDocument { PagePadding = new Thickness(8), ColumnWidth = 100000 };
        layout.Children.Add(_output);
        _reports.MoveReadyStatus(layout, options);
    }

    private void InstallRecoveryStyles()
    {
        const string xaml = """
<ResourceDictionary
    xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">

    <Style TargetType="{x:Type Button}">
        <Setter Property="Foreground" Value="#E5E7EB"/>
        <Setter Property="Background" Value="#26384D"/>
        <Setter Property="BorderBrush" Value="#41546C"/>
        <Setter Property="BorderThickness" Value="1"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="FontWeight" Value="SemiBold"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Button}">
                    <Border x:Name="Chrome"
                            CornerRadius="6"
                            Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}"
                            BorderThickness="{TemplateBinding BorderThickness}"
                            Padding="{TemplateBinding Padding}">
                        <ContentPresenter
                            HorizontalAlignment="Center"
                            VerticalAlignment="Center"
                            RecognizesAccessKey="True"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Chrome"
                                    Property="BorderBrush"
                                    Value="#78BFFF"/>
                            <Setter TargetName="Chrome"
                                    Property="Opacity"
                                    Value="0.86"/>
                        </Trigger>
                        <Trigger Property="IsPressed" Value="True">
                            <Setter TargetName="Chrome"
                                    Property="Opacity"
                                    Value="0.65"/>
                        </Trigger>
                        <Trigger Property="IsKeyboardFocused" Value="True">
                            <Setter TargetName="Chrome"
                                    Property="BorderBrush"
                                    Value="#6BC7FF"/>
                        </Trigger>
                        <Trigger Property="IsEnabled" Value="False">
                            <Setter TargetName="Chrome"
                                    Property="Opacity"
                                    Value="0.38"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType="{x:Type CheckBox}">
        <Setter Property="Foreground" Value="#D6DEE9"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type CheckBox}">
                    <StackPanel Orientation="Horizontal">
                        <Border x:Name="Box"
                                Width="16" Height="16"
                                CornerRadius="3"
                                Background="#182234"
                                BorderBrush="#61748B"
                                BorderThickness="1"
                                VerticalAlignment="Center">
                            <Path x:Name="Tick"
                                  Data="M 3,7 L 6,10 L 12,3"
                                  Stroke="White"
                                  StrokeThickness="2"
                                  StrokeStartLineCap="Round"
                                  StrokeEndLineCap="Round"
                                  Visibility="Collapsed"/>
                        </Border>
                        <ContentPresenter
                            Margin="7,0,0,0"
                            VerticalAlignment="Center"
                            RecognizesAccessKey="True"/>
                    </StackPanel>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsChecked" Value="True">
                            <Setter TargetName="Box"
                                    Property="Background"
                                    Value="#2563A0"/>
                            <Setter TargetName="Tick"
                                    Property="Visibility"
                                    Value="Visible"/>
                        </Trigger>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Box"
                                    Property="BorderBrush"
                                    Value="#6BC7FF"/>
                        </Trigger>
                        <Trigger Property="IsEnabled" Value="False">
                            <Setter Property="Opacity" Value="0.45"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key="RecoveryThumb"
           TargetType="{x:Type Thumb}">
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Thumb}">
                    <Border x:Name="Grip"
                            Margin="2"
                            CornerRadius="5"
                            Background="#43546B"/>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Grip"
                                    Property="Background"
                                    Value="#68839E"/>
                        </Trigger>
                        <Trigger Property="IsDragging" Value="True">
                            <Setter TargetName="Grip"
                                    Property="Background"
                                    Value="#58B9FF"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key="RecoveryTrackButton"
           TargetType="{x:Type RepeatButton}">
        <Setter Property="Focusable" Value="False"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type RepeatButton}">
                    <Border Background="Transparent"/>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType="{x:Type ScrollBar}">
        <Setter Property="Background" Value="#101722"/>
        <Setter Property="Width" Value="13"/>
        <Setter Property="MinWidth" Value="13"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type ScrollBar}">
                    <Border Background="{TemplateBinding Background}">
                        <Track x:Name="PART_Track"
                               Orientation="{TemplateBinding Orientation}"
                               IsDirectionReversed="True">
                            <Track.DecreaseRepeatButton>
                                <RepeatButton
                                    Style="{StaticResource RecoveryTrackButton}"
                                    Command="ScrollBar.PageUpCommand"/>
                            </Track.DecreaseRepeatButton>
                            <Track.Thumb>
                                <Thumb Style="{StaticResource RecoveryThumb}"/>
                            </Track.Thumb>
                            <Track.IncreaseRepeatButton>
                                <RepeatButton
                                    Style="{StaticResource RecoveryTrackButton}"
                                    Command="ScrollBar.PageDownCommand"/>
                            </Track.IncreaseRepeatButton>
                        </Track>
                    </Border>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
        <Style.Triggers>
            <Trigger Property="Orientation" Value="Horizontal">
                <Setter Property="Width" Value="Auto"/>
                <Setter Property="Height" Value="13"/>
                <Setter Property="Template">
                    <Setter.Value>
                        <ControlTemplate TargetType="{x:Type ScrollBar}">
                            <Border Background="#101722">
                                <Track x:Name="PART_Track"
                                       Orientation="Horizontal"
                                       IsDirectionReversed="False">
                                    <Track.DecreaseRepeatButton>
                                        <RepeatButton
                                            Style="{StaticResource RecoveryTrackButton}"
                                            Command="ScrollBar.PageLeftCommand"/>
                                    </Track.DecreaseRepeatButton>
                                    <Track.Thumb>
                                        <Thumb Style="{StaticResource RecoveryThumb}"/>
                                    </Track.Thumb>
                                    <Track.IncreaseRepeatButton>
                                        <RepeatButton
                                            Style="{StaticResource RecoveryTrackButton}"
                                            Command="ScrollBar.PageRightCommand"/>
                                    </Track.IncreaseRepeatButton>
                                </Track>
                            </Border>
                        </ControlTemplate>
                    </Setter.Value>
                </Setter>
            </Trigger>
        </Style.Triggers>
    </Style>

</ResourceDictionary>
""";

        var styles = (ResourceDictionary)
            System.Windows.Markup.XamlReader.Parse(xaml);

        Resources.MergedDictionaries.Add(styles);
    }

    private static Brush Brush(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
    private static void AddField(Panel parent, string label, TextBox field)
    {
        parent.Children.Add(new TextBlock { Text = label, Foreground = Brush("#A6ADBA"), Margin = new Thickness(0, 5, 0, 2) });
        field.Background = Brush("#182234"); field.Foreground = Brush("#E5E7EB");
        field.BorderBrush = Brush("#344256"); field.Padding = new Thickness(5);
        parent.Children.Add(field);
    }
    private Button AddButton(Panel parent, string label, Action action, string background, bool requiresSelection = true)
    {
        var button = new Button { Content = label, Background = Brush(background), Foreground = Brushes.White,
            Padding = new Thickness(11, 7, 11, 7), Margin = new Thickness(0, 0, 8, 5), MinHeight = 32 };
        button.Click += (_, _) =>
        {
            if (requiresSelection && _selectedCount() == 0)
            {
                MessageBox.Show(this, "Select one or more game rows in the main Build Manager window first.", "Shader Recovery", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            action();
        };
        parent.Children.Add(button);

        if (requiresSelection)
            _operationControls.Add(button);

        return button;
    }
    private static bool IsShaderLine(string line)
    {
        string text = line.ToLowerInvariant();
        return text.Contains("shader") || text.Contains("effect") || text.Contains("hlsl") ||
               text.Contains("fxbin") || text.Contains("fxc") || text.Contains("xnb") ||
               text.Contains("decompil") || text.Contains("[xbox]") || text.Contains("[cache]") ||
               text.Contains("[warning]") || text.Contains("[error]");
    }
    private static (Brush brush, bool bold) GetLogStyle(string line)
    {
        var s = line.TrimStart().ToLowerInvariant();
        if (s.Contains("error") || s.Contains("failed") || s.Contains("exception")) return (Brush("#FF707A"), true);
        if (s.Contains("warning") || s.Contains("unsupported") || s.Contains("unmatched")) return (Brush("#F3C66A"), false);
        if (s.Contains("success") || s.Contains("compiled") || s.Contains("repaired") || s.Contains("deployed")) return (Brush("#43D9B0"), true);
        if (s.Contains("cache") || s.Contains("skipped")) return (Brush("#A6ADBA"), false);
        if (s.Contains("decompil") || s.Contains("hlsl") || s.Contains("recover")) return (Brush("#C9A7FF"), false);
        if (s.Contains("scan") || s.Contains("[xbox]") || s.Contains("extract")) return (Brush("#58B9FF"), false);
        if (s.StartsWith("===")) return (Brush("#6BC7FF"), true);
        return (Brush("#D6DEE9"), false);
    }
    public void AppendLog(string line)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(() => AppendLog(line))); return; }
        line = _reports.Capture(line);
        if (string.IsNullOrWhiteSpace(line)) return;
        _rawLog.AppendLine(line);
        if (_shaderOnly.IsChecked == true && !IsShaderLine(line)) return;
        AppendVisual(line);
    }
    private void AppendVisual(string line)
    {
        var (color, bold) = GetLogStyle(line);
        var run = new Run(line) { Foreground = color, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        _output.Document.Blocks.Add(new Paragraph(run) { Margin = new Thickness(0), LineHeight = 17 });
        if (++_lineCount > 8000)
        {
            for (int i = 0; i < 500 && _output.Document.Blocks.FirstBlock != null; i++)
                _output.Document.Blocks.Remove(_output.Document.Blocks.FirstBlock);
            _lineCount -= 500;
        }
        _output.ScrollToEnd();
    }
    private void RebuildLog()
    {
        _output.Document.Blocks.Clear(); _lineCount = 0;
        foreach (string line in _rawLog.ToString().Split('\n'))
            if (line.Length > 0 && (_shaderOnly.IsChecked != true || IsShaderLine(line))) AppendVisual(line.TrimEnd('\r'));
    }
    private void SaveLog()
    {
        var dialog = new SaveFileDialog { Filter = "Log files (*.log)|*.log|Text files (*.txt)|*.txt", FileName = "shader-recovery.log" };
        if (dialog.ShowDialog(this) == true) File.WriteAllText(dialog.FileName, _rawLog.ToString(), new UTF8Encoding(false));
    }
}
