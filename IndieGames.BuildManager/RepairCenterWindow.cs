using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using IndieGames.BuildManager.Services;

namespace IndieGames.BuildManager;

public sealed class RepairCenterWindow : Window
{
    public sealed record RepairTarget(
        string Name, string Folder, string Project, string GameName, bool Recovered, bool InitiallyChecked);
    readonly Dictionary<RepairTarget, CheckBox> _targetChecks = new();
    readonly Expander _targetPicker = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 3, 0, 3) };

    public RepairTarget[] SelectedRepairTargets => _targetChecks
        .Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToArray();

    public void ConfigureRepairTargets(IReadOnlyList<RepairTarget> targets)
    {
        _targetChecks.Clear();
        var groups = new StackPanel();
        foreach (var kind in targets.GroupBy(target => target.Recovered))
        {
            groups.Children.Add(new TextBlock {
                Text = kind.Key ? "Recovered DLL projects · Source repairs" : "Game projects",
                FontWeight = FontWeights.SemiBold, Foreground = Brush(kind.Key ? "#B9ACFF" : "#86E2D1"),
                Margin = new Thickness(4, 4, 4, 2)
            });
            foreach (var target in kind)
            {
                string label = target.Recovered ? $"{target.Name} · {target.GameName}" : target.Name;
                var check = new CheckBox {
                    IsChecked = target.InitiallyChecked, Foreground = Foreground,
                    Margin = new Thickness(8, 1, 2, 1), ToolTip = target.Project,
                    Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }
                };
                System.Windows.Automation.AutomationProperties.SetName(check,
                    (target.Recovered ? "Recovered project: " : "Game project: ") + label);
                _targetChecks.Add(target, check);
                groups.Children.Add(check);
                check.Checked += (_, _) => RefreshTargets();
                check.Unchecked += (_, _) => RefreshTargets();
            }
        }
        _targetPicker.Content = new ScrollViewer {
            Content = groups, MaxHeight = 96,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        _targetPicker.Visibility = Visibility.Visible;
        _targetPicker.IsExpanded = targets.Any(target => target.Recovered);
        RefreshTargets();
    }

    void RefreshTargets()
    {
        var selected = SelectedRepairTargets;
        _targetPicker.Header = $"Repair targets · {selected.Count(target => !target.Recovered)} game, " +
            $"{selected.Count(target => target.Recovered)} recovered";
    }

    sealed record Choice(string Id, string Title, string Description, string Category, bool Sdk = false, bool Recommended = false);
    readonly Dictionary<Choice, CheckBox> _checks = new();
    readonly Dictionary<string, Button> _tabs = new();
    readonly Dictionary<string, int> _detected = new(StringComparer.OrdinalIgnoreCase);
    readonly TextBlock _scanSummary = new();
    readonly StackPanel _repairRows = new();
    readonly TextBox _search = new();
    readonly TextBlock _selection = new();
    readonly Button _preview = new(), _apply = new();
    readonly CheckBox _restore = new() { Content = "Restore Packages", IsChecked = true };
    readonly CheckBox _clean = new() { Content = "Clean Intermediates" };
    readonly CheckBox _rids = new() { Content = "Set Shared Runtime Identifiers", IsChecked = true };
    string _category = "All Repairs";
    static SolidColorBrush Brush(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
    public string[] SourceRepairs => _checks.Where(p => p.Value.IsChecked == true && !p.Key.Sdk).Select(p => p.Key.Id).ToArray();
    public string[] SdkRepairs => _checks.Where(p => p.Value.IsChecked == true && p.Key.Sdk).Select(p => p.Key.Id).ToArray();
    public bool PreviewOnly { get; private set; } = true;
    public bool RestorePackages => _restore.IsChecked == true;
    public bool CleanIntermediates => _clean.IsChecked == true;
    public bool SetRuntimeIdentifiers => _rids.IsChecked == true;

    public RepairCenterWindow(IReadOnlyList<string> games, IReadOnlyList<string>? gameFolders = null, IReadOnlyList<string>? buildErrors = null)
    {
        Title = "Repair Center"; Width = 870; Height = 515; MinWidth = 740; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush("#0B1020"); Foreground = Brush("#E6EDF8");
        FontFamily = new FontFamily("Segoe UI"); FontSize = 13;
        Resources[typeof(Button)] = new Style(typeof(Button)) {
            Setters = { new Setter(Control.PaddingProperty, new Thickness(11, 6, 11, 6)), new Setter(Control.MarginProperty, new Thickness(0, 0, 8, 0)),
                new Setter(Control.ForegroundProperty, Brush("#DCE7F8")), new Setter(Control.BackgroundProperty, Brush("#202C44")),
                new Setter(Control.BorderBrushProperty, Brush("#34445F")), new Setter(Control.CursorProperty, System.Windows.Input.Cursors.Hand) }
        };
        ((Style)Resources[typeof(Button)]).Setters.Add(new Setter(Control.TemplateProperty,
            System.Windows.Markup.XamlReader.Parse("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
              <Border x:Name="Frame" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="6" Padding="{TemplateBinding Padding}">
                <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}" VerticalAlignment="Center" RecognizesAccessKey="True"/>
              </Border>
              <ControlTemplate.Triggers>
                <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Frame" Property="BorderBrush" Value="#7AD8C8"/><Setter TargetName="Frame" Property="Opacity" Value="0.85"/></Trigger>
                <Trigger Property="IsEnabled" Value="False"><Setter TargetName="Frame" Property="Opacity" Value="0.35"/></Trigger>
                <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="Frame" Property="BorderBrush" Value="#B6ADF7"/></Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
            """)));
        Resources.MergedDictionaries.Add((ResourceDictionary)System.Windows.Markup.XamlReader.Parse("""
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Style x:Key="ManagerScrollPage" TargetType="RepeatButton">
               <Setter Property="Focusable" Value="False"/>
               <Setter Property="IsTabStop" Value="False"/>
               <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="RepeatButton">
                <Border Background="Transparent"/>
               </ControlTemplate></Setter.Value></Setter>
              </Style>
              <Style x:Key="ManagerScrollThumb" TargetType="Thumb">
               <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="Thumb">
                <Border x:Name="Grip" Background="#475569" CornerRadius="5" Margin="2"/>
                <ControlTemplate.Triggers>
                 <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Grip" Property="Background" Value="#64748B"/></Trigger>
                 <Trigger Property="IsDragging" Value="True"><Setter TargetName="Grip" Property="Background" Value="#3B82F6"/></Trigger>
                </ControlTemplate.Triggers>
               </ControlTemplate></Setter.Value></Setter>
              </Style>
              <Style TargetType="ScrollBar">
               <Setter Property="Background" Value="#182231"/>
               <Setter Property="Width" Value="14"/>
               <Setter Property="MinWidth" Value="14"/>
               <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ScrollBar">
                <Border Background="{TemplateBinding Background}" CornerRadius="5" SnapsToDevicePixels="True">
                 <Track x:Name="PART_Track" IsDirectionReversed="True" Orientation="{TemplateBinding Orientation}">
                  <Track.DecreaseRepeatButton><RepeatButton x:Name="PageBack" Style="{StaticResource ManagerScrollPage}" Command="ScrollBar.PageUpCommand"/></Track.DecreaseRepeatButton>
                  <Track.Thumb><Thumb Style="{StaticResource ManagerScrollThumb}"/></Track.Thumb>
                  <Track.IncreaseRepeatButton><RepeatButton x:Name="PageForward" Style="{StaticResource ManagerScrollPage}" Command="ScrollBar.PageDownCommand"/></Track.IncreaseRepeatButton>
                 </Track>
                </Border>
                <ControlTemplate.Triggers>
                 <Trigger Property="Orientation" Value="Horizontal">
                  <Setter TargetName="PART_Track" Property="IsDirectionReversed" Value="False"/>
                  <Setter TargetName="PageBack" Property="Command" Value="ScrollBar.PageLeftCommand"/>
                  <Setter TargetName="PageForward" Property="Command" Value="ScrollBar.PageRightCommand"/>
                 </Trigger>
                 <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.45"/></Trigger>
                </ControlTemplate.Triggers>
               </ControlTemplate></Setter.Value></Setter>
               <Style.Triggers>
                <Trigger Property="Orientation" Value="Horizontal">
                 <Setter Property="Width" Value="Auto"/><Setter Property="MinWidth" Value="0"/>
                 <Setter Property="Height" Value="14"/><Setter Property="MinHeight" Value="14"/>
                </Trigger>
               </Style.Triggers>
              </Style>
            </ResourceDictionary>
            """));
        var shell = new Grid { Margin = new Thickness(12, 9, 12, 9) };
        shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = shell;
        var body = new Grid(); shell.Children.Add(body);
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(136) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var navigation = new StackPanel { Margin = new Thickness(0, 0, 10, 0) }; body.Children.Add(navigation);
        navigation.Children.Add(new TextBlock { Text = "Repair Center", FontSize = 18, FontWeight = FontWeights.SemiBold });
        navigation.Children.Add(new TextBlock { Text = $"{games.Count} game{(games.Count == 1 ? "" : "s")} selected", Foreground = Brush("#A4B4CF"), Margin = new Thickness(1, 2, 0, 0), TextWrapping = TextWrapping.Wrap, ToolTip = string.Join("\n", games) });
        navigation.Children.Add(new TextBlock { Text = "Repair Library", Foreground = Brush("#7285A4"), FontSize = 10, Margin = new Thickness(6, 12, 0, 6) });
        foreach (string category in new[] { "All Repairs", "Diagnostics", "Source APIs", "Rendering", "Project & SDK", "XNA 3 → FNA" }) {
            var tab = new Button { Content = category, HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 3), BorderThickness = new Thickness(0), Padding = new Thickness(9, 5, 7, 5) };
            tab.Click += (_, _) => { _category = category; Filter(); };
            navigation.Children.Add(tab); _tabs[category] = tab;
        }
        var content = new DockPanel(); Grid.SetColumn(content, 1); body.Children.Add(content);
        var tools = new StackPanel { Margin = new Thickness(0, 0, 0, 5) }; DockPanel.SetDock(tools, Dock.Top); content.Children.Add(tools);
        tools.Children.Add(new TextBlock { Text = "Find a Repair or Function", Foreground = Brush("#A4B4CF"), Margin = new Thickness(0, 0, 0, 3) });
        _search.Background = Brush("#141E32"); _search.Foreground = Foreground; _search.BorderBrush = Brush("#34445F"); _search.Padding = new Thickness(8, 4, 8, 4);
        _search.HorizontalAlignment = HorizontalAlignment.Stretch;
        _search.ToolTip = "Search titles, descriptions, warning codes, or categories"; _search.TextChanged += (_, _) => Filter(); tools.Children.Add(_search);
        _scanSummary.Foreground = Brush("#7AD8C8"); _scanSummary.TextWrapping = TextWrapping.Wrap;
        _scanSummary.Margin = new Thickness(0, 4, 0, 4); tools.Children.Add(_scanSummary);
        tools.Children.Add(_targetPicker);
        var presets = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) }; tools.Children.Add(presets);
        void Preset(string label, Func<Choice, bool> select) {
            var button = new Button { Content = label, ToolTip = "Replace the current selection with " + label.ToLowerInvariant() + " repairs. Use Preview Selected to review before applying.", Padding = new Thickness(8, 4, 8, 4), FontSize = 12 };
            button.Click += (_, _) => { foreach (var pair in _checks) pair.Value.IsChecked = select(pair.Key); RefreshSelection(); };
            presets.Children.Add(button);
        }
        Preset("Recommended", c => _detected.ContainsKey(c.Id)); Preset("XNA Compatibility", c => c.Id.StartsWith("Python:", StringComparison.Ordinal) || c.Id is "Repair-XnaColors" or "Repair-XnaSpriteBatch");
        Preset("Warnings + Ambiguities", c => c.Category == "Diagnostics"); Preset("Clear", _ => false);
        var options = new StackPanel { Margin = new Thickness(4, 8, 0, 8) };
        foreach (var box in new[] { _restore, _clean, _rids }) { box.Foreground = Foreground; box.Margin = new Thickness(0, 4, 0, 4); options.Children.Add(box); }
        _restore.ToolTip = "Restore NuGet packages when running SDK repairs.";
        _clean.ToolTip = "Remove intermediate build files for SDK repairs so they are regenerated.";
        _rids.ToolTip = "Set shared runtime identifiers when running SDK repairs.";
        var advanced = new Expander { Header = "Advanced SDK Options", ToolTip = "Build and package options used by the selected SDK repairs.", Content = options, Foreground = Brush("#A4B4CF"), Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(advanced, Dock.Bottom); content.Children.Add(advanced);
        var scroll = new ScrollViewer { Content = _repairRows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        content.Children.Add(scroll);
        // Sort repair rows without changing the checked repairs or their execution order.
        const double titleWidth = 178;
        const double idWidth = 170;
        var columnHeader = new Grid { Margin = new Thickness(0, 5, 18, 3) };
        columnHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(titleWidth + 24) });
        columnHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columnHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(idWidth) });
        var headers = new (string Label, Func<Choice, string> Key, Button Button)[] {
            ("Repair", choice => choice.Title, new Button()),
            ("What it fixes", choice => choice.Description, new Button()),
            ("Repair ID / Function", choice => choice.Id, new Button())
        };
        int sortedColumn = -1;
        bool descending = false;
        for (int column = 0; column < headers.Length; column++) {
            int index = column;
            var heading = headers[index];
            heading.Button.Content = heading.Label;
            heading.Button.ToolTip = "Sort by " + heading.Label;
            heading.Button.FontSize = 11;
            heading.Button.Padding = new Thickness(5, 2, 5, 2);
            heading.Button.Margin = new Thickness(0, 0, 3, 0);
            heading.Button.HorizontalContentAlignment = HorizontalAlignment.Left;
            Grid.SetColumn(heading.Button, index);
            columnHeader.Children.Add(heading.Button);
            heading.Button.Click += (_, _) => {
                descending = sortedColumn == index && !descending;
                sortedColumn = index;
                var rows = _repairRows.Children.Cast<Border>();
                var ordered = descending
                    ? rows.OrderByDescending(row => heading.Key((Choice)row.Tag), StringComparer.CurrentCultureIgnoreCase)
                    : rows.OrderBy(row => heading.Key((Choice)row.Tag), StringComparer.CurrentCultureIgnoreCase);
                var sortedRows = ordered.ThenBy(row => ((Choice)row.Tag).Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
                _repairRows.Children.Clear();
                foreach (var row in sortedRows)
                    _repairRows.Children.Add(row);
                for (int other = 0; other < headers.Length; other++)
                    headers[other].Button.Content = headers[other].Label + (other == index ? (descending ? " ▼" : " ▲") : "");
                scroll.ScrollToTop();
            };
        }
        tools.Children.Add(columnHeader);

        foreach (var choice in Choices()) {
            var cells = new Grid { MinHeight = 26 };
            cells.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(titleWidth) });
            cells.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cells.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(idWidth) });
            var title = new TextBlock {
                Text = choice.Title, FontWeight = FontWeights.SemiBold, Foreground = Foreground,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = choice.Description
            };
            cells.Children.Add(title);
            var id = new TextBlock {
                Text = choice.Id, FontSize = 12, Foreground = Brush("#A89CF6"),
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = choice.Id + "\n" + choice.Description
            };
            var description = new TextBlock {
                Text = choice.Description, FontSize = 11, Foreground = Brush("#CED9EC"),
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 2, 9, 2)
            };
            Grid.SetColumn(description, 1); cells.Children.Add(description);
            Grid.SetColumn(id, 2); cells.Children.Add(id);
            var check = new CheckBox {
                Content = cells, Foreground = Foreground, VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                ToolTip = choice.Description
            };
            System.Windows.Automation.AutomationProperties.SetName(check, choice.Title);
            System.Windows.Automation.AutomationProperties.SetHelpText(check, choice.Id + ". " + choice.Description);
            var row = new Border {
                Tag = choice, Background = Brush("#141E32"), BorderBrush = Brush("#263650"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
                Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 4, 2)
            };
            row.Child = check;
            _checks[choice] = check;
            _repairRows.Children.Add(row);
            void Changed() {
                bool selected = check.IsChecked == true;
                row.BorderBrush = Brush(selected ? "#56C8B6" : "#263650");
                row.Background = Brush(selected ? "#142D35" : "#141E32");
                RefreshSelection();
            }
            check.Checked += (_, _) => Changed(); check.Unchecked += (_, _) => Changed();
        }
        var footer = new Grid { Margin = new Thickness(0, 10, 0, 0) }; Grid.SetRow(footer, 1); shell.Children.Add(footer);
        footer.ColumnDefinitions.Add(new ColumnDefinition()); footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var note = new StackPanel(); footer.Children.Add(note); _selection.FontSize = 14; _selection.FontWeight = FontWeights.SemiBold; note.Children.Add(_selection);
        var repairHelp = Help("About Repairs", "Preview shows proposed changes without editing source. Apply saves a backup before making changes. Diagnostics that need a source-specific decision stay in the report."); repairHelp.Content = "About Repairs ?"; repairHelp.HorizontalAlignment = HorizontalAlignment.Left; repairHelp.Margin = new Thickness(0, 5, 0, 0); note.Children.Add(repairHelp);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(actions, 1); footer.Children.Add(actions);
        var close = new Button { Content = "Close" }; close.Click += (_, _) => DialogResult = false; actions.Children.Add(close);
        _preview.Content = "Preview Selected"; _preview.Click += (_, _) => Run(true); actions.Children.Add(_preview);
        _apply.Content = "Apply Repairs"; _apply.Background = Brush("#2D766D"); _apply.BorderBrush = Brush("#59BFAE"); _apply.Margin = new Thickness(0); _apply.Click += (_, _) => Run(false); actions.Children.Add(_apply);
        if (gameFolders is { Count: > 0 }) SuggestRepairs(gameFolders);
        if (buildErrors is { Count: > 0 }) SuggestBuildErrors(buildErrors);
        Filter(); RefreshSelection();
    }

    // Scan only; do not run repairs. Report recommendations with per-repair match counts.
    void SuggestRepairs(IReadOnlyList<string> folders)
    {
        var patterns = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Python:fix_xna_renderstate"] = new[] { @"\.RenderState\." },
            ["Python:fix_graphics_render_states"] = new[] { @"\.RenderState\." },
            ["Python:fix_xna_effect_begin_end"] = new[] { @"\.Begin\(\s*SaveStateMode", @"\.Passes\[[^]]+\]\.Begin\(" },
            ["Python:fix_xna_effect_commit_changes"] = new[] { @"\.CommitChanges\(" },
            ["Python:fix_xna_vertex_elements"] = new[] { @"\.VertexElements\b", @"VertexElement\s*\(" },
            ["Python:fix_graphics_vertex_declaration"] = new[] { @"\.VertexDeclaration\b" },
            ["Python:fix_graphics_vertex_stream"] = new[] { @"\.Vertices\s*\[", @"\.SetSource\(" },
            ["Python:fix_xna_depth_stencil_buffer"] = new[] { @"\bDepthStencilBuffer\b" },
            ["Python:fix_xna_shader_profile"] = new[] { @"MinimumPixelShaderProfile", @"MinimumVertexShaderProfile" },
            ["Python:fix_xna_spritebatch_begin"] = new[] { @"\bSpriteBlendMode\b", @"\.Begin\s*\(\s*BlendState\s*\." },
            ["Repair-CronBloom"] = new[] { @"\bResolveTexture2D\b" },
            ["Repair-XnaSpriteBatch"] = new[] { @"\bSpriteBlendMode\b" },
            ["Repair-XnaColors"] = new[] { @"Color\.TransparentBlack" },
            ["Repair-XnaStorageSelector"] = new[] { @"BeginShowStorageDeviceSelector", @"EndShowStorageDeviceSelector", @"StorageDevice\.BeginShowSelector" },
            ["Repair-XnaOpenContainer"] = new[] { @"\.OpenContainer\(", @"\.BeginOpenContainer\(" },
            ["Repair-XnaStorage"] = new[] { @"StorageContainer\s*\.\s*Path" },
            ["Python:fix_xna_legacy_members"] = new[] { @"\bStorageContainer\s*\.\s*TitleLocation\b", @"\bDepthFormat\s*\.\s*Depth32\b" },
            ["Repair-BasicEffectLightingMatrices"] = new[] { @"basicEffect\.LightingEnabled\s*=\s*true" },
            ["Python:fix_xna_render_target"] = new[] { @"\.SetRenderTarget\(\s*0\s*,", @"\.GetTexture\(\)" },
            ["Python:fix_xna_render_target_setup"] = new[] { @"\bMultiSampleType\b" }
        };
        var hits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders.Where(Directory.Exists))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                if (file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(s => s is "obj" or "bin" or ".backups" or "XnaRedirect-Patched")) continue;
                string source;
                try { source = File.ReadAllText(file); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                foreach (var pair in patterns)
                {
                    int count = pair.Value.Sum(pattern => System.Text.RegularExpressions.Regex.Matches(source, pattern).Count);
                    if (count > 0) hits[pair.Key] = hits.GetValueOrDefault(pair.Key) + count;
                }
            }
        }
        foreach (var pair in hits) if (_checks.Keys.Any(c => c.Id.Equals(pair.Key, StringComparison.OrdinalIgnoreCase)))
            _detected[pair.Key] = pair.Value;
        foreach (var pair in _checks)
        {
            if (_detected.TryGetValue(pair.Key.Id, out int count))
            {
                pair.Value.IsChecked = true;
                pair.Value.ToolTip = $"Detected {count} source match(es). {pair.Key.Description}\nPreview before applying; matches do not guarantee a safe automatic fix.";
            }
        }
        _scanSummary.Text = _detected.Count == 0 ? "No matching registered repairs found in the selected source folders."
            : $"Detected {_detected.Count} applicable repair choices. Pre-ticked for preview; review overlapping repairs before applying.";
    }

    // Match compiler diagnostics against known fixer capabilities. Do not infer that
    // every compiler error is automatically repairable.
    void SuggestBuildErrors(IReadOnlyList<string> lines)
    {
        var rules = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Python:fix_xna_renderstate"] = new[] { @"\bRenderState\b" },
            ["Python:fix_graphics_render_states"] = new[] { @"\bRenderState\b" },
            ["Python:fix_xna_effect_begin_end"] = new[] { @"\bEffectPass\.(?:Begin|End)\b", @"\bEffect\.Begin\b", @"\bSaveStateMode\b" },
            ["Python:fix_xna_effect_commit_changes"] = new[] { @"\bCommitChanges\b" },
            ["Python:fix_xna_vertex_elements"] = new[] { @"\bVertexElements\b" },
            ["Python:fix_graphics_vertex_declaration"] = new[] { @"\bVertexDeclaration\b" },
            ["Python:fix_graphics_vertex_stream"] = new[] { @"\bSetSource\b", @"\bVertices\b" },
            ["Python:fix_xna_depth_stencil_buffer"] = new[] { @"\bDepthStencilBuffer\b" },
            ["Python:fix_xna_shader_profile"] = new[] { @"\bMinimum(?:Pixel|Vertex)ShaderProfile\b" },
            ["Python:fix_xna_spritebatch_begin"] = new[] { @"\bSpriteBlendMode\b" },
            ["Repair-CronBloom"] = new[] { @"\bResolveTexture2D\b" },
            ["Repair-XnaSpriteBatch"] = new[] { @"\bSpriteBlendMode\b" },
            ["Repair-XnaColors"] = new[] { @"\bTransparentBlack\b" },
            ["Repair-XnaStorageSelector"] = new[] { @"\bBeginShow(?:StorageDevice)?Selector\b", @"\bEndShow(?:StorageDevice)?Selector\b" },
            ["Repair-XnaOpenContainer"] = new[] { @"\b(?:Begin)?OpenContainer\b" },
            ["Repair-XnaStorage"] = new[] { @"\bStorageContainer\.Path\b" },
            ["Python:fix_xna_legacy_members"] = new[] { @"\x27StorageContainer\x27.*\x27TitleLocation\x27", @"\x27DepthFormat\x27.*\x27Depth32\x27" },
            ["Python:fix_xna_render_target"] = new[] { @"\bSetRenderTarget\b", @"\bGetTexture\b" },
            ["Python:fix_xna_render_target_setup"] = new[] { @"\bMultiSampleType\b" },
            ["Repair-NetSdk1005"] = new[] { @"\bNETSDK1005\b" },
            ["Repair-SDK1047"] = new[] { @"\bNETSDK1047\b" },
            ["Repair-SDK1032"] = new[] { @"\bNETSDK1032\b" },
            ["Repair-Ambiguities"] = new[] { @"\bCS0104\b" },
            ["Repair-DreamyValeRendering"] = new[] { @"Incident of Dreamy Vale Church.*[\\/]SkinningSample[\\/].*\berror\s+CS(?:0103|0117|1061|1501)\b" },
            ["Repair-EddsXNAPatterns"] = new[] { @"[\\/]EddsXNAPatterns[\\/].*\berror\s+CS(?:1061|1620|0266|0117|1729|0716)\b" },
            ["Repair-WindowsPlatformMetadata"] = new[] { @"\bCA1416\b.*\bwindows\b" },
            ["Repair-XnaStartupObject"] = new[] { @"\bCS1558\b" }
        };
        int matched = 0;
        foreach (var pair in rules)
        {
            int count = lines.Count(line => pair.Value.Any(pattern =>
                System.Text.RegularExpressions.Regex.IsMatch(line, pattern,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)));
            if (count == 0) continue;
            var choice = _checks.FirstOrDefault(p => p.Key.Id.Equals(pair.Key, StringComparison.OrdinalIgnoreCase));
            if (choice.Key == null) continue; // Fixer not installed/registered.
            _detected[pair.Key] = Math.Max(_detected.GetValueOrDefault(pair.Key), count);
            choice.Value.IsChecked = true;
            choice.Value.ToolTip = $"Matched {count} build diagnostic(s). {choice.Key.Description}\nPreview before applying.";
            matched++;
        }
        string summary = $"{lines.Count} distinct build error(s) captured; {matched} repair type(s) matched by diagnostics.";
        _scanSummary.Text = string.IsNullOrWhiteSpace(_scanSummary.Text) ? summary : _scanSummary.Text + "  " + summary;
    }

    Button Help(string title, string description)
    {
        var button = new Button { Content = "?", Padding = new Thickness(5, 1, 5, 1), Margin = new Thickness(6, 0, 0, 0),
            FontSize = 11, VerticalAlignment = VerticalAlignment.Top, ToolTip = description };
        System.Windows.Automation.AutomationProperties.SetName(button, "Help: " + title);
        var popup = new ContextMenu { Background = Brush("#202C44"), Foreground = Foreground, BorderBrush = Brush("#34445F"), Padding = new Thickness(8) };
        var message = new StackPanel { MaxWidth = 280 };
        message.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        message.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap });
        popup.Items.Add(message);
        button.Click += (_, _) => { popup.PlacementTarget = button; popup.IsOpen = true; };
        return button;
    }
    void Run(bool preview) {
        if (_targetChecks.Count > 0 && SelectedRepairTargets.Length == 0)
        {
            MessageBox.Show(this, "Choose at least one repair target.", "Repair Center");
            return;
        }
        if (_targetChecks.Count > 0 && SourceRepairs.Length == 0 &&
            SelectedRepairTargets.All(target => target.Recovered))
        {
            MessageBox.Show(this, "Choose a source repair for recovered projects, or select a game for SDK repairs.", "Repair Center");
            return;
        }
         PreviewOnly = preview; DialogResult = true; }
    void RefreshSelection() { int count = _checks.Count(p => p.Value.IsChecked == true); _selection.Text = count == 0 ? "Choose your repairs" : $"{count} repair{(count == 1 ? "" : "s")} selected"; _selection.ToolTip = string.Join("\n", _checks.Where(p => p.Value.IsChecked == true).Select(p => p.Key.Title)); _preview.IsEnabled = _apply.IsEnabled = count > 0; }
    void Filter() {
        string query = _search.Text.Trim();
        foreach (Border row in _repairRows.Children) { var c = (Choice)row.Tag; row.Visibility = (_category == "All Repairs" || c.Category == _category) && (query.Length == 0 || (c.Title + " " + c.Description + " " + c.Category + " " + c.Id).Contains(query, StringComparison.OrdinalIgnoreCase)) ? Visibility.Visible : Visibility.Collapsed; }
        foreach (var tab in _tabs) tab.Value.Background = Brush(tab.Key == _category ? "#263A54" : "#111A2C");
    }

    // Manifest-driven Python repair choices; no hardcoded function inventory.
    static string DescribeIndividualRepair(string id, string title) => id switch
    {
        "fix_xna_storage_container_path" => "Update code that uses the old save-container folder path.",
        "fix_unused_storage_container_paths" => "Remove unused variables that read an obsolete save-container path.",
        "fix_xna_signed_in_gamer_avatar" => "Update how the game gets the signed-in player's avatar.",
        "fix_xna_depth_stencil_buffer" => "Update code that manages depth and stencil buffers.",
        "fix_xna_effect_pool" => "Remove legacy effect-pool usage from shader setup.",
        "fix_xna_effect_pass" => "Apply shader passes with the current effect API.",
        "fix_xna_vertex_buffer" => "Update how the game creates and fills vertex buffers.",
        "fix_xna_color_constructor" => "Convert legacy color constructor calls to supported overloads.",
        "fix_xna_draw_primitives" => "Update calls that draw geometry primitives.",
        "fix_xna_shader_profile" => "Update legacy shader-profile references.",
        "fix_xna_graphics_content" => "Update legacy graphics-content API calls.",
        "fix_xna_sampler_states" => "Update texture sampler state assignments.",
        "fix_xna_bloom_component" => "Update the render steps used by the bloom effect.",
        "fix_xna_vertex_elements" => "Update vertex element declarations to the current format.",
        "fix_xna_index_buffer" => "Update how the game creates and fills index buffers.",
        "fix_xna_renderstate" => "Convert obsolete render state settings to current graphics states.",
        "fix_xna_spritebatch_begin" => "Update old SpriteBatch.Begin arguments.",
        "fix_xna_sprite_blend_mode" => "Replace old sprite blend modes with blend states.",
        "fix_skinned_model_effect" => "Update effect code used by animated models.",
        "fix_xna_render_target" => "Update render target creation and binding.",
        "fix_xna_render_target_draw" => "Update drawing code that reads from a render target.",
        "fix_xna_sound_effect_play" => "Update legacy calls that play sound effects.",
        "fix_xna_vertex_streams" => "Replace legacy vertex stream calls with vertex buffer binding.",
        "fix_xna_effect_begin_end" => "Update old shader Begin and End calls.",
        "fix_xna_render_target_restore" => "Restore the previous rendering destination after off-screen drawing.",
        "fix_xna_effect_commit_changes" => "Update obsolete calls that commit shader parameter changes.",
        "fix_xna_render_target_depth_buffer" => "Update depth buffer setup for off-screen rendering.",
        "fix_xna_render_state_alpha_blend" => "Update legacy alpha blending assignments.",
        "fix_xna_depth_stencil_fields" => "Update fields that store legacy depth and stencil state.",
        "fix_xna_render_target_setup" => "Update how off-screen render targets are set up.",
        "fix_xna_render_target_reset" => "Update calls that switch drawing back to the screen.",
        "fix_xna_render_target_get_texture" => "Update how drawn render targets are used as textures.",
        "fix_xna_vertex_declaration" => "Update declarations that describe vertex buffer data.",
        "fix_xna_screen_effect_begin_end" => "Update shader pass calls in screen effects.",
        "fix_xna_render_target_setup_text" => "Update off-screen render target setup for text.",
        "fix_xna_render_target_restore_texture" => "Update restoration of render targets used as textures.",
        "fix_xna_vector3_interpolation" => "Update legacy Vector3 interpolation calls.",
        "fix_xna_interpolation" => "Update legacy interpolation calls.",
        "fix_xna_skinned_model_effect_pool" => "Update legacy effect-pool usage for animated models.",
        "fix_xna_depth_stencil_restore" => "Update how the previous depth and stencil state is restored.",
        "fix_graphics_vertex_declaration" => "Update vertex declarations in legacy drawing code.",
        "fix_graphics_vertex_stream" => "Update legacy vertex stream bindings.",
        "fix_graphics_effect_passes" => "Update shader pass calls in legacy drawing code.",
        "fix_graphics_buffer_constructors" => "Update legacy vertex and index buffer constructors.",
        "fix_graphics_render_states" => "Update legacy blending, depth, and rasterizer settings.",
        "fix_graphics_abc_spritebatch_begin" => "Update old SpriteBatch.Begin calls in A-Band.",
        "fix_graphics_abc_depth_state" => "Update old depth-state assignments in A-Band.",
        "fix_graphics_legacy_vertex_elements" => "Update legacy vertex element definitions.",
        "fix_graphics_particle_spritebatch" => "Update sprite batch setup used for particle drawing.",
        _ => $"Update legacy XNA code for {title}. Preview to see the affected files."
    };

    static IEnumerable<Choice> Choices()
    {
        var choices = new List<Choice> {
        new Choice("Repair-Ambiguities", "Ambiguous Types", "Fix CS0104 for XNA Color and Farseer Path. Report CS0121 overloads for review. Python 3.10+.", "Diagnostics", Recommended: true),
        new Choice("Repair-Warnings", "Warning Fixer", "Fix unused literal locals, local self-assignments and unused event sender nullability. Other warnings stay in the review report.", "Diagnostics", Recommended: true),
        new Choice("Repair-WindowsPlatformMetadata", "Windows Platform Metadata · CA1416", "Declare the Windows version already required by a Windows-only project when SDK platform metadata is disabled.", "Diagnostics"),
        new Choice("Repair-DeepNullability", "Deep Nullability Analysis", "Trace CS8618 field assignments and references using the evaluated project. Preview compiler-checked private-field annotations; retain lifecycle and content-loading cases for review.", "Diagnostics"),
        new Choice("Repair-ContentLocaleAliases", "Repair Content Locale Aliases", "Create missing en-GB XNB aliases from existing en-UK content. Does not overwrite files.", "Rendering"),
        new Choice("Repair-BasicEffectLightingMatrices", "Repair BasicEffect Lighting Matrices", "Safeguard known GeometricPrimitive Draw overloads against singular lighting matrices. Backup before applying.", "Rendering"),
        new Choice("Repair-XnaColors", "Color Compatibility", "Replace old transparent constants and unsupported Color constructors.", "Rendering", Recommended: true),
        new Choice("Repair-DreamyValeRendering", "Dreamy Vale Church Rendering", "Update the main game’s shadow maps, blend states, title effects, and sprite drawing for FNA.", "Rendering"),
        new Choice("Repair-EddsXNAPatterns", "EddsXNAPatterns FNA Port", "Update the recovered EddsXNAPatterns library’s graphics, texture, keyboard, and math calls for FNA.", "Rendering"),
        new Choice("Repair-XnaPremultipliedAlpha", "Fix FNA Alpha / White Screens", "Repair known fade colours and inspect SpriteBatch textures for straight alpha. Preview first.", "Rendering"),
        new Choice("Repair-XnaSpriteBatch", "Sprite Drawing", "Adapt legacy SpriteBatch calls for the current framework.", "Rendering"),
        new Choice("Repair-CronBloom", "Scene Capture", "Repair back-buffer capture in CRON, Avatar Insane Race 3D, and Jet Pack War. Clean up Orbit One's unused screenshot texture. Also repairs Dreamy Vale Church transitions and HUD colors.", "Rendering"),
        new Choice("Repair-XnaStorageSelector", "Storage Selector", "Convert legacy device-selector calls to the supported storage API.", "Source APIs"),
        new Choice("Repair-XnaOpenContainer", "Open Storage", "Adapt older save-container opening calls.", "Source APIs"),
        new Choice("Python:fix_xna_legacy_members", "XNA Title Location and Depth Format", "Use the deployed game directory and replace XNA Depth32 with Depth24.", "XNA 3 → FNA"),
        new Choice("Repair-XnaStorage", "Save / Load Storage", "Combine save-file creation, loading, and StorageContainer.Path fixes. Runs Save, Load, then Paths.", "Source APIs"),
        new Choice("Repair-XnaFileStream", "File Access", "Use supported stream APIs for known legacy file-access patterns.", "Source APIs"),
        new Choice("Repair-XnaSignedInGamerAvatar", "Gamer Avatars", "Update legacy signed-in gamer avatar API calls.", "Source APIs"),
        new Choice("Repair-EmbeddedResources", "Missing Strings", "Repair embedded string resources without replacing existing translations.", "Source APIs", Recommended: true),
        new Choice("Repair-Xna3", "XNA 3 → FNA", "Run the full source conversion pipeline. Broader changes; inspect the preview first. Python 3.10+.", "Source APIs"),
        new Choice("Repair-XnaStartupObject", "Startup Object Repair", "Repair incorrect C# StartupObject values when exactly one Main entry point is found. Creates a project backup; supports preview.", "Project & SDK"),
        new Choice("Repair-NetSdk1005", "Framework Assets · 1005", "Repair missing target-framework assets. Preview lists this action without running it.", "Project & SDK", true),
        new Choice("Repair-SharedProjectAssets", "Shared Build Folders", "Separate conflicting SDK and legacy assets. Preview lists this action without running it.", "Project & SDK", true),
        new Choice("Repair-SDK1047", "Runtime Assets · 1047", "Repair runtime-specific assets. Preview lists this action without running it.", "Project & SDK", true),
        new Choice("Repair-SDK1032", "Architecture · 1032", "Align project architecture settings. Preview lists this action without running it.", "Project & SDK", true),
        new Choice("Rename-DllProjects", "Disable Auxiliary Projects", "Rename auxiliary DLL project files. Preview lists this action without running it.", "Project & SDK", true),
        new Choice("Rename-DllProjects-Restore", "Restore Auxiliary Projects", "Restore previously disabled DLL project files. Preview lists this action without running it.", "Project & SDK", true),
        new Choice("Format-XbligProjects", "Format Project XML", "Format project XML with backups. Preview lists this action without running it.", "Project & SDK", true)
        };
        string manifest = Path.Combine(AppContext.BaseDirectory, "scripts", "repair_manifest.json");
        string canonical = Path.Combine(@"C:\source\Indie-Games-Core", "IndieGames.BuildManager", "tools", "XnaRepair", "repair_manifest.json");
        if (File.Exists(canonical)) manifest = canonical;
        if (File.Exists(manifest))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
            foreach (var item in doc.RootElement.GetProperty("individual_repairs").EnumerateArray())
            {
                string id = item.GetString()!;
                if (string.IsNullOrWhiteSpace(id) || choices.Any(choice => choice.Id.Equals("Python:" + id, StringComparison.OrdinalIgnoreCase))) continue;
                string title = string.Join(" ", id.Replace("fix_xna_", "").Replace("fix_", "").Split('_')
                    .Select(s => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..]));
                choices.Add(new Choice("Python:" + id, title, DescribeIndividualRepair(id, title), "XNA 3 → FNA"));
            }
        }
        return choices;
    }
}
