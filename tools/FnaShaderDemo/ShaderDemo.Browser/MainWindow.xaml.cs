using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Windows.Media;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Data;
using System.Media;
using System.Threading;
using System.Windows.Controls.Primitives;

namespace ShaderDemo.Browser;
public partial class MainWindow : Window
{
    private sealed record ShaderFile(string Path, string Display)
    {
        public string Name => System.IO.Path.GetFileName(Path);
        public string Source => Display.StartsWith("[Games]", StringComparison.OrdinalIgnoreCase) ? "Games" :
            Display.StartsWith("[HLSL Tests]", StringComparison.OrdinalIgnoreCase) ? "HLSL Tests" : "Demo";
    }
    private sealed class ShaderSettings
    {
        public string TestShadersPath { get; set; } = @"C:\source\Indie-Games-Core\external\HlslDecompiler\HlslDecompiler.Tests";
        public string DemoPath { get; set; } = @"C:\source\Indie-Games-Core\tools\FnaShaderDemo";
        public string ArchivePath { get; set; } = @"D:\indie-game-archive";
        public string FxcPath { get; set; } = "";
        public bool PlayLoadingMusic { get; set; } = true;
        public string CompiledOutputMode { get; set; } = "Alongside Source";
        public string CustomCompiledOutputPath { get; set; } = "";
    }
    private static readonly string SettingsPath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FnaShaderDemo", "settings.json");
    private ShaderSettings settings = new();
    private string? lastCompiledPath;
    private SoundPlayer? loadingPlayer;
    private CancellationTokenSource? scanCancellation;
    private bool isScanning;
    private readonly System.Windows.Threading.DispatcherTimer filterTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private sealed record ScanUpdate(int Count, string Folder);
    private sealed record ScanResult(List<ShaderFile> Files, List<string> Errors, int Roots);

    private readonly List<ShaderFile> all = new();
    private static readonly string[] Extensions = { ".fx", ".fxb", ".fxbin", ".hlsl", ".asm", ".fxc", ".bin" };
    public MainWindow()
    {
        InitializeComponent();
        filterTimer.Tick += (_, _) => { filterTimer.Stop(); ApplyFilter(); };
        LoadSettings();

        Summary.Text = "Choose a shader to begin";
        Explanation.Text = "Scan a folder to discover shader examples. Select an entry to see its purpose, compatibility expectations, and source. Use the Build / diagnostics tab for errors and compiler output.";
        Advice.Text = "Start with a complete Direct3D 9 .fx effect or the 21 Ball Snooker Blur.fxb. Xbox-specific and newer shader models require different backends.";
        Log("Ready. No game or shader files have been changed.");
        Loaded += async (_, _) =>
        {
            var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
            if (args.Any(a => a.Equals("--roundline-lab", StringComparison.OrdinalIgnoreCase)))
            {
                Dispatcher.BeginInvoke(new Action(ShowRoundLineDemo),
                    System.Windows.Threading.DispatcherPriority.Background);
                return;
            }
            if (args.Any(a => a.Equals("--roundline-playground", StringComparison.OrdinalIgnoreCase)))
            {
                Dispatcher.BeginInvoke(new Action(ShowRoundLinePlayground),
                    System.Windows.Threading.DispatcherPriority.Background);
                return;
            }
            await ScanAsync();
        };
        Closing += (_, _) => { scanCancellation?.Cancel(); StopLoadingMusic(); };
    }
    private ShaderFile? Selected => FilesList.SelectedItem as ShaderFile;
    private void Log(string message) { LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}"); LogBox.ScrollToEnd(); }
    private async void Scan_Click(object sender, RoutedEventArgs e) => await ScanAsync();
    private IEnumerable<string> ScanRoots()
    {
        yield return settings.TestShadersPath;
        yield return settings.DemoPath;
        yield return settings.ArchivePath;
    }
    private void LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
                settings = JsonSerializer.Deserialize<ShaderSettings>(File.ReadAllText(SettingsPath)) ?? new ShaderSettings();
        }
        catch (Exception ex) { Log("Settings could not be loaded: " + ex.Message); }
    }
    private void SaveSettings()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
    }
    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleMaximise(); return; }
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
    private void TitleMinimise_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void TitleMaximise_Click(object sender, RoutedEventArgs e) => ToggleMaximise();
    private void ToggleMaximise()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        TitleMaximiseButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
    }
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        // Reuse the main window's tested styles rather than creating another
        // ComboBox template (which previously caused startup problems).
        var dialog = new Window
        {
            Title = "FNA Shader Laboratory — Settings", Owner = this,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.CanResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 780, Height = 650, MinWidth = 590, MinHeight = 480,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
            Foreground = Brushes.White, FontFamily = new FontFamily("Segoe UI")
        };
        foreach (var controlType in new[] { typeof(Button), typeof(TextBox), typeof(ScrollViewer) })
        {
            if (Resources.Contains(controlType))
                dialog.Resources[controlType] = Resources[controlType];
        }

        // WindowChrome keeps native resizing while using the custom dark title bar.
        System.Windows.Shell.WindowChrome.SetWindowChrome(dialog, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0, ResizeBorderThickness = new Thickness(6),
            CornerRadius = new CornerRadius(8), GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });

        // Scoped dark scrollbar template; only the Settings dialog is affected.
        var scrollbarStyle = (Style)System.Windows.Markup.XamlReader.Parse(@"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='{x:Type ScrollBar}' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Setter Property='Width' Value='10'/>
  <Setter Property='Background' Value='#172438'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='{x:Type ScrollBar}'>
        <Grid Background='{TemplateBinding Background}'>
          <Track x:Name='PART_Track' IsDirectionReversed='True' Focusable='False'>
            <Track.DecreaseRepeatButton><RepeatButton Command='ScrollBar.PageUpCommand' Opacity='0' Focusable='False'/></Track.DecreaseRepeatButton>
            <Track.Thumb>
              <Thumb>
                <Thumb.Template><ControlTemplate TargetType='Thumb'>
                  <Border x:Name='Grip' Background='#536B8B' CornerRadius='5' Margin='2,1'/>
                  <ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Grip' Property='Background' Value='#76A7E0'/></Trigger></ControlTemplate.Triggers>
                </ControlTemplate></Thumb.Template>
              </Thumb>
            </Track.Thumb>
            <Track.IncreaseRepeatButton><RepeatButton Command='ScrollBar.PageDownCommand' Opacity='0' Focusable='False'/></Track.IncreaseRepeatButton>
          </Track>
        </Grid>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");
        dialog.Resources[typeof(ScrollBar)] = scrollbarStyle;

        var borderColour = new SolidColorBrush(Color.FromRgb(52, 70, 95));
        var muted = new SolidColorBrush(Color.FromRgb(159, 177, 202));
        var headingColour = new SolidColorBrush(Color.FromRgb(191, 219, 254));
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Margin = new Thickness(26, 8, 26, 19) };
        var titleRow = new DockPanel { LastChildFill = true, Height = 34 };
        var closeTitle = new Button { Content = "✕", ToolTip = "Close Settings", Width = 34, Height = 30,
            Padding = new Thickness(0), Margin = new Thickness(0),
            Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, Foreground = Brushes.White };
        closeTitle.Click += (_, _) => dialog.Close();
        DockPanel.SetDock(closeTitle, Dock.Right);
        titleRow.Children.Add(closeTitle);
        var windowCaption = new TextBlock { Text = "FNA Shader Laboratory  /  Settings",
            FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = muted,
            VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(windowCaption);
        titleRow.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is System.Windows.Controls.Primitives.ButtonBase) return;
            if (e.ClickCount == 2) dialog.WindowState = dialog.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            else if (e.LeftButton == MouseButtonState.Pressed) dialog.DragMove();
        };
        header.Children.Add(titleRow);
        header.Children.Add(new TextBlock { Text = "SETTINGS", FontSize = 11, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250)) });
        header.Children.Add(new TextBlock { Text = "Shader Laboratory", FontSize = 25,
            FontWeight = FontWeights.Bold, Margin = new Thickness(0, 5, 0, 3) });
        header.Children.Add(new TextBlock { Text = "Configure discovery, compilation and the loading experience.",
            Foreground = muted, TextWrapping = TextWrapping.Wrap });
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.Handled || e.OriginalSource is System.Windows.Controls.Primitives.ButtonBase) return;
            if (e.LeftButton == MouseButtonState.Pressed) dialog.DragMove();
        };
        var headerBorder = new Border { Background = new SolidColorBrush(Color.FromRgb(25, 40, 61)),
            BorderBrush = borderColour, BorderThickness = new Thickness(0, 0, 0, 1), Child = header };
        Grid.SetRow(headerBorder, 0);
        root.Children.Add(headerBorder);

        var panel = new StackPanel { Margin = new Thickness(25, 18, 25, 24) };
        var fields = new List<TextBox>();
        void Section(string title, string description)
        {
            panel.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White, Margin = new Thickness(0, 13, 0, 3) });
            panel.Children.Add(new TextBlock { Text = description, Foreground = muted,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 9) });
        }
        void AddField(string label, string value)
        {
            panel.Children.Add(new TextBlock { Text = label, Foreground = headingColour,
                Margin = new Thickness(0, 9, 0, 5), FontWeight = FontWeights.SemiBold });
            var box = new TextBox { Text = value, Padding = new Thickness(11, 9, 11, 9),
                Background = new SolidColorBrush(Color.FromRgb(24, 34, 52)),
                Foreground = Brushes.White, BorderBrush = borderColour, FontSize = 13 };
            panel.Children.Add(box);
            fields.Add(box);
        }
        Section("Shader Discovery", "These folders are scanned automatically when Shader Laboratory opens.");
        AddField("HLSL Test Shaders Folder", settings.TestShadersPath);
        AddField("Shader Laboratory Folder", settings.DemoPath);
        AddField("Game Archive Folder", settings.ArchivePath);
        Section("Compiler and Output", "Keep original shaders untouched; compiled effects are written to the selected destination.");
        AddField("FXC Compiler (blank = automatic detection)", settings.FxcPath);
        panel.Children.Add(new TextBlock { Text = "Compiled Shader Output", Foreground = headingColour,
            Margin = new Thickness(0, 10, 0, 5), FontWeight = FontWeights.SemiBold });
        var outputMode = new ComboBox { Height = 36, Padding = new Thickness(9, 5, 9, 5),
            Background = new SolidColorBrush(Color.FromRgb(24, 34, 52)),
            Foreground = Brushes.White, BorderBrush = borderColour };
        if (TryFindResource("DarkSourceFilter") is Style darkDropdown)
            outputMode.Style = darkDropdown;
        foreach (var mode in new[] { "Alongside Source", "Central Output Folder", "Custom Folder" })
            outputMode.Items.Add(new ComboBoxItem { Content = mode });
        outputMode.SelectedIndex = Array.IndexOf(new[] { "Alongside Source", "Central Output Folder", "Custom Folder" }, settings.CompiledOutputMode);
        if (outputMode.SelectedIndex < 0) outputMode.SelectedIndex = 0;
        panel.Children.Add(outputMode);
        var customOutput = new TextBox { Text = settings.CustomCompiledOutputPath,
            Padding = new Thickness(11, 9, 11, 9), Margin = new Thickness(0, 9, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(24, 34, 52)),
            Foreground = Brushes.White, BorderBrush = borderColour,
            ToolTip = "Full directory path for compiled .fxb files" };
        customOutput.Visibility = outputMode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        outputMode.SelectionChanged += (_, _) =>
            customOutput.Visibility = outputMode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        panel.Children.Add(customOutput);
        Section("Loading Experience", "Control the optional music played during shader discovery.");
        var musicToggle = new CheckBox { Content = "Play Original Lift Music While Scanning",
            IsChecked = settings.PlayLoadingMusic, Foreground = Brushes.White,
            Margin = new Thickness(0, 6, 0, 8), FontSize = 13 };
        panel.Children.Add(musicToggle);

        var scroller = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroller, 1);
        root.Children.Add(scroller);

        var footer = new DockPanel { Margin = new Thickness(24, 15, 24, 15), LastChildFill = false };
        var hint = new TextBlock { Text = "Saved locally • settings.json", Foreground = muted,
            VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        DockPanel.SetDock(hint, Dock.Left);
        footer.Children.Add(hint);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", MinWidth = 105,
            Padding = new Thickness(18, 10, 18, 10), Margin = new Thickness(0, 0, 10, 0) };
        cancel.Click += (_, _) => dialog.Close();
        var save = new Button { Content = "Save Settings", MinWidth = 140,
            Padding = new Thickness(18, 10, 18, 10),
            Background = new SolidColorBrush(Color.FromRgb(37, 99, 175)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(77, 147, 224)) };
        save.Click += (_, _) =>
        {
            try
            {
                settings.TestShadersPath = fields[0].Text.Trim();
                settings.DemoPath = fields[1].Text.Trim();
                settings.ArchivePath = fields[2].Text.Trim();
                settings.FxcPath = fields[3].Text.Trim();
                var chosenMode = (outputMode.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Alongside Source";
                var chosenPath = customOutput.Text.Trim();
                if (chosenMode == "Custom Folder" && (string.IsNullOrWhiteSpace(chosenPath) || !System.IO.Path.IsPathFullyQualified(chosenPath)))
                    throw new ArgumentException("Enter a fully qualified custom output folder path.");
                settings.CompiledOutputMode = chosenMode;
                settings.CustomCompiledOutputPath = chosenPath;
                settings.PlayLoadingMusic = musicToggle.IsChecked == true;
                SaveSettings();
                dialog.Close();
                _ = ScanAsync();
                Log("Settings saved to " + SettingsPath);
            }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "Could Not Save Settings", MessageBoxButton.OK, MessageBoxImage.Error); }
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        var footerBorder = new Border { Background = new SolidColorBrush(Color.FromRgb(25, 40, 61)),
            BorderBrush = borderColour, BorderThickness = new Thickness(0, 1, 0, 0), Child = footer };
        Grid.SetRow(footerBorder, 2);
        root.Children.Add(footerBorder);
        dialog.Content = root;
        dialog.ShowDialog();
    }
    private void StartLoadingMusic()
    {
        StopLoadingMusic();
        if (!settings.PlayLoadingMusic) return;
        try
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "LiftLoop.wav");
            if (!File.Exists(path)) { Log("Optional lift music file not found: " + path); return; }
            loadingPlayer = new SoundPlayer(path);
            loadingPlayer.Load();
            loadingPlayer.PlayLooping();
        }
        catch (Exception ex) { Log("Lift music unavailable: " + ex.Message); }
    }
    private void StopLoadingMusic()
    {
        try { loadingPlayer?.Stop(); loadingPlayer?.Dispose(); }
        catch { /* Audio must never prevent scanning or shutdown. */ }
        finally { loadingPlayer = null; }
    }
    private void MuteLoading_Click(object sender, RoutedEventArgs e)
    {
        settings.PlayLoadingMusic = false;
        StopLoadingMusic();
        MuteLoadingButton.Content = "Music Muted";
        try { SaveSettings(); } catch (Exception ex) { Log("Could not save mute preference: " + ex.Message); }
    }
    private async Task ScanAsync()
    {
        if (isScanning) return;
        isScanning = true;
        scanCancellation = new CancellationTokenSource();
        var token = scanCancellation.Token;
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingCount.Text = "0 Shaders Discovered";
        LoadingFolder.Text = "Preparing shader folders...";
        MuteLoadingButton.Content = settings.PlayLoadingMusic ? "Mute Music" : "Music Off";
        StartLoadingMusic();
        // Yield a rendered frame before starting filesystem work.
        await Task.Yield();
        var roots = ScanRoots().Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var progress = new Progress<ScanUpdate>(u =>
        {
            LoadingCount.Text = $"{u.Count:N0} Shaders Discovered";
            LoadingFolder.Text = u.Folder;
        });
        try
        {
            var result = await Task.Run(() => ScanFiles(roots, settings.ArchivePath, progress, token), token);
            if (token.IsCancellationRequested) return;
            all.Clear();
            all.AddRange(result.Files);
            LoadingFolder.Text = "Preparing shader list and layout...";
            ApplyFilter();
            ScanStatus.Text = $"Automatically scanned {result.Roots} location(s) • {all.Count:N0} shader files";
            Log(ScanStatus.Text);
            foreach (var error in result.Errors.Take(20)) Log("Scan warning: " + error);
            if (result.Roots == 0) Log("No configured shader locations were found. Open Settings to update paths.");
            // Keep the overlay and music active until the populated list has
            // completed a WPF layout/render cycle. Closing it immediately after
            // ApplyFilter() exposes an unrendered main window for a moment.
            LoadingFolder.Text = "Finishing layout...";
            await Dispatcher.InvokeAsync(() =>
            {
                // Avoid forcing a full synchronous layout of the grouped shader list.
                // WPF will render visible virtualized rows on its normal layout pass.
            }, System.Windows.Threading.DispatcherPriority.Loaded);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            // Allow the compositor to present the first frame before handoff.
            await Task.Delay(120, token);
        }
        catch (OperationCanceledException) { Log("Shader scan cancelled."); }
        catch (Exception ex) { Log("Shader scan failed: " + ex.Message); }
        finally
        {
            StopLoadingMusic();
            LoadingOverlay.Visibility = Visibility.Collapsed;
            isScanning = false;
            scanCancellation?.Dispose();
            scanCancellation = null;
        }
    }
    private static ScanResult ScanFiles(string[] roots, string archiveRoot, IProgress<ScanUpdate> progress, CancellationToken token)
    {
        var found = new List<ShaderFile>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int lastReported = 0;
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            IEnumerable<string> folders;
            if (root.Equals(archiveRoot, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    folders = Directory.EnumerateDirectories(root).SelectMany(game =>
                        new[] { System.IO.Path.Combine(game, "ShaderRecovery"), System.IO.Path.Combine(game, "obj", "KnownShaderRepair") })
                        .Where(Directory.Exists).ToArray();
                }
                catch (Exception ex) { errors.Add(root + ": " + ex.Message); continue; }
            }
            else folders = new[] { root };
            foreach (var folder in folders)
            {
                token.ThrowIfCancellationRequested();
                progress.Report(new ScanUpdate(found.Count, folder));
                try
                {
                    foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Extensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) continue;
                        if (!seen.Add(path)) continue;
                        var label = root.Equals(archiveRoot, StringComparison.OrdinalIgnoreCase) ? "Games" :
                            root.Contains("HlslDecompiler", StringComparison.OrdinalIgnoreCase) ? "HLSL Tests" : "Demo";
                        found.Add(new ShaderFile(path, $"[{label}] {System.IO.Path.GetRelativePath(root, path)}"));
                        if (found.Count - lastReported >= 100)
                        {
                            lastReported = found.Count;
                            progress.Report(new ScanUpdate(found.Count, folder));
                        }
                    }
                }
                catch (Exception ex) { errors.Add(folder + ": " + ex.Message); }
            }
        }
        found.Sort((a,b) => string.Compare(a.Name,b.Name,StringComparison.OrdinalIgnoreCase));
        return new ScanResult(found, errors, roots.Length);
    }
    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        filterTimer.Stop();
        filterTimer.Start();
    }
    private void SourceFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SearchBox != null && FilesList != null)
        {
            filterTimer.Stop();
            ApplyFilter();
        }
    }
    private void ApplyFilter()
    {
        var query = SearchBox.Text.Trim();
        var source = (SourceFilter?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All Sources";
        var filtered = all.Where(x =>
            (source == "All Sources" || x.Source == source) &&
            (x.Display.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             x.Name.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();

        // Use a fresh view so grouping never accumulates across searches.
        var view = new ListCollectionView(filtered);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ShaderFile.Source)));
        FilesList.ItemsSource = view;
    }
    private void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selectedPath = Selected?.Path;
        if (FindName("CompileButton") is Button compileButton)
            compileButton.IsEnabled = selectedPath?.EndsWith(".fx", StringComparison.OrdinalIgnoreCase) == true;
        if (FindName("PreviewButton") is Button previewButton)
            previewButton.IsEnabled = selectedPath?.EndsWith(".fxb", StringComparison.OrdinalIgnoreCase) == true;
        if (Selected is not { } file) return;
        try
        {
            var ext = System.IO.Path.GetExtension(file.Path).ToLowerInvariant();
            var bytes = File.ReadAllBytes(file.Path);
            bool isText = new[] { ".fx", ".hlsl", ".asm" }.Contains(ext);
            string source = isText ? File.ReadAllText(file.Path) : "";
            SourceBox.Text = isText ? source : "Binary file. Use the diagnostics tab and a compatible decompiler to inspect its instructions.\n\nFirst bytes: " + BitConverter.ToString(bytes.Take(32).ToArray());
            bool effect = Regex.IsMatch(source, @"\btechnique(?:\d+)?\s+\w+", RegexOptions.IgnoreCase);
            bool pixel = Regex.IsMatch(source, @"\b(ps_[1-5]_[0-9]|xps_[0-9]_[0-9]|SV_Target|COLOR0)\b", RegexOptions.IgnoreCase) || file.Display.Contains("ps_", StringComparison.OrdinalIgnoreCase);
            bool vertex = Regex.IsMatch(source, @"\b(vs_[1-5]_[0-9]|xvs_[0-9]_[0-9]|SV_Position|POSITION0)\b", RegexOptions.IgnoreCase) || file.Display.Contains("vs_", StringComparison.OrdinalIgnoreCase);
            bool xbox = Regex.IsMatch(file.Display, @"\bx(?:ps|vs)_", RegexOptions.IgnoreCase) || Regex.IsMatch(source, @"\bx(?:ps|vs)_", RegexOptions.IgnoreCase);
            bool validFx = bytes.Length >= 4 && BitConverter.ToUInt32(bytes, 0) == 0xFEFF0901;
            Summary.Text = System.IO.Path.GetFileName(file.Path);
            Explanation.Text = $"Location\n{file.Path}\n\nSize\n{bytes.Length:N0} bytes\n\nFormat\n{ext} — " + (isText ? "readable shader source or assembly" : "binary shader fixture") + "\n\n" +
                (ext == ".fx" ? (effect ? "This appears to contain an Effects Framework technique. It may be directly compilable with FXC if its profile and dependencies are supported." : "This .fx does not appear to declare a technique. It is likely a standalone shader fixture; compiling it as an FNA effect requires an appropriate technique/pass wrapper and correct entry point.") : ext == ".fxb" ? (validFx ? "Recognized Direct3D 9 effect header (0xFEFF0901). This is a candidate for an FNA runtime load test." : "This file does not have the expected FXB header. It may use another format or be invalid.") : "This file is useful for inspecting or comparing shader code, but it is not automatically a loadable FNA effect.") +
                $"\n\nIndicators\nTechnique declared: {effect}\nPixel shader indicators: {pixel}\nVertex shader indicators: {vertex}\nXbox-specific indicators: {xbox}\nDX9 FXB signature: {validFx}";
            Advice.Text = xbox ? "Xbox-specific profiles are not desktop HLSL profiles. Do not feed this file directly into FXC and assume it will render. A translation or compatible backend is required." :
                ext == ".fx" && !effect ? "Standalone shader: inspect its entry point, parameters, semantics, and target profile. A wrapper can be generated later, but not every fixture has enough information to create one safely." :
                ext == ".fx" ? "Use Compile selected .fx. This compiles a copy to the output folder, preserving the original. Then select the resulting .fxb for a runtime test." :
                ext == ".fxb" && validFx ? "Use Preview selected binary. The FNA preview runner creates a graphics device, attempts to load the effect, and displays a textured quad. A load failure does not mean the binary is corrupt." :
                "Use this file as a reference or test fixture. Check its source and profile before attempting runtime rendering.";
        }
        catch (Exception ex) { Log("Inspection failed: " + ex.Message); }
    }
    private string? FindFxc()
    {
        if (!string.IsNullOrWhiteSpace(settings.FxcPath)) return File.Exists(settings.FxcPath) ? settings.FxcPath : null;
        var kit = @"C:\Program Files (x86)\Windows Kits\10\bin";
        if (!Directory.Exists(kit)) return null;
        return Directory.EnumerateFiles(kit, "fxc.exe", SearchOption.AllDirectories).FirstOrDefault(p => p.Contains("\\x64\\", StringComparison.OrdinalIgnoreCase));
    }
    private void ShowCompileMessage(string message, bool alert = false)
    {
        Log(message);
        DiagnosticsTab.IsSelected = true;
        if (alert) MessageBox.Show(this, message, "Shader compilation", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private async void Compile_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } file)
        {
            ShowCompileMessage("No shader selected. Select a .fx source in the left-hand list, then click Compile.", true);
            return;
        }
        if (!file.Path.EndsWith(".fx", StringComparison.OrdinalIgnoreCase))
        {
            ShowCompileMessage($"Cannot compile {System.IO.Path.GetExtension(file.Path)} directly as an FX effect: {file.Path}\nSelect a .fx source file. Assembly, compiled fixtures and standalone HLSL require separate handling.", true);
            return;
        }
        var source = await File.ReadAllTextAsync(file.Path);
        if (!Regex.IsMatch(source, @"\btechnique(?:\d+)?\s+\w+", RegexOptions.IgnoreCase))
        {
            ShowCompileMessage($"This file is a standalone shader fixture without a technique/pass: {file.Path}\nThe current compiler cannot turn it into an FNA effect automatically. A matching wrapper and shader profile are needed.", true);
            return;
        }
        var fxc = FindFxc();
        if (fxc == null)
        {
            ShowCompileMessage(@"FXC not found under Windows Kits. Expected a path such as C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\fxc.exe", true);
            return;
        }
        string outputDir;
        try
        {
            outputDir = settings.CompiledOutputMode switch
            {
                "Custom Folder" => settings.CustomCompiledOutputPath,
                "Central Output Folder" => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FnaShaderDemo", "compiled"),
                _ => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file.Path)!, "compiled")
            };
            if (string.IsNullOrWhiteSpace(outputDir) || !System.IO.Path.IsPathFullyQualified(outputDir))
                throw new ArgumentException("The compiled shader output directory is not a valid absolute path.");
            Directory.CreateDirectory(outputDir);
        }
        catch (Exception ex) { ShowCompileMessage("Output directory error: " + ex.Message, true); return; }
        var stem = System.IO.Path.GetFileNameWithoutExtension(file.Path);
        var suffix = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(file.Path))).Substring(0, 10);
        var outputName = settings.CompiledOutputMode == "Alongside Source" ? stem + ".fxb" : stem + "-" + suffix + ".fxb";
        var output = System.IO.Path.Combine(outputDir, outputName);
        try
        {
            if (File.Exists(output)) File.Delete(output); // never report a stale output as a successful build
            ShowCompileMessage("Compiling: " + file.Path + "\nCompiler: " + fxc + "\nOutput: " + output);
            var code = await Run(fxc, $"/nologo /T fx_2_0 /Fo \"{output}\" \"{file.Path}\"");
            if (code == 0 && File.Exists(output))
            {
                lastCompiledPath = output;
                ShowCompileMessage($"SUCCESS: {output} ({new FileInfo(output).Length:N0} bytes).\nSelect Preview last compiled to test runtime loading. Successful compilation alone does not prove FNA compatibility.", true);
            }
            else ShowCompileMessage($"Compilation failed (exit code {code}). Check the compiler output above. The original source was not changed.", true);
        }
        catch (Exception ex) { ShowCompileMessage("Compilation error: " + ex.Message, true); }
    }
    private async void PreviewLast_Click(object sender, RoutedEventArgs e)
    {
        if (lastCompiledPath == null || !File.Exists(lastCompiledPath))
        {
            ShowCompileMessage("No successfully compiled effect yet. Compile a complete .fx effect first.", true);
            return;
        }
        await PreviewFile(lastCompiledPath);
    }
    private string? FindPreviewRunner()
    {
        // Resolve relative to the installed Browser executable, not the current directory.
        var browserRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var previewRoot = System.IO.Path.Combine(browserRoot, "ShaderDemo.Preview");
        var bin = System.IO.Path.Combine(previewRoot, "bin");
        if (!Directory.Exists(bin)) return null;
        try
        {
            var candidates = Directory.EnumerateFiles(bin, "ShaderDemo.Preview.exe", SearchOption.AllDirectories)
                .Where(p => p.Contains("net8.0-windows", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.Contains("\\Debug\\", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p => p.Contains("\\x64\\", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p => File.GetLastWriteTimeUtc(p))
                .ToList();
            return candidates.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Log("Preview runner discovery failed: " + ex.Message);
            return null;
        }
    }
    private async Task PreviewFile(string path)
    {
        if (!File.Exists(path))
        {
            ShowCompileMessage("Shader file not found: " + path, true);
            return;
        }
        var runner = FindPreviewRunner();
        if (runner == null)
        {
            var project = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ShaderDemo.Preview", "ShaderDemo.Preview.csproj"));
            ShowCompileMessage("FNA preview runner not found in Debug/Release (including x64 paths).\nBuild it with:\ndotnet build \"" + project + "\" -c Debug -p:Platform=x64\n\nIf that fails, check the build diagnostics and FNA.Core project reference.", true);
            return;
        }
        ShowCompileMessage("Attempting FNA runtime preview: " + path + "\nRunner: " + runner);
        await Run(runner, "\"" + path + "\"");
    }
    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } file || !file.Path.EndsWith(".fxb", StringComparison.OrdinalIgnoreCase))
        {
            ShowCompileMessage("Select a compiled .fxb effect, or use Preview last compiled after a successful compilation.", true);
            return;
        }
        await PreviewFile(file.Path);
    }
    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } file) return;
        try { Process.Start(new ProcessStartInfo { FileName = file.Path, UseShellExecute = true }); } catch (Exception ex) { Log("Open failed: " + ex.Message); }
    }
    private async Task<int> Run(string exe, string arguments)
    {
        try
        {
            var info = new ProcessStartInfo(exe, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = new Process { StartInfo = info };
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Log("Command: " + exe + " " + arguments);
            Log(await stdout); Log(await stderr);
            Log("Exit code: " + process.ExitCode);
            return process.ExitCode;
        }
        catch (Exception ex) { Log("Launch failed: " + ex); return -1; }
    }

    private async void LaunchDemo_Click(object sender, RoutedEventArgs e)
    {
        int choice = DemosDropdown.SelectedIndex;
        if (choice == 1) { ShowRoundLineDemo(); return; }
        if (choice == 2) { ShowRoundLineInspector(); return; }
        if (choice == 5) { ShowRoundLinePlayground(); return; }
        if (choice == 3 || choice == 4)
        {
            var selected = Selected?.Path;
            if (string.IsNullOrWhiteSpace(selected) || !selected.EndsWith(".fxb", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "Select a compiled .fxb shader in the shader list first. The existing 3D preview will classify it before allowing recovered shader execution.", "Choose a shader");
                return;
            }
            if (System.IO.Path.GetFileName(selected).Equals("RoundLine.fxb", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "RoundLine is blocked in the 3D preview because it previously caused an AMD driver timeout. Use the safe RoundLine 2D demo.", "Blocked shader");
                return;
            }
            await PreviewFile(selected);
            return;
        }
        MessageBox.Show(this, "Select a demo from the dropdown.", "Demos");
    }

    private void ShowRoundLineInspector()
    {
        var info = "Original Maximinus.RoundLineManager:\n\n" +
            "60 vertices and 28 triangles per line; up to 200 instances.\n" +
            "Vertex stride: 32 bytes. POSITION float3 at 0; NORMAL float2 at 12; " +
            "TEXCOORD0 float2 at 20; TEXCOORD1 float at 28.\n\n" +
            "instanceData per line = [P0.X, P0.Y, Rho, Theta].\n" +
            "Rho = length(P1-P0); Theta = atan2(P1.Y-P0.Y, P1.X-P0.X).\n\n" +
            "Parameters: viewProj, instanceData, time, lineRadius, lineColor, blurThreshold.\n" +
            "The original renderer draws TriangleList with a dedicated vertex layout.\n\n" +
            "Recovered RoundLine.fxb execution remains disabled because it caused an AMD driver timeout. " +
            "This inspector does not execute any shader.";
        MessageBox.Show(this, info, "RoundLine Inspector", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ShowRoundLineDemo()
    {
        // WPF reference mode only. Never loads or executes RoundLine.fxb.
        var dialog = new Window
        {
            Title = "RoundLine 2D — Parameter Laboratory", Owner = this,
            Width = 1100, Height = 760, MinWidth = 800, MinHeight = 530,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
            Foreground = Brushes.White, FontFamily = new FontFamily("Segoe UI")
        };
        var root = new DockPanel { Margin = new Thickness(18) };
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        heading.Children.Add(new TextBlock { Text = "RoundLine — Parameter Laboratory", FontSize = 24, FontWeight = FontWeights.Bold });
        heading.Children.Add(new TextBlock { Text = "Safe WPF reference renderer • Drag endpoints • Native FXB execution disabled", Foreground = Brushes.LightGray });
        DockPanel.SetDock(heading, Dock.Top);
        root.Children.Add(heading);
        var status = new TextBlock { Text = "Reference mode: time, lineRadius, lineColor and instanceData are active. blurThreshold and techniques are informational only.",
            Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(status, Dock.Bottom);
        root.Children.Add(status);
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(315) });
        root.Children.Add(body);
        var canvas = new Canvas { Background = new SolidColorBrush(Color.FromRgb(25, 43, 59)), ClipToBounds = true, Margin = new Thickness(0, 0, 12, 0) };
        Grid.SetColumn(canvas, 0); body.Children.Add(canvas);
        var sidebar = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(sidebar, 1); body.Children.Add(sidebar);
        var panel = new StackPanel { Margin = new Thickness(10, 0, 10, 10) };
        sidebar.Content = panel;
        var muted = new SolidColorBrush(Color.FromRgb(159, 177, 202));
        var accent = new SolidColorBrush(Color.FromRgb(147, 197, 253));
        void Label(string value, bool inactive = false) => panel.Children.Add(new TextBlock
        {
            Text = value, Foreground = inactive ? muted : accent, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 13, 0, 5)
        });
        Slider AddSlider(string name, double min, double max, double initial, string suffix, Action<double>? changed = null)
        {
            Label(name);
            var row = new DockPanel();
            var number = new TextBlock { Width = 72, TextAlignment = TextAlignment.Right, Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(number, Dock.Right);
            row.Children.Add(number);
            var slider = new Slider { Minimum = min, Maximum = max, Value = initial, TickFrequency = (max - min) / 20,
                IsSnapToTickEnabled = false, Margin = new Thickness(0, 0, 10, 0) };
            row.Children.Add(slider);
            slider.ValueChanged += (_, _) => { number.Text = slider.Value.ToString("F2") + suffix; changed?.Invoke(slider.Value); };
            number.Text = initial.ToString("F2") + suffix;
            panel.Children.Add(row);
            return slider;
        }
        var start = new System.Windows.Point(150, 200);
        var end = new System.Windows.Point(540, 290);
        double phase = 0, elapsed = 0;
        bool draggingStart = false, draggingEnd = false;
        var lineBrush = new SolidColorBrush(Color.FromRgb(0, 216, 220));
        var radius = AddSlider("lineRadius", 1, 50, 17.8, " px");
        var speed = AddSlider("time — animation speed", 0, 3, 1, "×");
        var animate = new CheckBox { Content = "Animate aiming guide", IsChecked = true, Foreground = Brushes.White,
            Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(animate);
        Label("lineColor");
        var colors = new WrapPanel();
        foreach (var (name, color) in new[] {
            ("Cyan", Color.FromRgb(0, 216, 220)), ("Gold", Color.FromRgb(230, 184, 0)),
            ("Purple", Color.FromRgb(167, 139, 250)), ("White", Colors.White), ("Coral", Color.FromRgb(251, 113, 133)) })
        {
            var button = new Button { Content = name, Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(0, 0, 5, 5), Foreground = Brushes.White,
                Background = new SolidColorBrush(Color.FromRgb(38, 52, 73)), BorderBrush = new SolidColorBrush(color) };
            button.Tag = color; // Attach the click handler after all Render() dependencies are initialized.
            colors.Children.Add(button);
        }
        panel.Children.Add(colors);
        var opacity = AddSlider("lineColor alpha", 0.1, 1, 0.9, "");
        Label("instanceData — endpoints");
        var coordinates = new TextBlock { Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"), FontSize = 12 };
        panel.Children.Add(coordinates);
        // Avoid capturing opacity/coordinates before their definite assignment.
        foreach (Button colorButton in colors.Children)
        {
            colorButton.Click += (_, _) =>
            {
                if (colorButton.Tag is Color selectedColor)
                {
                    lineBrush = new SolidColorBrush(selectedColor);
                    Render();
                }
            };
        }
        panel.Children.Add(new TextBlock { Text = "Drag the white endpoints in the preview to update P0, P1, Rho and Theta.",
            Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        var blur = AddSlider("blurThreshold — FXB only", 0, 1, 0.35, "");
        panel.Children.Add(new TextBlock { Text = "Inactive in WPF reference mode; stored for future FNA integration.",
            Foreground = muted, TextWrapping = TextWrapping.Wrap });
        Label("Technique — FXB only", true);
        var technique = new ComboBox { Height = 34, Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromRgb(38, 52, 73)) };
        if (TryFindResource("DarkSourceFilter") is Style darkStyle) technique.Style = darkStyle;
        technique.Items.Add(new ComboBoxItem { Content = "Standard (reference)" });
        technique.SelectedIndex = 0;
        technique.IsEnabled = false;
        panel.Children.Add(technique);
        panel.Children.Add(new TextBlock { Text = "Original shader has six techniques; names and compatibility must be read from the FXB before enabling selection.",
            Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        Label("viewProj", true);
        panel.Children.Add(new TextBlock { Text = "Automatic orthographic canvas coordinates (WPF reference).", Foreground = muted,
            TextWrapping = TextWrapping.Wrap });
        var reset = new Button { Content = "Reset Parameters", Margin = new Thickness(0, 20, 0, 0),
            Padding = new Thickness(12, 9, 12, 9), Background = new SolidColorBrush(Color.FromRgb(37, 99, 175)),
            Foreground = Brushes.White };
        panel.Children.Add(reset);
        void Render()
        {
            if (!canvas.IsLoaded) return;
            canvas.Children.Clear();
            double w = Math.Max(100, canvas.ActualWidth), h = Math.Max(100, canvas.ActualHeight);
            var p0 = new System.Windows.Point(Math.Clamp(start.X, 15, w - 15), Math.Clamp(start.Y, 15, h - 15));
            var p1 = new System.Windows.Point(Math.Clamp(end.X, 15, w - 15), Math.Clamp(end.Y, 15, h - 15));
            var rho = (p1 - p0).Length;
            var theta = Math.Atan2(p1.Y - p0.Y, p1.X - p0.X);
            coordinates.Text = $"P0  ({p0.X:F1}, {p0.Y:F1})\nP1  ({p1.X:F1}, {p1.Y:F1})\nRho {rho:F2}\nTheta {theta:F3} rad\ntime {elapsed:F2} s";
            var border = new System.Windows.Shapes.Rectangle { Width = Math.Max(0, w - 36), Height = Math.Max(0, h - 36),
                Stroke = new SolidColorBrush(Color.FromRgb(55, 90, 105)), StrokeThickness = 2, RadiusX = 16, RadiusY = 16 };
            Canvas.SetLeft(border, 18); Canvas.SetTop(border, 18); canvas.Children.Add(border);
            canvas.Children.Add(new System.Windows.Shapes.Line { X1 = p0.X, Y1 = p0.Y, X2 = p1.X, Y2 = p1.Y,
                Stroke = lineBrush, StrokeThickness = radius.Value * 2, StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round, Opacity = opacity.Value });
            var center = new System.Windows.Point(w / 2, h / 2);
            for (int i = 0; i < 8; i++)
            {
                double a = phase + i * Math.PI / 4;
                var from = new System.Windows.Point(center.X + Math.Cos(a) * 50, center.Y + Math.Sin(a) * 50);
                var to = new System.Windows.Point(center.X + Math.Cos(a) * 115, center.Y + Math.Sin(a) * 115);
                canvas.Children.Add(new System.Windows.Shapes.Line { X1 = from.X, Y1 = from.Y, X2 = to.X, Y2 = to.Y,
                    Stroke = Brushes.Gold, StrokeThickness = Math.Max(2, radius.Value * 0.55),
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Opacity = 0.75 });
            }
            foreach (var p in new[] { p0, p1 })
            {
                var dot = new System.Windows.Shapes.Ellipse { Width = 15, Height = 15, Fill = Brushes.White,
                    Stroke = Brushes.DarkSlateGray, StrokeThickness = 2 };
                Canvas.SetLeft(dot, p.X - 7.5); Canvas.SetTop(dot, p.Y - 7.5); canvas.Children.Add(dot);
            }
        }
        radius.ValueChanged += (_, _) => Render();
        speed.ValueChanged += (_, _) => Render();
        opacity.ValueChanged += (_, _) => Render();
        canvas.MouseLeftButtonDown += (_, e) =>
        {
            var p = e.GetPosition(canvas);
            draggingStart = (p - start).Length <= (p - end).Length;
            draggingEnd = !draggingStart;
            canvas.CaptureMouse();
        };
        canvas.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || (!draggingStart && !draggingEnd)) return;
            var p = e.GetPosition(canvas);
            if (draggingStart) start = p; else end = p;
            Render();
        };
        canvas.MouseLeftButtonUp += (_, _) => { draggingStart = draggingEnd = false; canvas.ReleaseMouseCapture(); };
        canvas.LostMouseCapture += (_, _) => { draggingStart = draggingEnd = false; };
        canvas.SizeChanged += (_, _) => Render();
        reset.Click += (_, _) =>
        {
            start = new System.Windows.Point(150, 200); end = new System.Windows.Point(540, 290);
            radius.Value = 17.8; speed.Value = 1; opacity.Value = 0.9; blur.Value = 0.35;
            animate.IsChecked = true; lineBrush = new SolidColorBrush(Color.FromRgb(0, 216, 220));
            phase = 0; elapsed = 0; Render();
        };
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        timer.Tick += (_, _) =>
        {
            if (animate.IsChecked != true || speed.Value <= 0) return;
            double dt = timer.Interval.TotalSeconds * speed.Value;
            elapsed += dt; phase += dt * 0.75; Render();
        };
        dialog.Loaded += (_, _) => { Render(); timer.Start(); };
        dialog.Closed += (_, _) => timer.Stop();
        dialog.Content = root;
        dialog.Show();
    }

}
