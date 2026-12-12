using IndieGames.BuildManager.Models;
using IndieGames.BuildManager.Services;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.Text;
using System.Windows.Threading;
using System.Diagnostics;
using System.IO;
using System.Reflection.Metadata;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Documents;
using Mono.Cecil;
using AssemblyDefinition = Mono.Cecil.AssemblyDefinition;

namespace IndieGames.BuildManager;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<GameProject> _projects = [];
    private CancellationTokenSource? _cts;
    private Task? _operationCancellation;
    private readonly HashSet<string> _activeGameProjects = new(StringComparer.OrdinalIgnoreCase);
    // Preserve the previous enabled state; controls disabled for other reasons stay disabled.
    private readonly Dictionary<Control, bool> _operationControlStates = new();
    private bool _operationUiLocked;

    private static IEnumerable<DependencyObject> WalkVisualTree(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in WalkVisualTree(child)) yield return descendant;
        }
    }

    private void SetOperationUiLocked(bool locked)
    {
        if (_operationUiLocked == locked) return;
        _operationUiLocked = locked;
        if (locked)
        {
            _operationControlStates.Clear();
            foreach (var control in WalkVisualTree(this).OfType<Control>())
            {
                // Output, progress and cancellation must remain usable.
                if (ReferenceEquals(control, LogBox) || ReferenceEquals(control, OutputTabs) ||
                    ReferenceEquals(control, CancelScanButton) ||
                    (control is Button b && (b.Name == "CancelButton" ||
                        b.Name == "CancelOperationButton" || b.Name == "CancelBuildButton" ||
                        b.Content?.ToString() == "Cancel" || b.Content?.ToString() == "Clear")))
                    continue;
                if (control is Button or ComboBox or TextBox or CheckBox or RadioButton or DataGrid or Slider)
                {
                    _operationControlStates[control] = control.IsEnabled;
                    control.IsEnabled = false;
                }
            }
            // The grid is disabled for selection; its scrollbars are also disabled during execution.
        }
        else
        {
            foreach (var (control, wasEnabled) in _operationControlStates)
                control.IsEnabled = wasEnabled;
            _operationControlStates.Clear();
        }
    }

    private CancellationTokenSource? _scanCts;
    private TaskCompletionSource<bool>? _scanFinished;
    private bool _manualScanRunning;
    private string? _displayedArchive;
    private TorrentWindow? _torrentWindow;
    private readonly LibraryStorage _storage = LibraryStorage.Load();
    private readonly ProjectStatusStore _projectStatuses;
    private bool _torrentShutdown;
    private bool _refreshingTorrents;
    private bool _architectureReady, _updatingArchitecture;
    private readonly ConcurrentQueue<string> _pendingLog = new();
    private readonly ConcurrentDictionary<string, string[]> _latestBuildErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _logTimer;
    private readonly DispatcherTimer _membershipTimer;
    private string? _membershipStamp, _membershipError;
    private bool _checkingMembership, _membershipPending;
    private static (string Group, bool Child) ProjectGroup(GameProject project)
    {
        string[] parts = project.Path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return ("Games", false);
        int recovered = Array.FindIndex(parts,
            part => part.Equals("Recovered DLL Projects", StringComparison.OrdinalIgnoreCase));
        if (recovered < 0) return (parts[^2].ToUpperInvariant(), false);
        if (recovered + 3 < parts.Length &&
            parts[recovered + 1].Equals("By Game", StringComparison.OrdinalIgnoreCase))
            return (parts[recovered + 2].ToUpperInvariant(), true);
        return ("Recovered DLL Projects", false);
    }

    private sealed class RecoveredProjectGroupDescription : System.ComponentModel.GroupDescription
    {
        public override object GroupNameFromItem(object item, int level, System.Globalization.CultureInfo culture) =>
            item is GameProject project ? ProjectGroup(project).Group : "Games";
    }

    private sealed class GameRowComparer(string property, bool descending) : System.Collections.IComparer
    {
        private readonly System.ComponentModel.PropertyDescriptor? _column =
            System.ComponentModel.TypeDescriptor.GetProperties(typeof(GameProject)).Find(property, false);

        public int Compare(object? left, object? right)
        {
            if (left is not GameProject a || right is not GameProject b) return 0;
            int rank = ProjectGroup(a).Child.CompareTo(ProjectGroup(b).Child);
            if (rank != 0) return rank;
            object? av = _column?.GetValue(a), bv = _column?.GetValue(b);
            int value = av is string sa && bv is string sb
                ? StringComparer.CurrentCultureIgnoreCase.Compare(sa, sb)
                : System.Collections.Comparer.Default.Compare(av, bv);
            if (value == 0) value = StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name);
            if (value == 0) value = StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
            return descending ? -Math.Sign(value) : value;
        }
    }

    private void SortProjectRows(object sender, DataGridSortingEventArgs e)
    {
        if (ProjectsGrid.ItemsSource is not System.Windows.Data.ListCollectionView view ||
            string.IsNullOrWhiteSpace(e.Column.SortMemberPath)) return;
        e.Handled = true;
        bool descending = e.Column.SortDirection == System.ComponentModel.ListSortDirection.Ascending;
        view.CustomSort = new GameRowComparer(e.Column.SortMemberPath, descending);
        foreach (var column in ProjectsGrid.Columns) column.SortDirection = null;
        e.Column.SortDirection = descending ? System.ComponentModel.ListSortDirection.Descending
                                            : System.ComponentModel.ListSortDirection.Ascending;
    }

    private void SetProjectTitleIndent(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element) UpdateProjectTitleIndent(element);
    }

    private void ProjectTitleDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement element) UpdateProjectTitleIndent(element);
    }

    private static void UpdateProjectTitleIndent(FrameworkElement element)
    {
        element.Margin = element.DataContext is GameProject project && ProjectGroup(project).Child
            ? new Thickness(26, 0, 0, 0) : new Thickness(0);
    }

    public MainWindow()
    {
        InitializeComponent();
        LogBox.SizeChanged += (_, _) => UpdateLogPageWidth();
        UpdateLogPageWidth();
        UpdateZxBoxStatus();
        _projectStatuses = new(Path.Combine(Path.GetDirectoryName(LibraryStorage.SettingsPath)!, "project-status-v1"), Log);
        WindowAppearance.SizeToWorkArea(this);
        _logTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(75) };
        _logTimer.Tick += (_, _) => FlushLog();
        _logTimer.Start();
        _membershipTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval=TimeSpan.FromSeconds(2) };
        _membershipTimer.Tick += async (_,_) => await RefreshSolutionMembershipAsync();
        _membershipTimer.Start();
        Closed += (_, _) => { _logTimer.Stop(); _membershipTimer.Stop(); };
        _architectureReady = true;
        Title=AppVersion.WindowTitle(Title);
        Closing += MainWindow_Closing;
        RootBox.Text = _storage.Archive;
        UpdateSolutionLabel();
        var projectView = System.Windows.Data.CollectionViewSource.GetDefaultView(_projects);
        projectView.GroupDescriptions.Add(new RecoveredProjectGroupDescription());
        if (projectView is System.Windows.Data.ListCollectionView projectList)
            projectList.CustomSort = new GameRowComparer(nameof(GameProject.Name), false);
        ProjectsGrid.Sorting += SortProjectRows;
        ProjectsGrid.GroupStyle.Add(new GroupStyle
        {
            ContainerStyle = (Style)System.Windows.Markup.XamlReader.Parse(
                "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='GroupItem'>" +
                "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='GroupItem'>" +
                "<ItemsPresenter/></ControlTemplate></Setter.Value></Setter></Style>")
        });
        VirtualizingPanel.SetIsVirtualizingWhenGrouping(ProjectsGrid, true);
        ProjectsGrid.ItemsSource = projectView;
        System.Windows.Data.CollectionViewSource.GetDefaultView(_projects).Filter = item => {
            string query = GameSearchBox.Text.Trim();
            return item is GameProject project && ProjectGroup(project).Group != "Recovered DLL Projects" && (query.Length == 0 ||
                project.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                project.Path.Contains(query, StringComparison.OrdinalIgnoreCase));
        };
        PreviewKeyDown += (_, e) => {
            if (e.Key == System.Windows.Input.Key.F && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control) {
                GameSearchBox.Focus(); GameSearchBox.SelectAll(); e.Handled = true;
            }
        };
        AudioFfmpegBox.Text = Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe");
        WaveBankDecoderBox.Text = Path.Combine(AppContext.BaseDirectory, "tools", "vgmstream", "vgmstream-cli.exe");
        Loaded += (_,_) => Scan(startup: true);
    }

public static void ScanXnaReferences(string folder)
{
    foreach (string file in Directory.GetFiles(folder, "*.dll"))
    {
        try
        {
            using var assembly = AssemblyDefinition.ReadAssembly(file);

            var references = assembly.MainModule.AssemblyReferences
                .Where(r => r.Name.StartsWith(
                    "Microsoft.Xna.Framework",
                    StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (references.Count == 0)
                continue;

            Console.WriteLine($"\n{Path.GetFileName(file)}");

            foreach (var reference in references)
            {
                Console.WriteLine(
                    $"  {reference.Name}, Version={reference.Version}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"Failed to inspect {Path.GetFileName(file)}: {ex.Message}");
        }
    }
}
    private void CheckHlslDecompiler_Click(object sender, RoutedEventArgs e) => _ = RunHlslDecompilerUpdaterAsync(false);
    private void UpdateHlslDecompiler_Click(object sender, RoutedEventArgs e) => _ = RunHlslDecompilerUpdaterAsync(true);

    private async Task RunHlslDecompilerUpdaterAsync(bool apply)
    {
        if (_cts != null) { Log("Finish the current operation before updating HlslDecompiler."); return; }
        string core;
        try { core = Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!; }
        catch (Exception ex) { Log("Configure the Indie-Games-Core solution path first: " + ex.Message); return; }
        if (!Directory.Exists(Path.Combine(core, "external", "HlslDecompiler")))
        {
            Log("HlslDecompiler submodule not found under " + core);
            return;
        }
        string[] candidates = [
            Path.Combine(core, "IndieGames.BuildManager", "scripts", "Update-HlslDecompiler-v2.ps1"),
            Path.Combine(AppContext.BaseDirectory, "scripts", "Update-HlslDecompiler-v2.ps1"),
            @"C:\PycharmProjects\x360-game-manager\build_tools\Update-HlslDecompiler-v2.ps1"
        ];
        string? script = candidates.FirstOrDefault(File.Exists);
        if (script == null)
        {
            Log("Missing Update-HlslDecompiler-v2.ps1. Install it in IndieGames.BuildManager/scripts or build_tools.");
            return;
        }
        if (apply && MessageBox.Show(this,
            "Validate a newer upstream HlslDecompiler revision and attempt to promote it?\n\n" +
            "Local modifications will not be overwritten. A dirty checkout blocks promotion.",
            "Update HlslDecompiler", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        CheckHlslDecompilerButton.IsEnabled = UpdateHlslDecompilerButton.IsEnabled = false;
        HlslDecompilerUpdateStatus.Text = apply ? "Validating HlslDecompiler update…" : "Checking HlslDecompiler upstream…";
        OutputTabs.SelectedIndex = 0;
        try
        {
            await ExecuteAsync(async token =>
            {
                var args = new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                    "-File", script, "-Root", core };
                args.Add(apply ? "-Apply" : "-CheckOnly");
                if (apply) args.Add("-Confirm:$false");
                Log("=== HlslDecompiler " + (apply ? "update validation" : "upstream check") + " ===");
                int exit = await ProcessRunner.RunAsync("powershell.exe", args, core, Log, token);
                HlslDecompilerUpdateStatus.Text = exit == 0
                    ? (apply ? "Updater finished; inspect the log for promotion status." : "Check finished; inspect the log for revision details.")
                    : $"HlslDecompiler updater failed (exit {exit}); see Build Output.";
                Log(HlslDecompilerUpdateStatus.Text);
            });
        }
        finally { CheckHlslDecompilerButton.IsEnabled = UpdateHlslDecompilerButton.IsEnabled = true; }
    }

    private void Log(string line)
    {
        // Keep Python depth-stencil severity out of the message text.
        if ((line.StartsWith("Fixed XNA DepthStencilBuffer:", StringComparison.Ordinal) ||
             line.StartsWith("DepthStencil fix complete:", StringComparison.Ordinal)) &&
            line.EndsWith(" green", StringComparison.Ordinal))
        {
            line = "[SUCCESS] " + line[..^" green".Length];
        }
        else if (line.StartsWith("WARNING: Remaining legacy depth-buffer usage:", StringComparison.Ordinal) &&
                 line.EndsWith(" yellow", StringComparison.Ordinal))
        {
            line = line[..^" yellow".Length];
        }

        if (line.StartsWith("[SHADER] ", StringComparison.Ordinal))
        {
            int separator = line.LastIndexOf(": ", StringComparison.Ordinal);
            if (separator >= 0)
            {
                string status = line[(separator + 2)..].Trim();
                string? description = status switch
                {
                    "XboxNativeNoWindowsFxb" => "Xbox effect. Windows replacement needed.",
                    "XboxSourceCandidateCompiledReviewOnly" => "Windows candidate compiled. Review before deployment.",
                    "WindowsFxbPresentInContentRuntimeUnverified" => "Windows shader present in Content. Launch test pending.",
                    _ => null
                };
                if (description is not null)
                    line = line[..(separator + 2)] + description;
            }
        }
        _pendingLog.Enqueue(line);
        // Progress controls are owned by the UI dispatcher; do not update them
        // directly from ProcessRunner or Task.Run worker threads.
        if (_cts != null && !string.IsNullOrWhiteSpace(line))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_cts == null || _cts.IsCancellationRequested) return;
                string message = line.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (message.Length > 180) message = message[..180] + "…";
                ToolProgressStatus.Text = message;
            }), DispatcherPriority.Background);
        }
    }

    private AudioConversionWindow? _audioWindow;

    private void OpenAudioConversion_Click(object sender, RoutedEventArgs e)
    {
        if (_audioWindow != null) { _audioWindow.Activate(); return; }
        _audioWindow = new AudioConversionWindow(
            () => Selected().Count,
            () => ConvertXnbAudio_Click(this, new RoutedEventArgs()),
            () => ConvertWaveBanks_Click(this, new RoutedEventArgs()),
            () => RecoverPcmWaveBanks_Click(this, new RoutedEventArgs(), false),
            () => RecoverPcmWaveBanks_Click(this, new RoutedEventArgs(), true),
            () => RepairXmaAudio_Click(this, new RoutedEventArgs()),
            RequestOperationCancellation,
            () => EffectsExtractorBox.Text, value => EffectsExtractorBox.Text = value,
            () => AudioFfmpegBox.Text, value => AudioFfmpegBox.Text = value,
            () => WaveBankDecoderBox.Text, value => WaveBankDecoderBox.Text = value)
        { Owner = this };
        _audioWindow.Closed += (_, _) => _audioWindow = null;
        _audioWindow.Show();
        Log("=== Audio Conversion window opened ===");
    }

    private ShaderRecoveryWindow? _shaderWindow;

    private void OpenShaderRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (_shaderWindow != null) { _shaderWindow.Activate(); return; }
        _shaderWindow = new ShaderRecoveryWindow(
            () => Selected().Count,
            () => RepairKnownShaders_Click(this, new RoutedEventArgs()),
            () => RecoverShaders_Click(this, new RoutedEventArgs()),
            () => ConvertXnbEffects_Click(this, new RoutedEventArgs()),
            () => PackageRecoveredShaders_Click(this, new RoutedEventArgs()),
            RequestOperationCancellation,
            () => (ShaderRecoveryRecurseBox.IsChecked == true, ShaderRecoveryOverwriteBox.IsChecked == true, ShaderDeployBox.IsChecked == true),
            (recurse, overwrite, deploy) => { ShaderRecoveryRecurseBox.IsChecked = recurse; ShaderRecoveryOverwriteBox.IsChecked = overwrite; ShaderDeployBox.IsChecked = deploy; },
            () => ShaderDecompilerBox.Text, value => ShaderDecompilerBox.Text = value,
            () => EffectsExtractorBox.Text, value => EffectsExtractorBox.Text = value,
            () => EffectsScriptBox.Text, value => EffectsScriptBox.Text = value)
        { Owner = this };
        _shaderWindow.Closed += (_, _) => _shaderWindow = null;
        _shaderWindow.Show();
        _shaderWindow.SetOperationState(
            _cts != null,
            _cts?.IsCancellationRequested == true);
        Log("=== Shader Recovery window opened ===");
    }

    private void ClearLog()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(ClearLog);
            return;
        }
        while (_pendingLog.TryDequeue(out _)) { }
        _clixmlBuffer.Clear();
        _inClixml = false;
        LogBox.Document.Blocks.Clear();
        _longestLogLineWidth = 0;
        UpdateLogPageWidth();
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e) => ClearLog();


    // Shared palette for shader recovery, MSBuild, XNA repair, and other tool output.
    // Keep formatting here rather than requiring every worker to know about WPF.
    private static readonly Brush LogNormal = MakeLogBrush(0xD6, 0xDE, 0xE9);
    private static readonly Brush LogHeading = MakeLogBrush(0x6B, 0xC7, 0xFF);
    private static readonly Brush LogScan = MakeLogBrush(0x58, 0xB9, 0xFF);
    private static readonly Brush LogCache = MakeLogBrush(0xA6, 0xAD, 0xBA);
    private static readonly Brush LogRecover = MakeLogBrush(0xC9, 0xA7, 0xFF);
    private static readonly Brush LogSuccess = MakeLogBrush(0x43, 0xD9, 0xB0);
    private static readonly Brush LogWarning = MakeLogBrush(0xF3, 0xC6, 0x6A);
    private static readonly Brush LogError = MakeLogBrush(0xFF, 0x70, 0x7A);
    private static readonly Brush LogSkip = MakeLogBrush(0xF4, 0xA2, 0x61);
    private const int MaxLogParagraphs = 10000;

    private static Brush MakeLogBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    // PowerShell redirects its information stream as CLIXML in some hosts.
    // Buffer complete XML documents rather than printing their serialized metadata.
    private readonly StringBuilder _clixmlBuffer = new();
    private bool _inClixml;
    private const int MaxClixmlLength = 2_000_000;

    // Render PowerShell information records without host metadata.
    private static IEnumerable<string> DecodeClixml(string xml)
    {
        System.Xml.Linq.XDocument? document = null;
        try { document = System.Xml.Linq.XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { }

        if (document?.Root == null)
        {
            yield return "[WARNING] Could not decode PowerShell console output.";
            yield break;
        }

        foreach (var entry in document.Root.Elements())
        {
            string? stream = (string?)entry.Attribute("S");
            string? value = null;
            if (entry.Name.LocalName == "S")
            {
                value = entry.Value;
            }
            else if (entry.Name.LocalName == "Obj" && stream == "information")
            {
                value = entry.Descendants().FirstOrDefault(e => e.Name.LocalName == "S" &&
                    (string?)e.Attribute("N") == "Message")?.Value
                    ?? entry.Elements().FirstOrDefault(e => e.Name.LocalName == "ToString")?.Value;
            }
            else if (entry.Name.LocalName == "Obj" &&
                     stream is "error" or "warning" or "verbose" or "debug" or "output")
            {
                value = entry.Elements().FirstOrDefault(e => e.Name.LocalName == "ToString")?.Value;
            }

            if (string.IsNullOrEmpty(value)) continue;
            string decoded = System.Text.RegularExpressions.Regex.Replace(value, @"_x([0-9a-fA-F]{4})_",
                match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString());
            foreach (string line in decoded.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                if (!string.IsNullOrWhiteSpace(line)) yield return line;
        }
    }
    private static string RepairDisplayName(string name)
    {
        string label = System.Text.RegularExpressions.Regex.Replace(name, "^(fix_|Repair-)", "");
        label = System.Text.RegularExpressions.Regex.Replace(label, "(?<=[a-z0-9])(?=[A-Z])", " ")
            .Replace('_', ' ');
        return System.Text.RegularExpressions.Regex.Replace(label, @"\bxna\b", "XNA",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private static bool IsEmptyRepairResult(string line) =>
        System.Text.RegularExpressions.Regex.IsMatch(line.Trim(),
            @"^(Fixed 0 (?:files?|file\(s\)|occurrences?|occurrence\(s\)|\([a-z0-9_]+\) occurrence\(s\)).*|DepthStencil fix complete: 0 files modified.*)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static (Brush Color, bool Bold) LogStyle(string message)
    {
        string s = message.TrimStart();
        if (s.Length == 0) return (LogNormal, false);
        // Repair log palette
        if (s.StartsWith("Repairing ", StringComparison.Ordinal)) return (LogHeading, true);
        if (s.StartsWith("Repair failed", StringComparison.Ordinal)) return (LogError, true);
        if (s.StartsWith("Repair complete", StringComparison.Ordinal)) return (LogSuccess, true);
        if (s.StartsWith("No changes", StringComparison.Ordinal) ||
            s.StartsWith("Backup saved", StringComparison.Ordinal)) return (LogCache, false);
        if (s.StartsWith("[FAILED]", StringComparison.Ordinal)) return (LogError, true);
        if (s.Contains("[GameLogger] UNHANDLED:", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Unhandled exception", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("---> System.", StringComparison.OrdinalIgnoreCase) ||
            (s.Contains("Exited with code ", StringComparison.OrdinalIgnoreCase) &&
             !s.EndsWith("Exited with code 0.", StringComparison.OrdinalIgnoreCase)))
            return (LogError, true);
        if (s.Contains("Exited with code 0.", StringComparison.OrdinalIgnoreCase))
            return (LogSuccess, true);
        if (s.Contains("[GameLogger] ASSEMBLY RESOLV", StringComparison.OrdinalIgnoreCase))
            return (LogCache, false);
        if (s.Contains("[GameLogger] FIRST CHANCE:", StringComparison.OrdinalIgnoreCase))
            return (LogWarning, false);
        if (s.Contains("[GameLogger]", StringComparison.OrdinalIgnoreCase))
            return (LogScan, false);
        if (s.Contains("[stderr]", StringComparison.OrdinalIgnoreCase))
            return (LogWarning, false);
        if (s.StartsWith("[FIXED]", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("[FOUND]", StringComparison.OrdinalIgnoreCase)) return (LogSuccess, true);
        if (s.StartsWith("[MISSING]", StringComparison.OrdinalIgnoreCase)) return (LogError, true);
        if (s.StartsWith("[WARNING]", StringComparison.OrdinalIgnoreCase)) return (LogWarning, true);
        if (s.StartsWith("[SUMMARY] DLL RECOVERY", StringComparison.OrdinalIgnoreCase)) return (LogHeading, true);

        if (s.Contains(" error CS", StringComparison.OrdinalIgnoreCase) ||
            s.Contains(" error MSB", StringComparison.OrdinalIgnoreCase) ||
            s.Contains(" error NETSDK", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("[ERROR]", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("FAILED", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("BUILD FAILED", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("fatal error", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("exception:", StringComparison.OrdinalIgnoreCase)) return (LogError, true);
        // XMA2 repair output: highlight outcomes without affecting other tool logs.
        if (s.StartsWith("REPAIRED:", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("OK:", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("XMA2 repair complete", StringComparison.OrdinalIgnoreCase) ||
            (s.StartsWith("SUMMARY:", StringComparison.OrdinalIgnoreCase) &&
             s.Contains("0 failed", StringComparison.OrdinalIgnoreCase))) return (LogSuccess, true);
        if (s.StartsWith("SUMMARY:", StringComparison.OrdinalIgnoreCase) &&
            !s.Contains("0 failed", StringComparison.OrdinalIgnoreCase)) return (LogWarning, true);
        if (s.StartsWith("PCM:", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("XMA2 Python:", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("XMA2 script:", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("XMA2_CONVERTER_", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("XMA2_SINGLE_SCRIPT:", StringComparison.OrdinalIgnoreCase)) return (LogScan, false);
        if (s.StartsWith("[SUCCESS]", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("[DONE]", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("PATCHED", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("BUILD SUCCEEDED", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("COMPILED", StringComparison.OrdinalIgnoreCase)) return (LogSuccess, true);
        if (s.StartsWith("===", StringComparison.Ordinal) || s.StartsWith("---", StringComparison.Ordinal) ||
            s.StartsWith("Build profile:", StringComparison.OrdinalIgnoreCase)) return (LogHeading, true);
        if (s.Contains(" warning ", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("[WARNING]", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("unsupported", StringComparison.OrdinalIgnoreCase)) return (LogWarning, false);
        if (s.StartsWith("[SKIP", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("SKIP", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("0 modified", StringComparison.OrdinalIgnoreCase)) return (LogSkip, false);
        if (s.Contains("[CACHE", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("cache hit", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("up-to-date", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("unchanged", StringComparison.OrdinalIgnoreCase)) return (LogCache, false);
        if (s.Contains("[RECOVER", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("[DECOMPILE]", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("[SHADER", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("FXBIN", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("HLSL", StringComparison.OrdinalIgnoreCase)) return (LogRecover, false);
        if (s.StartsWith("[SCAN", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("Scanning", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("Found ", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("DLL inventory:", StringComparison.OrdinalIgnoreCase)) return (LogScan, false);
        if (s.StartsWith("[REPAIR", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("[SDK REPAIR", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("backup:", StringComparison.OrdinalIgnoreCase)) return (LogSuccess, false);
        if (s.StartsWith("> ", StringComparison.Ordinal) ||
            s.Contains("dotnet build", StringComparison.OrdinalIgnoreCase)) return (LogHeading, false);
        return (LogNormal, false);
    }

    // Keep a short de-duplication window: PowerShell host, information and
    // pipeline streams can emit the same shader summary two or three times.
    // Never suppress errors/warnings or unrelated repeated game output.
    private readonly Dictionary<string, DateTime> _recentToolLogLines = new(StringComparer.Ordinal);
    private static readonly TimeSpan ToolLogDuplicateWindow = TimeSpan.FromSeconds(3);

    // PowerShell 5.1 sometimes emits Write-Host information-record metadata as
    // separate stdout lines: script path, DOMAIN\user, computer name.
    // Suppress only the metadata immediately following the known converter path.
    private int _shaderInformationMetadataRemaining;

    private bool IsPowerShellHostNoise(string value)
    {
        string s = value.Trim();
        if (s is "PSHOST" or "Write-Host" or "DarkYellow" or "DarkMagenta" or
                 "DarkGreen" or "DarkCyan" or "DarkBlue" or "DarkRed" or
                 "Yellow" or "Magenta" or "Cyan" or "Green" or "White" or
                 "Black" or "Gray" or "DarkGray" or "Blue" or "Red")
            return true;

        // The converter's own script path is not a diagnostic message.
        if (s.EndsWith(@"\Convert-XnbEffects.ps1", StringComparison.OrdinalIgnoreCase) &&
            Path.IsPathFullyQualified(s))
        {
            _shaderInformationMetadataRemaining = 2;
            return true;
        }

        if (_shaderInformationMetadataRemaining > 0)
        {
            // A Windows identity (DOMAIN\user) and then a single-word machine
            // name may follow. Do not discard any normal diagnostic output.
            bool identity = System.Text.RegularExpressions.Regex.IsMatch(s,
                @"^[^\\\s]+\\[^\\\s]+$");
            bool machine = System.Text.RegularExpressions.Regex.IsMatch(s,
                @"^[A-Za-z0-9][A-Za-z0-9_-]{0,62}$");
            if ((_shaderInformationMetadataRemaining == 2 && identity) ||
                (_shaderInformationMetadataRemaining == 1 && machine))
            {
                _shaderInformationMetadataRemaining--;
                return true;
            }
            _shaderInformationMetadataRemaining = 0;
        }
        return false;
    }

    private static bool IsRepeatedShaderSummary(string s) =>
        s.StartsWith("Scan:", StringComparison.OrdinalIgnoreCase) ||
        s.StartsWith("Extracted (", StringComparison.OrdinalIgnoreCase) ||
        s.StartsWith("Skipped (", StringComparison.OrdinalIgnoreCase) ||
        s.StartsWith("Reports:", StringComparison.OrdinalIgnoreCase);

    // Combine the three-line XNA redirector report into one compact, coloured row.
    private string? _pendingXnaAssembly;
    private readonly List<string> _pendingXnaReferences = new();
    private DateTime _pendingXnaSince;

    private void FlushPendingXna()
    {
        if (_pendingXnaAssembly == null) return;
        string assembly = _pendingXnaAssembly;
        string references = string.Join(", ", _pendingXnaReferences);
        _pendingXnaAssembly = null;
        _pendingXnaReferences.Clear();
        AppendXnaSummary(assembly, references, null);
    }

    private double _longestLogLineWidth;

    private void UpdateLogPageWidth()
    {
        double viewport = Math.Max(1, LogBox.ActualWidth - LogBox.Padding.Left -
            LogBox.Padding.Right - SystemParameters.VerticalScrollBarWidth - 4);
        LogBox.Document.PageWidth = Math.Min(1000000, Math.Max(viewport, _longestLogLineWidth + 24));
    }

    private void MeasureLogParagraph(Paragraph paragraph)
    {
        double width = 0;
        double dpi = VisualTreeHelper.GetDpi(LogBox).PixelsPerDip;
        foreach (var run in paragraph.Inlines.OfType<Run>())
        {
            var text = new FormattedText(run.Text.Replace("\t", "        "),
                System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(LogBox.FontFamily, LogBox.FontStyle, run.FontWeight, LogBox.FontStretch),
                LogBox.FontSize, Brushes.White, dpi);
            width += text.WidthIncludingTrailingWhitespace;
        }
        if (width > _longestLogLineWidth)
        {
            _longestLogLineWidth = width;
            UpdateLogPageWidth();
        }
    }

    private void AppendXnaSummary(string assembly, string references, string? outcome)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0), LineHeight = 16 };
        void Add(string value, Brush brush, bool strong = false)
        {
            var run = new Run(value) { Foreground = brush };
            if (strong) run.FontWeight = FontWeights.SemiBold;
            paragraph.Inlines.Add(run);
        }
        Add(assembly, LogHeading, true);
        if (references.Length > 0) Add("  |  " + references, LogScan);
        if (!string.IsNullOrEmpty(outcome))
        {
            bool passed = outcome.Contains("passed", StringComparison.OrdinalIgnoreCase);
            Add("  |  " + outcome, passed ? LogSuccess : LogWarning, true);
        }
        MeasureLogParagraph(paragraph);
        LogBox.Document.Blocks.Add(paragraph);
        _shaderWindow?.AppendLog(assembly + (references.Length > 0 ? " | " + references : "") +
            (outcome == null ? "" : " | " + outcome));
    }

    private static string ShortXnaReference(string reference)
    {
        string name = reference.Trim().Split(',')[0];
        const string prefix = "Microsoft.Xna.Framework";
        if (name.Equals(prefix, StringComparison.OrdinalIgnoreCase)) name = "XNA.Core";
        else if (name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)) name = "XNA." + name[(prefix.Length + 1)..];
        var version = System.Text.RegularExpressions.Regex.Match(reference, @"Version\s*=\s*([0-9.]+)");
        return version.Success ? $"{name} {version.Groups[1].Value}" : name;
    }

    private bool TryAppendCompactXna(string line)
    {
        string trimmed = line.Trim();
        var header = System.Text.RegularExpressions.Regex.Match(trimmed,
            @"^\[(?<name>[^\]]+\.dll)\] XNA references:\s*(?<count>\d+)\s*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (header.Success)
        {
            FlushPendingXna();
            _pendingXnaAssembly = "[" + header.Groups["name"].Value + "]";
            _pendingXnaSince = DateTime.UtcNow;
            if (header.Groups["count"].Value == "0") FlushPendingXna();
            return true;
        }
        if (_pendingXnaAssembly == null) return false;
        if (trimmed.StartsWith("Microsoft.Xna.Framework", StringComparison.OrdinalIgnoreCase))
        {
            _pendingXnaReferences.Add(ShortXnaReference(trimmed));
            return true;
        }
        if (trimmed.StartsWith("Type-level verification", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("SKIPPED:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("FAILED:", StringComparison.OrdinalIgnoreCase))
        {
            string assembly = _pendingXnaAssembly;
            string refs = string.Join(", ", _pendingXnaReferences);
            _pendingXnaAssembly = null;
            _pendingXnaReferences.Clear();
            AppendXnaSummary(assembly, refs, trimmed.Replace("Type-level verification passed", "Verified types"));
            return true;
        }
        FlushPendingXna();
        return false;
    }

    private void AppendStyledLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || IsPowerShellHostNoise(line)) return;
        if (TryAppendCompactXna(line)) return;
        string trimmed = line.Trim();
        if (IsRepeatedShaderSummary(trimmed))
        {
            DateTime now = DateTime.UtcNow;
            if (_recentToolLogLines.TryGetValue(trimmed, out var last) &&
                now - last < ToolLogDuplicateWindow)
                return;
            _recentToolLogLines[trimmed] = now;
            if (_recentToolLogLines.Count > 128)
            {
                foreach (var key in _recentToolLogLines.Where(p => now - p.Value > ToolLogDuplicateWindow)
                             .Select(p => p.Key).ToArray())
                    _recentToolLogLines.Remove(key);
            }
        }
        _shaderWindow?.AppendLog(line);
        var (color, bold) = LogStyle(line);
        var run = new Run(line) { Foreground = color };
        if (bold) run.FontWeight = FontWeights.SemiBold;
        var paragraph = new Paragraph(run) { Margin = new Thickness(0), LineHeight = 16 };
        MeasureLogParagraph(paragraph);
        LogBox.Document.Blocks.Add(paragraph);
    }

    private void FlushLog()
    {
        var document = LogBox.Document;
        int processed = 0, characters = 0;
        while (processed < 200 && characters < 32768 && _pendingLog.TryDequeue(out string? message))
        {
            foreach (string line in message.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("#< CLIXML", StringComparison.OrdinalIgnoreCase))
                {
                    // The header can arrive before ordinary stdout. Wait for the XML itself.
                    int start = line.IndexOf("<Objs", StringComparison.OrdinalIgnoreCase);
                    if (start < 0) continue;
                    _inClixml = true;
                    _clixmlBuffer.Clear();
                    _clixmlBuffer.Append(line[start..]);
                }
                else if (_inClixml) _clixmlBuffer.AppendLine(line);
                else if (trimmed.StartsWith("<Objs", StringComparison.OrdinalIgnoreCase))
                {
                    _inClixml = true;
                    _clixmlBuffer.Clear();
                    _clixmlBuffer.AppendLine(line);
                }
                else { AppendStyledLog(line); continue; }

                string buffered = _clixmlBuffer.ToString();
                int end = buffered.IndexOf("</Objs>", StringComparison.OrdinalIgnoreCase);
                if (end >= 0)
                {
                    string xml = buffered[..(end + "</Objs>".Length)];
                    foreach (string decoded in DecodeClixml(xml)) AppendStyledLog(decoded);
                    string remaining = buffered[(end + "</Objs>".Length)..].Trim();
                    if (remaining.Length > 0) AppendStyledLog(remaining);
                    _clixmlBuffer.Clear(); _inClixml = false;
                }
                else if (_clixmlBuffer.Length > MaxClixmlLength)
                {
                    AppendStyledLog("[WARNING] PowerShell CLIXML exceeded size limit; discarded.");
                    _clixmlBuffer.Clear(); _inClixml = false;
                }
            }
            processed++;
            characters += message.Length;
        }
        if (_pendingXnaAssembly != null && _pendingLog.IsEmpty &&
            DateTime.UtcNow - _pendingXnaSince > TimeSpan.FromSeconds(1)) FlushPendingXna();
        if (processed == 0) return;
        if (document.Blocks.Count > MaxLogParagraphs)
        {
            int remove = document.Blocks.Count - MaxLogParagraphs;
            while (remove-- > 0 && document.Blocks.FirstBlock != null)
                document.Blocks.Remove(document.Blocks.FirstBlock);
        }
        LogBox.ScrollToEnd();
    }
    private async void Scan(bool force = false, bool startup = false, bool newOnly = false)
    {
        if (_cts != null || _manualScanRunning) { Log("Cannot rescan while an operation is running."); return; }
        string root = RootBox.Text.Trim();
        newOnly &= string.Equals(root, _displayedArchive, StringComparison.OrdinalIgnoreCase);
        if (newOnly && _scanCts != null)
        {
            Log("Wait for the current project scan to finish.");
            return;
        }
        // A new scan supersedes the old one. Its completion handler cannot update
        // the grid because every update checks the current scan identity.
        _scanCts?.Cancel();
        using var scan = new CancellationTokenSource();
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _scanCts = scan;
        _scanFinished = finished;
        _manualScanRunning = force || newOnly;
        if (_manualScanRunning) SetOperationUiLocked(true);
        string scanCache = Path.Combine(Path.GetDirectoryName(LibraryStorage.SettingsPath)!, "project-scan-v1");
        if (startup)
        {
            try
            {
                var snapshot = ProjectScanner.LoadCached(root, scanCache);
                if (snapshot.Count > 0)
                {
                    var selectedPaths = Selected().Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    _projects.Clear();
                    foreach (var item in snapshot)
                    {
                        _projectStatuses.Track(item);
                        _projects.Add(item);
                        if (selectedPaths.Contains(item.Path)) ProjectsGrid.SelectedItems.Add(item);
                    }
                    RefreshGameLoggerBadges();
                    _displayedArchive = root;
                    FolderScanStatus.Text = $"Loaded {_projects.Count:N0} cached projects";
                    Log($"Project scan: loaded {_projects.Count} cached projects.");
                    _scanCts = null;
                    _scanFinished = null;
                    finished.TrySetResult(true);
                    await RefreshSolutionMembershipAsync(true);
                    return;
                }
                else _projects.Clear();
            }
            catch (Exception ex) { _projects.Clear(); Log("Project cache unavailable: " + ex.Message); }
        }
        else if (force) Log("Project scan: forced full refresh.");
        if (!string.Equals(root, _displayedArchive, StringComparison.OrdinalIgnoreCase))
            _projects.Clear();
        var knownProjects = newOnly
            ? _projects.Select(project => project.Path).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        FolderScanProgress.IsIndeterminate=true; FolderScanProgress.Value=0; CancelScanButton.IsEnabled=true;
        FolderScanStatus.Text = newOnly ? "Looking for New Projects…" : "Scanning Folders…";
        var progress=new Progress<ProjectScanProgress>(p=> {
            if (_scanCts != scan || scan.IsCancellationRequested) return;
            FolderScanProgress.IsIndeterminate=p.Discovering;
            FolderScanProgress.Maximum=Math.Max(1,p.TotalFolders); FolderScanProgress.Value=p.FoldersScanned;
            FolderScanStatus.Text = newOnly
                ? $"Looking for New Projects… {p.FoldersScanned:N0} Folders · {p.ProjectsFound:N0} New"
                : p.Discovering ? $"Refreshing Folders… {p.FoldersScanned:N0} Scanned · {p.ProjectsFound:N0} Projects" : $"Scanning Folders: {p.FoldersScanned:N0} / {p.TotalFolders:N0} · {p.ProjectsFound:N0} Projects";
            FolderScanStatus.ToolTip=p.Folder;
        });
        try
        {
            var projects=await Task.Run(()=>ProjectScanner.Scan(root, scan.Token, progress, scanCache, force, knownProjects));
            if (_scanCts != scan || scan.IsCancellationRequested) return;
            var selectedPaths = Selected().Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!newOnly) _projects.Clear();
            _displayedArchive = root;
            foreach (var project in projects)
            {
                _projectStatuses.Track(project);
                _projects.Add(project);
                if (selectedPaths.Contains(project.Path)) ProjectsGrid.SelectedItems.Add(project);
            }
            RefreshGameLoggerBadges();
            await RefreshSolutionMembershipAsync(true);
            if (_scanCts != scan || scan.IsCancellationRequested) return;
            FolderScanProgress.IsIndeterminate = false;
            FolderScanProgress.Value = FolderScanProgress.Maximum;
            FolderScanStatus.Text = newOnly
                ? $"{projects.Count:N0} New Projects Added"
                : $"Scan Complete · {_projects.Count:N0} Projects";
            Log(FolderScanStatus.Text);
        }
        catch (OperationCanceledException) { if (_scanCts == scan) FolderScanStatus.Text="Scan Cancelled"; }
        catch (Exception ex) { if (_scanCts == scan) { FolderScanStatus.Text="Scan Failed: "+ex.Message; Log(FolderScanStatus.Text); } }
        finally
        {
            if (_scanCts == scan)
            {
                _scanCts = null;
                _scanFinished = null;
                FolderScanProgress.IsIndeterminate = false;
                CancelScanButton.IsEnabled = false;
                if (_manualScanRunning)
                {
                    _manualScanRunning = false;
                    SetOperationUiLocked(false);
            _shaderWindow?.SetOperationState(false);
                }
            }
            finished.TrySetResult(true);
        }
    }
    private void GameSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (ProjectsGrid?.ItemsSource != null)
            System.Windows.Data.CollectionViewSource.GetDefaultView(_projects).Refresh();
    }
    private void ClearGameSearch_Click(object sender, RoutedEventArgs e) { GameSearchBox.Clear(); GameSearchBox.Focus(); }
    private void GameSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape) { GameSearchBox.Clear(); e.Handled = true; }
        else if (e.Key == System.Windows.Input.Key.Enter && ProjectsGrid.Items.Count > 0) {
            ProjectsGrid.SelectedItems.Clear(); ProjectsGrid.SelectedItem = ProjectsGrid.Items[0];
            ProjectsGrid.ScrollIntoView(ProjectsGrid.SelectedItem); ProjectsGrid.Focus(); e.Handled = true;
        }
    }
    private void CancelScan_Click(object sender, RoutedEventArgs e) => _scanCts?.Cancel();
    private void Scan_Click(object sender, RoutedEventArgs e) => Scan((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0);

    private void ScanNewProjects_Click(object sender, RoutedEventArgs e) => Scan(newOnly: true);

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private async void FullShutdown_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
            await app.ExitAsync();
    }

    private void RefreshGameLoggerBadges()
    {
        string archive = RootBox.Text.Trim();
        string core = Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!;
        bool source = File.Exists(Path.Combine(core, "Shared", "GameLogger.cs"));
        bool importFile = File.Exists(Path.Combine(archive, "GameLogger.targets"));
        bool imported = false;
        try
        {
            string targets = Path.Combine(archive, "Directory.Build.targets");
            imported = File.Exists(targets) && File.ReadAllText(targets).Contains("GameLogger.targets", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        foreach (var game in _projects)
        {
            string folder = Path.GetDirectoryName(game.Path) ?? "";
            game.GameLoggerStatus = File.Exists(Path.Combine(folder, "GameLogger.cs")) ? "Local source" :
                source && importFile && imported ? "Configured" :
                source || importFile || imported ? "Incomplete" : "Not configured";
        }
    }

    private async void RemoveGameLoggerButton_Click(object sender, RoutedEventArgs e)
    {
        string archive = RootBox.Text.Trim();
        if (MessageBox.Show(this,
            "Disable the shared GameLogger integration for this archive?\n\n" +
            "A backup of Directory.Build.targets will be created. Shared source and existing game binaries will be preserved. Rebuild games to apply the change.",
            "Remove GameLogger", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        string script = _storage.ScriptPath("Remove-GameLogger.ps1");
        if (!File.Exists(script)) { Log("Script not found: " + script); return; }
        await ExecuteAsync(async token => {
            int code = await ProcessRunner.RunAsync("powershell.exe",
                ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-Archive", archive],
                archive, Log, token);
            Log(code == 0 ? "GameLogger integration disabled. Rebuild affected games." : $"GameLogger removal failed ({code}).");
        });
        RefreshGameLoggerBadges();
    }

    private async void InstallGameLoggerButton_Click(object sender, RoutedEventArgs e)
    {
        string script=_storage.ScriptPath("Install-GameLogger.ps1");
        if(!File.Exists(script)) { Log("Script not found: "+script); return; }
        string core=Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!;
        string archive=RootBox.Text.Trim();
        await ExecuteAsync(async token => {
            int code=await ProcessRunner.RunAsync("powershell.exe",
                ["-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",script,"-Root",core,"-Archive",archive],
                core,Log,token);
            Log(code==0 ? "Game logger installed. Rebuild games to include direct-launch console capture." : $"Game logger installation failed ({code}).");
            Dispatcher.Invoke(RefreshGameLoggerBadges);
        });
    }

    private void ProjectCleanup_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null || _torrentWindow != null) { Log("Finish builds and close torrent sharing before cleaning archive projects."); return; }
        var window = new ProjectCleanupWindow(RootBox.Text.Trim()) { Owner = this };
        window.ShowDialog();
        if (window.Changed) Scan();
    }

    private void Storage_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null || _torrentWindow != null) { Log("Finish builds and close torrent sharing before changing storage folders."); return; }
        _storage.Archive = RootBox.Text.Trim();
        var window = new StorageWindow(_storage) { Owner = this };
        if (window.ShowDialog() == true) { RootBox.Text = _storage.Archive; UpdateSolutionLabel(); UpdateZxBoxStatus(); Scan(); }
    }

    private PortableGamesWindow? _playableGames;
    private void PlayableGames_Click(object sender, RoutedEventArgs e)
    {
        if (_playableGames != null) { _playableGames.Activate(); return; }
        _playableGames = new PortableGamesWindow(_storage, selection => OpenTorrentManager().OpenShare(1, selection), Log) { Owner=this };
        _playableGames.Closed += (_,_) => _playableGames=null;
        _playableGames.Show();
    }
    private void TorrentCatalogue_Click(object sender, RoutedEventArgs e)
    {
        OpenTorrentManager();
    }

    private TorrentWindow OpenTorrentManager(bool show = true)
    {
        if (_torrentWindow != null) { if(show) { _torrentWindow.Show(); if(_torrentWindow.WindowState==WindowState.Minimized)_torrentWindow.WindowState=WindowState.Normal; _torrentWindow.Activate(); } return _torrentWindow; }
        string root = Path.GetFullPath(RootBox.Text.Trim());
        string? folder = Selected().FirstOrDefault() is { } project ? Path.GetDirectoryName(Path.GetFullPath(project.Path)) : null;
        string prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        if (folder != null && folder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            folder = Path.Combine(root, Path.GetRelativePath(root, folder).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0]);
        _storage.Archive = root;
        _torrentWindow = new TorrentWindow(root, folder, _storage.TorrentCache, _storage.Games, Selected().FirstOrDefault() is { } chosen ? _storage.GameFolder(chosen.Path) : null, (Application.Current as App)?.Torrents) { Owner = this };
        _torrentWindow.ProjectInstalled += archive => { RootBox.Text = archive; Scan(); };
        _torrentWindow.StatusChanged += UpdateTorrentStatus;
        _torrentWindow.ProjectSelected += project => SelectTorrentGame(project.FolderName, project.Name);
        _torrentWindow.Closed += (_, _) => { _torrentWindow = null; StopTorrentsButton.IsEnabled=false; };
        StopTorrentsButton.IsEnabled=true;
        if(show)_torrentWindow.Show();
        return _torrentWindow;
    }

    private void UpdateTorrentStatus(TorrentStatusSnapshot snapshot)
    {
        TorrentSummary.Text=snapshot.Summary;
        TorrentActivity.Text=snapshot.Activity;
        TorrentActivity.ToolTip=snapshot.Activity;
        string? selectedHash = (TorrentTransfersGrid.SelectedItem as TorrentStatus)?.InfoHash;
        _refreshingTorrents = true;
        try {
            TorrentTransfersGrid.ItemsSource = snapshot.Transfers;
            if (!string.IsNullOrEmpty(selectedHash))
                TorrentTransfersGrid.SelectedItem = snapshot.Transfers.FirstOrDefault(t => t.InfoHash == selectedHash);
        }
        finally { _refreshingTorrents = false; }
    }
    private void TorrentTransfersGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingTorrents && e.AddedItems.Count > 0 && TorrentTransfersGrid.SelectedItem is TorrentStatus transfer)
            SelectTorrentGame(transfer.FolderName, transfer.Name);
    }

    private void SelectTorrentGame(string folderName, string name)
    {
        // Prefer the package folder (including hashed playable-game folders) over a title match.
        var matches = string.IsNullOrWhiteSpace(folderName) ? Array.Empty<GameProject>() : _projects.Where(p =>
            string.Equals(Path.GetRelativePath(RootBox.Text.Trim(), p.Path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0], folderName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(_storage.GameFolder(p.Path)), folderName, StringComparison.OrdinalIgnoreCase)).ToArray();
        var project = matches.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? (matches.Length == 1 ? matches[0] : null);
        if (project == null && matches.Length == 0) {
            var named = _projects.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (named.Length == 1) project = named[0];
        }
        if (project == null) return;
        if (!ProjectsGrid.Items.Contains(project)) GameSearchBox.Clear();
        ProjectsGrid.SelectedItems.Clear();
        ProjectsGrid.SelectedItem = project;
        ProjectsGrid.ScrollIntoView(project);
    }
    private void ViewTorrents_Click(object sender, RoutedEventArgs e) => OutputTabs.SelectedIndex=1;
    private async void StartTorrents_Click(object sender, RoutedEventArgs e)
    {
        StartTorrentsButton.IsEnabled=false;
        OutputTabs.SelectedIndex=1;
        try
        {
            var manager=OpenTorrentManager(show:false);
            if(await manager.StartSavedTorrentsAsync()==0)OpenTorrentManager();
        }
        catch(Exception error) { TorrentActivity.Text=error.GetBaseException().Message;Log(error.GetBaseException().Message); }
        finally { StartTorrentsButton.IsEnabled=true; }
    }
    private async void StopTorrents_Click(object sender, RoutedEventArgs e)
    {
        if(Application.Current is App {BackgroundSeeding:true} app)
        {
            StopTorrentsButton.IsEnabled=false;
            await app.StopBackgroundSeedingAsync();
        }
        if (_torrentWindow == null) return;
        StopTorrentsButton.IsEnabled=false;
        await _torrentWindow.ShutdownAsync();
    }
    private void ShareSource_Click(object sender, RoutedEventArgs e) => ShareSelected(0);
    private void ShareGame_Click(object sender, RoutedEventArgs e) => ShareSelected(1);
    private void ShareBoth_Click(object sender, RoutedEventArgs e) => ShareSelected(2);
    private void ShareSelected(int kind)
    {
        try
        {
            var project=Selected().FirstOrDefault() ?? throw new InvalidOperationException("Select a game project to share first.");
            if (_cts != null) throw new InvalidOperationException("Wait for the current build to finish before sharing a snapshot.");
            var selection=ShareSelection.ForProject(RootBox.Text.Trim(),project.Path,_storage);
            OutputTabs.SelectedIndex=1;
            OpenTorrentManager().OpenShare(kind,selection);
        }
        catch (Exception error) { MessageBox.Show(this,error.Message,"Share Project",MessageBoxButton.OK,MessageBoxImage.Information); }
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if(Application.Current is App {BackgroundSeeding:true}) {e.Cancel=true;Hide();return;}
        _scanCts?.Cancel();
        if (_torrentWindow == null) return;
        e.Cancel = true;
        if (_torrentShutdown) return;
        _torrentShutdown = true;
        await _torrentWindow.ShutdownAsync();
        Close();
    }

    private List<string> GameBuildPropertyArguments(string projectPath, string configuration, string platform,
        string framework, string runtime, IEnumerable<string> profileArguments)
    {
        var arguments = new List<string>(_storage.BuildArguments(projectPath))
        {
            $"-p:Configuration={configuration}",
            $"-p:Platform={platform}",
            $"-p:PlatformTarget={platform}"
        };
        arguments.AddRange(profileArguments);
        if (!string.IsNullOrWhiteSpace(framework)) arguments.Add($"-p:TargetFramework={framework}");
        if (!string.IsNullOrWhiteSpace(runtime)) arguments.Add($"-p:RuntimeIdentifier={runtime}");
        if (!string.IsNullOrWhiteSpace(DefineConstantsBox.Text))
            arguments.Add($"-p:DefineConstants={DefineConstantsBox.Text.Trim().Replace(";", "%3B")}");
        return arguments.Select(EscapeMsbuildPropertyArgument).ToList();
    }

    private static async Task<string> EvaluateGameAssemblyNameAsync(string engine, bool useVs, string projectPath,
        string workingDirectory, IEnumerable<string> properties, CancellationToken token)
    {
        var arguments = new List<string>();
        if (!useVs) arguments.Add("msbuild");
        arguments.AddRange([projectPath, "-nologo", "-getProperty:AssemblyName,TargetName"]);
        arguments.AddRange(properties);
        var output = new ConcurrentQueue<string>();
        int exit = await ProcessRunner.RunAsync(engine, arguments, workingDirectory, line => output.Enqueue(line), token);
        string result = string.Join(Environment.NewLine, output);
        int start = result.IndexOf('{');
        int end = result.LastIndexOf('}');
        if (exit != 0 || start < 0 || end <= start)
            throw new InvalidOperationException($"MSBuild could not evaluate AssemblyName (exit {exit}). {result.Trim()}");

        using var document = System.Text.Json.JsonDocument.Parse(result[start..(end + 1)]);
        string? assemblyName = document.RootElement.GetProperty("Properties").GetProperty("AssemblyName").GetString();
        if (string.IsNullOrWhiteSpace(assemblyName) || assemblyName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException($"MSBuild returned an invalid AssemblyName for {projectPath}.");
        return assemblyName;
    }

    private async void RunGameButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null || _manualScanRunning)
        {
            Log("Wait for the current operation before launching a game.");
            return;
        }
        var project = Selected().FirstOrDefault();
        if (project is null)
        {
            MessageBox.Show("Please select a game first.", "Run Game",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string? gameDirectory = Path.GetDirectoryName(project.Path);
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            MessageBox.Show($"Project directory not found: {gameDirectory}", "Run Game",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Pick among known executable projects sharing this game directory.
        var availableBuilds = _projects.Append(project)
            .Where(candidate => string.Equals(Path.GetDirectoryName(candidate.Path), gameDirectory,
                StringComparison.OrdinalIgnoreCase) &&
                candidate.Path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(candidate.Path))
            .DistinctBy(candidate => Path.GetFullPath(candidate.Path), StringComparer.OrdinalIgnoreCase)
            .Select(candidate => (Project: candidate, Output: _storage.GameFolder(candidate.Path)))
            .Where(candidate => Services.MultiExeBuildPicker.HasDeployment(candidate.Output))
            .OrderBy(candidate => candidate.Project.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Project.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (availableBuilds.Count > 1)
        {
            var choice = Services.MultiExeBuildPicker.Choose(this, availableBuilds
                .Select(candidate => new Services.MultiExeBuildPicker.Build(
                    candidate.Project.Path, candidate.Output)).ToArray(), project.Path);
            if (choice is null) return;
            project = availableBuilds.First(candidate => string.Equals(candidate.Project.Path,
                choice.ProjectPath, StringComparison.OrdinalIgnoreCase)).Project;
        }

        string binDirectory = _storage.GameFolder(project.Path);
        if (!Directory.Exists(binDirectory)) binDirectory = Path.Combine(gameDirectory, "bin");
        if (!Directory.Exists(binDirectory))
        {
            MessageBox.Show($"No build output found in:\n{binDirectory}\nBuild the game first.",
                "Run Game", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string projectPath = Path.GetFullPath(project.Path);
        if (!_activeGameProjects.Add(projectPath))
        {
            Log($"{project.Name} is already launching or running.");
            return;
        }

        try
        {
            string configuration = Value(ConfigBox);
            string platform = Value(TargetBox);
            string runtime = CompatibleRuntimeIdentifier(platform, RuntimeBox.Text);
            string framework = FrameworkBox.Text.Trim();
            string core = Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!;
            var profile = GameBuildProfiles.Prepare(project.Path, Value(GameFrameworkBox), Value(NetworkBackendBox),
                Value(MonoGamePlatformBox), MonoGameVersionBox.Text.Trim(), core, _storage.BuildCache);
            bool useVs = UseVsBox.IsChecked == true;
            string engine = useVs ? MsbuildPathBox.Text.Trim() : "dotnet";
            string evaluationDirectory = useVs ? gameDirectory : _storage.SdkWorkingDirectory(project.Path);
            var properties = GameBuildPropertyArguments(project.Path, configuration, platform, framework, runtime, profile.Arguments);
            string assemblyName = await EvaluateGameAssemblyNameAsync(engine, useVs, project.Path,
                evaluationDirectory, properties, CancellationToken.None);

            // A playable deployment may lag behind the last compiled bin output.
            // Synchronize the game's managed entry assembly before choosing the launch EXE.
            // Do not touch Content, native libraries, or other dependencies here.
            if (Path.GetFullPath(binDirectory).TrimEnd(Path.DirectorySeparatorChar)
                .Equals(Path.GetFullPath(_storage.GameFolder(project.Path)).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                SynchronizeGameEntryAssembly(project.Path, binDirectory, assemblyName,
                    configuration, platform, framework, Log);
            }

            var executables = Directory.EnumerateFiles(binDirectory, "*.exe", SearchOption.AllDirectories)
                .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(part => part.Equals("ref", StringComparison.OrdinalIgnoreCase) ||
                                 part.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                .Where(path => Path.GetFileNameWithoutExtension(path).Equals(assemblyName, StringComparison.OrdinalIgnoreCase))
                .Select(path => new
                {
                    Path = path,
                    Parts = Path.GetRelativePath(binDirectory, path)
                        .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Modified = File.GetLastWriteTimeUtc(path)
                })
                .Select(item => new
                {
                    item.Path,
                    item.Modified,
                    Score =
                        (item.Parts.Any(part => part.Equals(configuration, StringComparison.OrdinalIgnoreCase)) ? 100 : 0) +
                        (item.Parts.Any(part => part.Equals(platform, StringComparison.OrdinalIgnoreCase)) ? 50 : 0) +
                        (string.IsNullOrWhiteSpace(runtime) || item.Parts.Any(part => part.Equals(runtime, StringComparison.OrdinalIgnoreCase)) ? 25 : 0) +
                        (string.IsNullOrWhiteSpace(framework) || item.Parts.Any(part => part.Equals(framework, StringComparison.OrdinalIgnoreCase)) ? 25 : 0) -
                        (item.Parts.Any(part => part.Equals("x86", StringComparison.OrdinalIgnoreCase) ||
                                                part.Equals("win-x86", StringComparison.OrdinalIgnoreCase)) &&
                         platform.Equals("x64", StringComparison.OrdinalIgnoreCase) ? 200 : 0) -
                        (item.Parts.Any(part => part.Equals("x64", StringComparison.OrdinalIgnoreCase) ||
                                                part.Equals("win-x64", StringComparison.OrdinalIgnoreCase)) &&
                         platform.Equals("x86", StringComparison.OrdinalIgnoreCase) ? 200 : 0)
                })
                .OrderByDescending(item => item.Score)
                .ThenByDescending(item => item.Modified)
                .ToList();

            if (executables.Count == 0)
            {
                Log($"No executable matching {assemblyName}.exe found under {binDirectory}");
                MessageBox.Show($"No executable for '{project.Name}' found in:\n{binDirectory}\n\nBuild the game first, or check its AssemblyName and output directory.",
                    "Run Game", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string executable = Path.GetFullPath(executables[0].Path);
            string launchDirectory = Path.GetDirectoryName(executable)!;
            string contentDirectory = Path.Combine(launchDirectory, "Content");
            string sunBurnDeployment = Path.Combine(contentDirectory, "SunBurn-Deploy.xnb");
            Log($"=== Running {project.Name} ===");
            Log($"Executable: {executable}");
            Log($"[LAUNCH] Expected working directory: {launchDirectory}");
            Log($"[LAUNCH] Expected content directory: {contentDirectory}");
            Log($"[LAUNCH] Content directory exists: {Directory.Exists(contentDirectory)}");
            Log($"[LAUNCH] SunBurn deployment file exists: {File.Exists(sunBurnDeployment)}");
            if (File.Exists(sunBurnDeployment))
                Log($"[LAUNCH] SunBurn deployment size: {new FileInfo(sunBurnDeployment).Length} bytes");
            Log("[LAUNCH] Actual child working directory is controlled by GameProcessLauncher.Start().");
            OutputTabs.SelectedIndex=0;
            SetDllPipelineForGame(project, 4, "Running", "Game launched; waiting for exit");
            var seenAssemblyProbes = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            int repeatedAssemblyProbes = 0;
            void LogGameOutput(string line)
            {
                if (line.Contains("[GameLogger] ASSEMBLY RESOLV", StringComparison.Ordinal) &&
                    !seenAssemblyProbes.TryAdd(line, 0))
                {
                    System.Threading.Interlocked.Increment(ref repeatedAssemblyProbes);
                    return;
                }
                Log(line);
            }

            var launch = GameProcessLauncher.Start(executable, GameProcessLauncher.DefaultLogDirectory, LogGameOutput);
            project.Status = $"In progress: Game running (PID {launch.ProcessId}); log: {launch.LogPath}";
            int exitCode = await launch.Completion;
            int repeatCount = System.Threading.Volatile.Read(ref repeatedAssemblyProbes);
            if (repeatCount > 0)
                Log($"[GameLogger] {repeatCount} repeated assembly lookup messages hidden in Build Manager.");
            SetDllPipelineForGame(project, 4, exitCode == 0 ? "Exited normally" : "Crashed",
                $"Game exited with code {exitCode}; runtime log: {launch.LogPath}");
            project.Status = exitCode == 0 ? "Game exited normally (exit 0)"
                : $"Game exited with error {exitCode}; log: {launch.LogPath}";
        }
        catch (Exception ex)
        {
            SetDllPipelineForGame(project, 4, "Failed", ex.GetBaseException().Message);
            project.Status = $"Game launch failed: {ex.GetBaseException().Message}";
            Log($"Game launch failed: {ex}");
            MessageBox.Show(ex.ToString(), "Game Launch Failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _activeGameProjects.Remove(projectPath);
        }
    }

    // Run Game deploy guard: keep the managed game DLL and launcher in sync with the
    // selected build, without recursively copying Content or native runtime files.
    private static void SynchronizeGameEntryAssembly(string projectPath, string destination,
        string assemblyName, string configuration, string platform, string framework,
        Action<string> log)
    {
        string projectDirectory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        string gameRoot = projectDirectory;
        string? parent = Path.GetDirectoryName(projectDirectory);
        if (parent != null && Directory.Exists(Path.Combine(parent, "bin")) &&
            !Directory.Exists(Path.Combine(projectDirectory, "bin"))) gameRoot = parent;
        string buildBin = Path.Combine(gameRoot, "bin");
        if (!Directory.Exists(buildBin)) { log("[LAUNCH] No local bin output; using deployed files."); return; }

        string destDll = Path.Combine(destination, assemblyName + ".dll");
        string destExe = Path.Combine(destination, assemblyName + ".exe");
        if (!File.Exists(destDll) || !File.Exists(destExe))
        {
            log("[LAUNCH] Entry assembly not present in playable deployment; skipping synchronization.");
            return;
        }

        var candidates = Directory.EnumerateFiles(buildBin, assemblyName + ".dll", SearchOption.AllDirectories)
            .Where(p => !Path.GetRelativePath(buildBin, p)
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(x => x.Equals("ref", StringComparison.OrdinalIgnoreCase) ||
                          x.Equals("obj", StringComparison.OrdinalIgnoreCase)))
            .Where(p => File.Exists(Path.Combine(Path.GetDirectoryName(p)!, assemblyName + ".exe")))
            .Select(p => new {
                Dll = p,
                Folder = Path.GetDirectoryName(p)!,
                Parts = Path.GetRelativePath(buildBin, p).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            })
            .Where(x => x.Parts.Any(v => v.Equals(configuration, StringComparison.OrdinalIgnoreCase)) &&
                        x.Parts.Any(v => v.Equals(platform, StringComparison.OrdinalIgnoreCase)) &&
                        (string.IsNullOrWhiteSpace(framework) ||
                         x.Parts.Any(v => v.Equals(framework, StringComparison.OrdinalIgnoreCase))))
            .OrderByDescending(x => File.GetLastWriteTimeUtc(x.Dll))
            .ToList();
        if (candidates.Count == 0)
        {
            log($"[LAUNCH] No matching {configuration}/{platform}/{framework} build found; deployment unchanged.");
            return;
        }

        string sourceDirectory = candidates[0].Folder;
        string sourceDll = candidates[0].Dll;
        // Compare content before timestamps: copying files can change timestamps
        // without changing the assembly. Do not overwrite a newer deployment.
        static string Hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        var updates = new List<(string Source, string Target)>();
        foreach (string extension in new[] { ".dll", ".exe" })
        {
            string src = Path.Combine(sourceDirectory, assemblyName + extension);
            string dst = Path.Combine(destination, assemblyName + extension);
            if (File.Exists(src) && File.Exists(dst) && !Hash(src).Equals(Hash(dst), StringComparison.OrdinalIgnoreCase))
                updates.Add((src, dst));
        }
        if (updates.Count == 0) { log("[LAUNCH] Game executable and DLL already match build output."); return; }
        if (File.GetLastWriteTimeUtc(sourceDll) < File.GetLastWriteTimeUtc(destDll))
        {
            log("[LAUNCH] Build and deployment differ, but the local build has an older timestamp. " +
                "Keeping deployment; rebuild the selected configuration/platform to refresh it.");
            return;
        }

        // Never modify an executable currently running from this deployment.
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (string.Equals(process.MainModule?.FileName, destExe, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Close the deployed game before synchronizing its assemblies.");
            }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException ex) when (ex.Message != "Close the deployed game before synchronizing its assemblies.") { }
            finally { process.Dispose(); }
        }

        string backupRoot = Path.Combine(destination, ".buildmanager-backups", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff"));
        Directory.CreateDirectory(backupRoot);
        foreach (var (source, target) in updates)
        {
            string backup = Path.Combine(backupRoot, Path.GetFileName(target));
            File.Copy(target, backup, overwrite: false);
            File.Copy(source, target, overwrite: true);
            if (!Hash(source).Equals(Hash(target), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(backup, target, overwrite: true);
                throw new IOException("Deployment verification failed for " + Path.GetFileName(target));
            }
            log($"[LAUNCH] Updated {Path.GetFileName(target)}; backup: {backup}");
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose indie-game-archive", InitialDirectory = Directory.Exists(RootBox.Text) ? RootBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
        if (dialog.ShowDialog() == true) { RootBox.Text = dialog.FolderName; Scan(); }
    }
    private static string Value(ComboBox box) => box.SelectedItem is ComboBoxItem item ? item.Content.ToString() ?? "" : box.Text.Trim();
    private List<GameProject> Selected() => ProjectsGrid.SelectedItems.Cast<GameProject>().ToList();
    private void ChooseBuildArchitecture(string architecture)
    {
        TargetBox.SelectedItem = TargetBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Content as string, architecture, StringComparison.OrdinalIgnoreCase));
    }

    private void BuildArchitecture_Changed(object sender, RoutedEventArgs e)
    {
        if (!_architectureReady || _updatingArchitecture || _cts != null || _manualScanRunning ||
            TargetBox.SelectedItem is not ComboBoxItem item || item.Content is not string architecture) return;
        var selected = Selected();
        if (selected.Count == 0) return;

        _updatingArchitecture = true;
        try
        {
            string runtime = CompatibleRuntimeIdentifier(architecture, RuntimeBox.Text);
            SaveArchitectureForSelection(selected, architecture);
            RuntimeBox.Text = runtime;
            UpdateBuildArchitectureRows();
        }
        catch (Exception error)
        {
            ChooseBuildArchitecture(selected[0].PlatformTarget.Trim());
            Log($"Could not save architecture: {error.Message}");
            MessageBox.Show(this, error.Message, "Architecture update failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _updatingArchitecture = false; }
    }

    // Keep the build command's RID compatible with the selected PlatformTarget.
    // This is deliberately independent of the grid's display-only converter.
    private static string CompatibleRuntimeIdentifier(string architecture, string? requested)
    {
        string runtime = (requested ?? "").Trim();
        if (architecture.Equals("x86", StringComparison.OrdinalIgnoreCase) ||
            architecture.Equals("x64", StringComparison.OrdinalIgnoreCase))
        {
            string suffix = architecture.ToLowerInvariant();
            if (runtime.Length == 0 || runtime.Contains("$(", StringComparison.Ordinal) ||
                runtime.Equals("Not specified", StringComparison.OrdinalIgnoreCase))
                return "win-" + suffix;

            // Preserve the OS portion of a Windows RID (e.g. win10-x64).
            // A non-Windows RID should not be silently changed into a Windows RID.
            int split = runtime.LastIndexOf('-');
            if (split > 0 && runtime.StartsWith("win", StringComparison.OrdinalIgnoreCase))
                return runtime[..(split + 1)] + suffix;
            throw new InvalidOperationException($"RuntimeIdentifier '{runtime}' cannot be used with Windows {architecture}.");
        }
        // AnyCPU should not inherit a stale x86/x64 runtime identifier.
        return runtime.Contains("$(", StringComparison.Ordinal) ||
            runtime is "win-x86" or "win-x64" ? "" : runtime;
    }

    private void UpdateBuildArchitectureRows()
    {
        if (!_architectureReady || TargetBox == null) return;
        var selected = Selected().ToHashSet();
        string architecture = Value(TargetBox);
        foreach (var project in _projects)
            project.BuildArchitecture = selected.Contains(project) ? architecture : "";
    }

    private void SaveArchitectureForSelection(List<GameProject> selected, string architecture)
    {
        var paths = new HashSet<string>(selected.Select(project => Path.GetFullPath(project.Path)),
            StringComparer.OrdinalIgnoreCase);
        foreach (var game in selected)
        {
            if (ProjectGroup(game).Child) continue;
            string gameFolder = Path.GetDirectoryName(Path.GetFullPath(game.Path))!;
            var archive = Directory.GetParent(gameFolder);
            if (archive == null) continue;
            string recovered = Path.Combine(archive.FullName, "Recovered DLL Projects", "By Game",
                Path.GetFileName(gameFolder));
            if (!Directory.Exists(recovered)) continue;
            foreach (string path in Directory.EnumerateFiles(recovered, "*.csproj", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(recovered, path);
                if (!relative.Split(Path.DirectorySeparatorChar).Any(part =>
                    part.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    part.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                    paths.Add(Path.GetFullPath(path));
            }
        }

        var originals = paths.ToDictionary(path => path, File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
        var saved = new Dictionary<string, (string PlatformTarget, string Platforms, string RuntimeIdentifier)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string path in paths)
            {
                var settings = ProjectArchitectureUpdater.Apply(path, architecture);
                saved.Add(path, (settings.PlatformTarget, settings.Platforms, settings.RuntimeIdentifier));
            }
        }
        catch (Exception error)
        {
            var restoreErrors = new List<string>();
            foreach (string path in saved.Keys)
            {
                try { File.WriteAllBytes(path, originals[path]); }
                catch (Exception restoreError) { restoreErrors.Add($"{path}: {restoreError.Message}"); }
            }
            if (restoreErrors.Count > 0)
                throw new IOException(error.Message + Environment.NewLine + string.Join(Environment.NewLine, restoreErrors), error);
            throw;
        }

        foreach (var project in _projects)
        {
            if (!saved.TryGetValue(Path.GetFullPath(project.Path), out var settings)) continue;
            project.PlatformTarget = settings.PlatformTarget;
            project.Platforms = settings.Platforms;
            project.RuntimeIdentifier = settings.RuntimeIdentifier;
            project.Status = "Architecture saved; rebuild";
        }
        Log($"Saved {architecture} architecture to {saved.Count} project(s).");
    }

    private async Task ExecuteAsync(Func<CancellationToken, Task> job)
    {
        if (_cts != null || _manualScanRunning) { Log("Another operation is already running."); return; }
        // Claim the exclusive operation before awaiting scan shutdown, preventing
        // another command or scan from starting during the handoff.
        var operation = new CancellationTokenSource();
        _cts = operation;
        _shaderWindow?.SetOperationState(true);
        SetOperationUiLocked(true);
        ToolProgressActivity.Text = "Running";
        ToolProgressStatus.Text = "Preparing operation…";
        ToolProgressPercent.Text = "";
        ToolProgressBar.Value = 0;
        ToolProgressBar.IsIndeterminate = true;
        try
        {
            var scanToStop = _scanCts;
            var scanFinished = _scanFinished?.Task;
            if (scanToStop != null)
            {
                Log("Stopping background folder refresh before operation...");
                scanToStop.Cancel();
                if (scanFinished != null) await scanFinished.WaitAsync(operation.Token);
            }
            operation.Token.ThrowIfCancellationRequested();
            await job(operation.Token);
        }
        catch (OperationCanceledException) { Log("Cancelled."); }
        catch (Exception ex) { Log($"ERROR: {ex.Message}"); }
        finally
        {
            if (_operationCancellation is Task cancellation)
            {
                try { await cancellation; }
                catch (Exception ex) { Log($"Cancellation callback failed: {ex.Message}"); }
                finally { _operationCancellation = null; }
            }
            bool cancelled = operation.IsCancellationRequested;
            operation.Dispose();
            if (ReferenceEquals(_cts, operation)) _cts = null;
            ToolProgressBar.IsIndeterminate = false;
            ToolProgressBar.Value = 0;
            ToolProgressActivity.Text = "Idle";
            ToolProgressStatus.Text = cancelled ? "Operation cancelled" : "Operation finished — see Build Output";
            ToolProgressPercent.Text = "";
            SetOperationUiLocked(false);
            FinishPendingMediaRecovery(cancelled);
            _shaderWindow?.SetOperationState(false);
        }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_cts == null || _cts.IsCancellationRequested) return;

        Log("Cancellation requested for the active build or tool operation.");
        _shaderWindow?.SetOperationState(true, true);
        ToolProgressActivity.Text = "Cancelling";
        ToolProgressStatus.Text = "Waiting for safe shutdown...";
        RequestOperationCancellation();
    }

    private void RequestOperationCancellation()
    {
        if (_cts is { IsCancellationRequested: false } operation)
            _operationCancellation = operation.CancelAsync();
    }

    private async void Inspect_Click(object sender, RoutedEventArgs e)
    {
        var project = Selected().FirstOrDefault();
        if (project is null) { Log("Select a project first."); return; }
        await ExecuteAsync(async token =>
        {
            Log($"Inspecting {project.Name}");
            var args = new List<string> { "msbuild", project.Path,
                $"-p:Configuration={Value(ConfigBox)}", $"-p:Platform={Value(TargetBox)}",
                "-getProperty:TargetFramework,TargetFrameworks,Configuration,Platform,PlatformTarget,Platforms,RuntimeIdentifier,RuntimeIdentifiers,OutputPath,BaseIntermediateOutputPath,ProjectAssetsFile" };
            args.AddRange(_storage.BuildArguments(project.Path).Select(EscapeMsbuildPropertyArgument));
            await ProcessRunner.RunAsync("dotnet", args,
                _storage.SdkWorkingDirectory(project.Path), Log, token);
        });
    }
    private async void Detect_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more projects first."); return; }
        string exe = UseVsBox.IsChecked == true ? MsbuildPathBox.Text.Trim() : "dotnet";
        if (UseVsBox.IsChecked == true && !File.Exists(exe)) { Log("Set a valid MSBuild.exe path."); return; }
        string config = Value(ConfigBox), platform = Value(TargetBox), target = Value(TargetBox);
        string framework = FrameworkBox.Text.Trim(), runtime = RuntimeBox.Text.Trim();
        await ExecuteAsync(async token =>
        {
            foreach (var project in selected)
            {
                token.ThrowIfCancellationRequested();
                Log($"=== Checking {project.Name} [{config}|{platform}] ===");
                try
                {
                    var report = await ConfigurationDiagnostics.InspectAsync(project, config, platform,
                        target, framework, runtime, exe, Log, token, _storage.BuildArguments(project.Path).Select(EscapeMsbuildPropertyArgument).ToList(),
                        exe == "dotnet" ? _storage.SdkWorkingDirectory(project.Path) : null);
                    foreach (var issue in report.Issues)
                        Log($"[{issue.Severity}] {issue.Code}: {issue.Detail}\\n  Suggested action: {issue.Recommendation}");
                    int errorCount = report.Issues.Count(i => i.Severity == "Error");
                    int warningCount = report.Issues.Count(i => i.Severity == "Warning");
                    project.Status = $"Configuration checked ({config} / {platform}); {errorCount} error(s), {warningCount} warning(s)";
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { project.Status = $"Configuration check failed: {ex.Message}"; Log($"ERROR: {ex.Message}"); }
            }
        });
    }
    // MSBuild treats commas and semicolons inside -p: values as property separators.
    // Escape them for MSBuild's own parser (independent of Windows argument quoting).
    private static string EscapeMsbuildPropertyArgument(string argument)
    {
        if (!(argument.StartsWith("-p:", StringComparison.OrdinalIgnoreCase) ||
              argument.StartsWith("/p:", StringComparison.OrdinalIgnoreCase) ||
              argument.StartsWith("-property:", StringComparison.OrdinalIgnoreCase) ||
              argument.StartsWith("/property:", StringComparison.OrdinalIgnoreCase)))
            return argument;

        int equals = argument.IndexOf('=');
        if (equals < 0) return argument;
        string prefix = argument[..(equals + 1)];
        string value = argument[(equals + 1)..];
        return prefix + value.Replace(",", "%2C").Replace(";", "%3B");
    }

    private bool _loadingBuildPreferences;
    private void BuildProfile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingBuildPreferences) return;
        UpdateBuildProfileOptions();
        if (!_architectureReady) return;
        var preferences = new ProjectBuildPreferences(Value(GameFrameworkBox), Value(NetworkBackendBox),
            Value(MonoGamePlatformBox), MonoGameVersionBox.Text.Trim());
        foreach (var project in Selected())
        {
            try { preferences.Save(project.Path); }
            catch (Exception error) { Log($"Could not save build preferences for {project.Name}: {error.Message}"); }
        }
    }
    private void UpdateBuildProfileOptions()
    {
        if(GameFrameworkBox==null || NetworkBackendBox==null || MonoGamePlatformBox==null || InstallOverlayButton==null || ProjectsGrid==null || NoRestoreBox==null)return;
        var selected=Selected();var capabilities=selected.Select(p=>GameBuildProfiles.Inspect(p.Path)).ToArray();
        bool managed=capabilities.Length>0 && capabilities.All(c=>c.ManagedSource && c.Framework is "FNA" or "MonoGame" or "XNA");
        foreach(var item in GameFrameworkBox.Items.Cast<ComboBoxItem>().Skip(1)) {
            item.IsEnabled=managed && (item.Content.ToString()!="XNA → FNA" || capabilities.All(c=>c.Framework is "XNA" or "FNA"));
            item.ToolTip=item.IsEnabled?"Saved per-game build preference; source project references are preserved.":"Requires compatible .NET 9+ Windows source projects. Binary-only and legacy XNA projects cannot use this option.";
        }
        foreach(var item in NetworkBackendBox.Items.Cast<ComboBoxItem>().Where(i=>i.Content.ToString() is "NetStub" or "Steamworks"))item.IsEnabled=managed;
        string mode=Value(GameFrameworkBox);
        MonoGamePlatformBox.IsEnabled=mode=="MonoGame" || mode=="Project default"&&capabilities.Length>0&&capabilities.All(c=>c.Framework=="MonoGame");
        MonoGameVersionBox.IsEnabled=MonoGamePlatformBox.IsEnabled;
        MonoGamePlatformPanel.Visibility=MonoGameVersionPanel.Visibility=MonoGamePlatformBox.IsEnabled?Visibility.Visible:Visibility.Collapsed;
        XnaConversionPanel.Visibility=mode=="XNA → FNA"?Visibility.Visible:Visibility.Collapsed;
        ConvertXna3BuildBox.IsEnabled=mode=="XNA → FNA";ConvertSceneBuildBox.IsEnabled=mode=="XNA → FNA";
        bool overlay=capabilities.Length>0 && capabilities.All(c=>c.Overlay) && mode!="XNA → FNA";
        InstallOverlayButton.IsEnabled=overlay;
        OverlayAvailabilityNote.Text=mode=="XNA → FNA"?"F1 is unavailable during XNA conversion. Convert/rebuild a supported Windows source project, then install F1 for its source framework.":capabilities.Length==1?capabilities[0].Reason:overlay?"F1 available for selected FNA/MonoGame Windows source projects.":"F1 disabled: select supported .NET 9+ Windows FNA/MonoGame source projects. Legacy XNA and binary-only ports are unsupported.";
        NoRestoreBox.IsEnabled=capabilities.Length==0 || capabilities.All(c=>c.Framework is "Unknown" or "XNA");
        BuildProfileNote.Text=capabilities.Length==0?"Select projects to see compatible options.":"Detected: "+string.Join(", ",capabilities.Select(c=>c.Framework).Distinct())+". Framework/network choices are saved per game on this computer. Managed profiles require restore. NetStub is offline compatibility; Steamworks needs a working Steam integration. Source/playable submissions keep their existing format.";
    }
    // Repair only unambiguous DLLs from the game project directory.
    // Do not modify project references, MSBuild-expression paths or other games.
    private async Task AuditDllRecoveryAsync(GameProject project, CancellationToken token)
    {
        var audit = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            string root = Path.GetDirectoryName(Path.GetFullPath(project.Path))!;
            var doc = System.Xml.Linq.XDocument.Load(project.Path, System.Xml.Linq.LoadOptions.PreserveWhitespace);
            var references = doc.Descendants().Where(e => e.Name.LocalName == "Reference").ToArray();
            var projectRefs = doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference").ToArray();
            var recoveryProjects = EnumerateRecoveryProjects(root, token)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            int missing = 0, candidate = 0, unresolved = 0, repaired = 0;
            int obsoleteBinaryReferences = 0;
            bool changed = false;

            Log($"=== PRE-BUILD DLL RECOVERY: {project.Name} ===");
            Log($"ASSEMBLY REFERENCES: {references.Length}; PROJECT REFERENCES: {projectRefs.Length}; LOCAL C# PROJECTS: {recoveryProjects.Length}.");

            // A recovered ProjectReference supersedes an original XNA-era binary
            // Reference even when the HintPath still points to an existing DLL.
            // Match actual project paths and AssemblyName, not just filenames.
            var recoveredAssemblyNames = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var projectReference in projectRefs)
            {
                token.ThrowIfCancellationRequested();
                string? include = (string?)projectReference.Attribute("Include");
                if (string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal) ||
                    include.Contains("%(" , StringComparison.Ordinal)) continue;
                string? outputEnabled = projectReference.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == "ReferenceOutputAssembly")?.Value.Trim();
                if (string.Equals(outputEnabled, "false", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    string path = Path.GetFullPath(Path.Combine(root,
                        include.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
                    if (path.Split(Path.DirectorySeparatorChar).Any(IsOriginalPackageFolder) || !File.Exists(path)) continue;
                    var referencedProject = System.Xml.Linq.XDocument.Load(path);
                    string assemblyName = referencedProject.Descendants()
                        .FirstOrDefault(e => e.Name.LocalName == "AssemblyName")?.Value.Trim()
                        ?? Path.GetFileNameWithoutExtension(path);
                    if (string.IsNullOrWhiteSpace(assemblyName) || assemblyName.Contains("$(", StringComparison.Ordinal))
                        continue;
                    if (!recoveredAssemblyNames.TryGetValue(assemblyName, out var paths))
                        recoveredAssemblyNames[assemblyName] = paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    paths.Add(path);
                }
                catch (Exception ex)
                {
                    Log($"[WARNING] Could not inspect recovered project reference {include}: {ex.Message}");
                }
            }

            candidate += ReportSharedDllCandidates(root, recoveredAssemblyNames.Keys, token);

            foreach (var reference in references)
            {
                token.ThrowIfCancellationRequested();
                string identity = ((string?)reference.Attribute("Include") ?? "").Split(',')[0].Trim();
                if (identity.Length == 0 || identity.Contains("$(", StringComparison.Ordinal)) continue;
                if (!recoveredAssemblyNames.TryGetValue(identity, out var paths) || paths.Count != 1) continue;
                var hint = reference.Elements().FirstOrDefault(e => e.Name.LocalName == "HintPath")?.Value.Trim();
                if (!string.IsNullOrEmpty(hint))
                {
                    if (hint.Contains("$(", StringComparison.Ordinal) || hint.Contains("%(" , StringComparison.Ordinal)) continue;
                    if (!string.Equals(Path.GetFileNameWithoutExtension(hint.Replace('\\', '/')),
                        identity, StringComparison.OrdinalIgnoreCase)) continue;
                }
                reference.Remove();
                changed = true;
                obsoleteBinaryReferences++;
                repaired++;
                Log($"[FIXED] RECOVERED PROJECT REFERENCE: removed original {identity}.dll Reference; retained {paths.Single()}");
            }

            foreach (var reference in references.Where(r => r.Parent != null))
            {
                token.ThrowIfCancellationRequested();
                string identity = (string?)reference.Attribute("Include") ?? "(unnamed)";
                string assembly = identity.Split(',')[0].Trim();
                var hintElement = reference.Elements().FirstOrDefault(e => e.Name.LocalName == "HintPath");
                string? hint = hintElement?.Value;
                if (string.IsNullOrWhiteSpace(hint)) continue;
                if (hint.Contains("$(", StringComparison.Ordinal) || hint.Contains("%(", StringComparison.Ordinal))
                {
                    Log($"[WARNING] MSBUILD EVALUATION REQUIRED: {assembly}: {hint}");
                    continue;
                }
                string target;
                try { target = Path.GetFullPath(Path.Combine(root, hint.Replace('\\', Path.DirectorySeparatorChar))); }
                catch (Exception ex) { unresolved++; Log($"[WARNING] INVALID HINTPATH: {assembly}: {ex.Message}"); continue; }
                if (target.Split(Path.DirectorySeparatorChar).Any(IsOriginalPackageFolder))
                {
                    bool verifiedRedirectInput = reference.Elements().Any(e =>
                        e.Name.LocalName == "BuildManagerVerifiedRedirectInput" &&
                        string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
                    if (verifiedRedirectInput && File.Exists(target))
                    {
                        Log($"[REDIRECT INPUT] {assembly}: {hint}. Revalidated during Build/Rebuild.");
                        continue;
                    }
                    unresolved++;
                    Log($"[WARNING] ARCHIVE HINTPATH: {assembly}: {hint}. Replace with an approved project reference.");
                    continue;
                }
                if (File.Exists(target)) { Log($"[FOUND] {assembly}: {hint}"); continue; }
                missing++;
                string dllName = assembly + ".dll";
                string[] matches = Directory.EnumerateFiles(root, "*.dll")
                    .Where(f => Path.GetFileName(f).Equals(dllName, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (matches.Length == 1 && hintElement != null)
                {
                    string newHint = Path.GetRelativePath(root, matches[0]).Replace('/', '\\');
                    hintElement.Value = newHint;
                    changed = true;
                    repaired++;
                    Log($"[FIXED] {assembly}: {hint} -> {newHint}");
                }
                else if (matches.Length > 1)
                {
                    candidate++;
                    Log($"[WARNING] AMBIGUOUS DLL: {assembly}: {matches.Length} matches in the game project directory; HintPath unchanged.");
                }
                else
                {
                    var source = recoveryProjects.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(assembly, StringComparison.OrdinalIgnoreCase));
                    if (source != null) { candidate++; Log($"[WARNING] RECOVERY PROJECT AVAILABLE: {assembly}: {source}"); }
                    else { unresolved++; Log($"[MISSING] {assembly}: {hint}"); }
                }
            }
            foreach (var reference in projectRefs)
            {
                token.ThrowIfCancellationRequested();
                string? include = (string?)reference.Attribute("Include");
                if (string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal)) continue;
                try
                {
                    string path = Path.GetFullPath(Path.Combine(root, include.Replace('\\', Path.DirectorySeparatorChar)));
                    if (path.Split(Path.DirectorySeparatorChar).Any(IsOriginalPackageFolder))
                    {
                        unresolved++;
                        Log($"[WARNING] ARCHIVE PROJECT REFERENCE: {include}. Use an approved shared project.");
                        continue;
                    }
                    if (!File.Exists(path))
                    { missing++; unresolved++; Log($"[MISSING] PROJECT REFERENCE: {include}"); }
                }
                catch (Exception ex) { unresolved++; Log($"[WARNING] INVALID PROJECT REFERENCE: {include}: {ex.Message}"); }
            }
            if (changed)
            {
                token.ThrowIfCancellationRequested();
                string backup = project.Path + ".hintpath.bak";
                if (!File.Exists(backup)) File.Copy(project.Path, backup);
                string temp = project.Path + ".hintpath.tmp";
                try
                {
                    using (var writer = System.Xml.XmlWriter.Create(temp, new System.Xml.XmlWriterSettings
                    {
                        Indent = false, OmitXmlDeclaration = doc.Declaration == null,
                        Encoding = new System.Text.UTF8Encoding(false)
                    })) doc.Save(writer);
                    token.ThrowIfCancellationRequested();
                    File.Move(temp, project.Path, true);
                    Log($"[FIXED] PROJECT SAVED: {project.Path} (BACKUP: {backup})");
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            Log($"[RECOVERED REFERENCE CLEANUP] Removed {obsoleteBinaryReferences} original binary reference(s) superseded by recovered projects.");
            Log($"DLL recovery audit: {missing} missing reference path(s); {candidate} local recovery candidate(s); {unresolved} unresolved; {repaired} repaired.");
            Log($"[SUMMARY] DLL RECOVERY: {repaired} FIXED, {candidate} NEED REVIEW, {unresolved} UNRESOLVED.");
            return (missing, candidate, unresolved, repaired);
        }, token);
        SetDllPipelineForGame(project, 0, audit.unresolved > 0 ? "Recommended" : "Complete",
            $"DLL audit: {audit.repaired} repaired, {audit.candidate} candidates, {audit.unresolved} unresolved");
        if (audit.unresolved == 0 && audit.candidate == 0)
            SetDllPipelineForGame(project, 1, audit.repaired > 0 ? "Complete" : "Not needed", "Local DLL reference paths are valid");
        else
            SetDllPipelineForGame(project, 1, "Recommended", $"{audit.candidate} candidate(s), {audit.unresolved} unresolved");
    }

    // Migration is intentionally separate from Build: never move/decompile source implicitly.
    private string[]? _previewedDllMigrationProjects;

    private async void DllMigration_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) { Log("Wait for the current operation to finish."); return; }
        var games = Selected();
        if (games.Count == 0) { Log("Select one or more games first."); return; }

        string[] projects = games.Select(game => game.Path)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (_previewedDllMigrationProjects != null &&
            projects.SequenceEqual(_previewedDllMigrationProjects, StringComparer.OrdinalIgnoreCase))
        {
            await RecoverDllSourcesAsync();
            if (_cts != null) return;
            _previewedDllMigrationProjects = null;
            DllPreviewButton.Content = "Preview DLL Migration";
            DllPreviewButton.ToolTip = "Show the read-only migration plan.";
            return;
        }

        _previewedDllMigrationProjects = null;
        DllPreviewButton.Content = "Preview DLL Migration";
        DllPreviewButton.ToolTip = "Show the read-only migration plan.";
        if (await RunDllMigrationAsync(apply: false, decompileMissing: true))
        {
            _previewedDllMigrationProjects = projects;
            DllPreviewButton.Content = "Recover DLL Sources...";
            DllPreviewButton.ToolTip = "Recover DLL source for the previewed games after confirmation.";
        }
    }
    private async Task RecoverDllSourcesAsync()
    {
        if (_cts != null) { Log("Wait for the current operation to finish."); return; }
        var games = Selected();
        if (games.Count == 0)
        {
            Log("Select one or more games first.");
            MessageBox.Show(this, "Select one or more game projects first.",
                "Recover DLL Sources", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Recover means decompile missing DLLs, not merely migrate previously recovered source.
        var windowsXna = new CheckBox
        {
            Content = "Also create Windows XNA review projects",
            Margin = new Thickness(0, 12, 0, 12),
            ToolTip = "Use the original DLL’s XNA version to select Windows XNA 1.0, 2.0, 3.0, 3.1 or 4.0 references."
        };
        var confirm = new Button { Content = "Recover", IsDefault = true, MinWidth = 100 };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);
        var content = new StackPanel { Margin = new Thickness(16) };
        content.Children.Add(new TextBlock
        {
            Text = $"Recover missing DLL source for {games.Count} selected game(s) with ILSpy?",
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(windowsXna);
        content.Children.Add(buttons);
        var dialog = new Window
        {
            Owner = this, Title = "Recover DLL Sources", Content = content,
            Width = 480, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        if (/* Recover DLL sources automatically */ (bool?)true != true) return;

        DllRecoveryConfirmPanel.Visibility = Visibility.Collapsed;
        await RunDllMigrationAsync(apply: true, decompileMissing: true, createWindowsXna31: windowsXna.IsChecked == true);
    }

    private void DllRecoveryCancel_Click(object sender, RoutedEventArgs e) =>
        DllRecoveryConfirmPanel.Visibility = Visibility.Collapsed;

    private async void DllRecoveryMoveAndDecompile_Click(object sender, RoutedEventArgs e) =>
        await ConfirmDllRecoveryAsync(decompile: true);

    private async void DllRecoveryMoveOnly_Click(object sender, RoutedEventArgs e) =>
        await ConfirmDllRecoveryAsync(decompile: false);

    private async Task ConfirmDllRecoveryAsync(bool decompile)
    {
        DllRecoveryConfirmPanel.Visibility = Visibility.Collapsed;
        await RunDllMigrationAsync(apply: true, decompileMissing: decompile);
    }

    private async Task<bool> RunDllMigrationAsync(bool apply, bool decompileMissing = true, bool createWindowsXna31 = false)
    {
        if (_cts != null) { Log("Wait for the current operation to finish."); return false; }
        var games = Selected();
        if (games.Count == 0) { Log("Select one or more games first."); return false; }
        string? script = FindDllMigrationScript();
        if (script == null)
        {
            MessageBox.Show(this, "DLL migration scripts were not found. Install both Invoke-RecoveredDllMigration.ps1 and Move-RecoveredDllSources.ps1 in C:\\PycharmProjects\\x360-game-manager\\src\\scripts.",
                "DLL source migration", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        // Explicit choice is now made by the inline panel; preview remains read-only.
        bool decompile = decompileMissing;
        bool succeeded = false;
        await ExecuteAsync(async token =>
        {
            bool allPassed = true;
            var migratedGames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var game in games)
            {
                token.ThrowIfCancellationRequested();
                string folder = Path.GetDirectoryName(game.Path) ?? throw new InvalidOperationException("Game project folder not found.");
                var args = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                    "-GameRoot", folder, "-CacheRoot", _storage.BuildCache,
                    "-Solution", _storage.Solution, "-CoreRoot", Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!,
                    "-Configuration", Value(ConfigBox), "-Architecture", Value(TargetBox) };
                if (decompile) args.Add("-DecompileMissing");
                if (apply) args.Add("-Apply");
                Log($"[ILSpy] Mode: {(apply ? "apply" : "preview")}; decompile missing: {decompile}; game root: {folder}");
                Log($"=== {(apply ? "Recover DLL sources" : "Preview DLL migration")}: {game.Name} ===");
                SetDllPipelineForGame(game, apply ? 1 : 0, "Running", apply ? "Recovering DLL source…" : "Previewing DLL migration…");
                try
                {
                    int exit = await ProcessRunner.RunAsync("powershell.exe", args, folder, Log, token);
                    if (exit != 0)
                    {
                        allPassed = false;
                        SetDllPipelineForGame(game, apply ? 1 : 0, "Failed", $"Migration exit code {exit}");
                        Log($"[DLL migration failed] {game.Name}: exit code {exit}. Check the log before building.");
                    }
                    else
                    {
                        SetDllPipelineForGame(game, apply ? 1 : 0, "Complete", apply ? "Source recovery completed" : "Migration preview completed");
                        if (apply) migratedGames.Add(folder);
                        Log($"[DLL migration {(apply ? "script finished" : "preview complete")}] {game.Name}");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    allPassed = false;
                    SetDllPipelineForGame(game, apply ? 1 : 0, "Failed", ex.Message);
                    Log($"[DLL migration error] {game.Name}: {ex.Message}");
                }
            }
            if (apply)
            {
                try
                {
                    Log("[DLL recovery] Checking recovered project folders for the selected games.");
                    var scopedGames = await Task.Run(() => games.Where(game =>
                    {
                        token.ThrowIfCancellationRequested();
                        string folder = Path.GetDirectoryName(game.Path)!;
                        if (!migratedGames.Contains(folder)) return false;
                        string name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        return Directory.Exists(Path.Combine(RecoveredProjectsRoot, "By Game", name)) ||
                            Directory.Exists(Path.Combine(RecoveredProjectsRoot, "_ILSpy Review", name)) ||
                            Directory.Exists(Path.Combine(RecoveredProjectsRoot, name));
                    }).ToArray(), token);
                    if (scopedGames.Length == 0)
                    {
                        Log("[DLL recovery] No recovered projects for the selected games. Skipping project upgrade and solution sync.");
                        succeeded = allPassed;
                        Log(allPassed ? "[DLL recovery] Finished." : "[DLL recovery] Finished with errors.");
                        return;
                    }
                    string upgradeScript = _storage.ScriptPath("Upgrade-RecoveredProjects.ps1");
                    if (!File.Exists(upgradeScript))
                        throw new FileNotFoundException("Install the recovered project upgrade script.", upgradeScript);
                    string core = Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!;
                    if (Directory.Exists(RecoveredProjectsRoot))
                    {
                        foreach (var game in scopedGames)
                        {
                            token.ThrowIfCancellationRequested();
                            string folder = Path.GetDirectoryName(game.Path)!;
                            Log($"[DLL recovery] Upgrading recovered project references for {game.Name}...");
                            int exit = await ProcessRunner.RunAsync("powershell.exe",
                                ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", upgradeScript,
                                 "-RecoveredRoot", RecoveredProjectsRoot, "-CoreRoot", core,
                                 "-GameRoot", folder, "-Apply"], core, Log, token);
                            if (exit != 0)
                                throw new InvalidOperationException($"Recovered project upgrade failed for {game.Name} (exit {exit}).");
                        }
                    }
                    if (createWindowsXna31)
                    {
                        string generator = _storage.ScriptPath("New-RecoveredWindowsXna.ps1");
                        if (!File.Exists(generator))
                            throw new FileNotFoundException("Install the Windows XNA recovery generator.", generator);
                        foreach (var game in scopedGames)
                        {
                            token.ThrowIfCancellationRequested();
                            Log($"[DLL recovery] Creating Windows XNA review projects for {game.Name}...");
                            string folder = Path.GetDirectoryName(game.Path)!;
                            int exit = await ProcessRunner.RunAsync("powershell.exe",
                                ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", generator,
                                 "-GameRoot", folder, "-RecoveredRoot", RecoveredProjectsRoot],
                                folder, Log, token);
                            if (exit != 0)
                            {
                                allPassed = false;
                                Log($"[Windows XNA] Variant creation failed for {game.Name} (exit {exit}).");
                            }
                        }
                    }
                    Log("[DLL recovery] Syncing recovered projects to the solution...");
                    await SyncRecoveredProjectsAsync(token);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    allPassed = false;
                    Log($"[Recovered projects] {ex.Message}");
                }
                Log(allPassed ? "[DLL recovery] Finished." : "[DLL recovery] Finished with errors.");
            }
            succeeded = allPassed;
        });
        return succeeded;
    }

    private string RecoveredProjectsRoot => Path.Combine(_storage.Archive, "Recovered DLL Projects");

    private async Task SyncRecoveredProjectsAsync(CancellationToken token)
    {
        const string scriptName = "Sync-RecoveredProjectEntries.ps1";
        string script = _storage.ScriptPath(scriptName);
        if (!File.Exists(script))
            throw new FileNotFoundException("Install the recovered-project solution sync script.", script);
        if (!Directory.Exists(RecoveredProjectsRoot))
        {
            Log("[Recovered projects] Recovery folder does not exist yet.");
            return;
        }

        string solution = Path.GetFullPath(_storage.Solution);
        int exit = await ProcessRunner.RunAsync("powershell.exe",
            ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
             "-RecoveredRoot", RecoveredProjectsRoot, "-Solution", solution, "-Apply"],
            Path.GetDirectoryName(solution)!, Log, token);
        if (exit != 0)
            throw new InvalidOperationException($"Recovered project solution sync failed (exit {exit}).");
    }

    private async void RecoveredProjects_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) { Log("Wait for the current operation to finish."); return; }

        var tree = new TreeView { Margin = new Thickness(0, 8, 0, 0) };
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var sync = new Button { Content = "Sync to Solution", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 10, 0) };
        var actions = new DockPanel();
        DockPanel.SetDock(sync, Dock.Left);
        actions.Children.Add(sync);
        actions.Children.Add(status);
        var panel = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(actions, Dock.Top);
        panel.Children.Add(actions);
        panel.Children.Add(tree);
        var browser = new Window
        {
            Owner = this, Title = "Recovered Projects", Content = panel,
            Width = 820, Height = 570, MinWidth = 460, MinHeight = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };

        async Task LoadProjectsAsync()
        {
            status.Text = "Scanning recovered projects…";
            sync.IsEnabled = false;
            try
            {
                string root = RecoveredProjectsRoot;
                var projects = await Task.Run(() =>
                {
                    var entries = new List<(string Game, bool Review, string? WindowsXna, string Path)>();
                    if (!Directory.Exists(root)) return entries;
                    foreach (string path in EnumerateRecoveryProjects(root, CancellationToken.None))
                    {
                        string[] parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
                        if (parts.Length < 2) continue;
                        bool review = parts[0].Equals("_ILSpy Review", StringComparison.OrdinalIgnoreCase);
                        bool byGame = parts[0].Equals("By Game", StringComparison.OrdinalIgnoreCase);
                        int gameIndex = review || byGame ? 1 : 0;
                        if (parts.Length <= gameIndex + 1) continue;
                        var match = System.Text.RegularExpressions.Regex.Match(
                            Path.GetFileNameWithoutExtension(path), @"\.WindowsXna([1-4])([01])$",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        string? windowsXna = match.Success ? $"{match.Groups[1].Value}.{match.Groups[2].Value}" : null;
                        entries.Add((parts[gameIndex], review, windowsXna, path));
                    }
                    return entries;
                });
                tree.Items.Clear();
                foreach (var game in projects.GroupBy(p => p.Game, StringComparer.OrdinalIgnoreCase)
                             .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var gameItem = new TreeViewItem { Header = game.Key, IsExpanded = true };
                    foreach (var group in game.GroupBy(p => p.Review).OrderBy(g => g.Key))
                    {
                        var section = new TreeViewItem { Header = group.Key ? "Under Review" : "Recovered", IsExpanded = true };
                        foreach (var project in group.OrderBy(p => Path.GetFileName(p.Path), StringComparer.OrdinalIgnoreCase))
                        {
                            var header = new StackPanel { Orientation = Orientation.Horizontal };
                            header.Children.Add(new TextBlock { Text = Path.GetFileNameWithoutExtension(project.Path) });
                            if (project.WindowsXna is not null)
                            {
                                header.Children.Add(new Border
                                {
                                    Background = Brushes.SteelBlue, CornerRadius = new CornerRadius(3),
                                    Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(5, 1, 5, 1),
                                    Child = new TextBlock { Text = $"Windows XNA {project.WindowsXna}", Foreground = Brushes.White }
                                });
                            }
                            section.Items.Add(new TreeViewItem { Header = header, ToolTip = project.Path });
                        }
                        gameItem.Items.Add(section);
                    }
                    tree.Items.Add(gameItem);
                }
                status.Text = projects.Count == 0 ? "No recovered projects found." : $"{projects.Count} project(s)";
                sync.IsEnabled = projects.Count != 0;
            }
            catch (Exception ex)
            {
                status.Text = $"Scan failed: {ex.Message}";
                Log($"[Recovered projects] {ex.Message}");
            }
        }

        browser.Loaded += async (_, _) => await LoadProjectsAsync();
        bool syncing = false;
        browser.Closing += (_, args) => args.Cancel = syncing;
        sync.Click += async (_, _) =>
        {
            sync.IsEnabled = false;
            syncing = true;
            status.Text = "Syncing solution…";
            try
            {
                await SyncRecoveredProjectsAsync(CancellationToken.None);
                status.Text = "Solution synced. See Build Output for details.";
            }
            catch (Exception ex)
            {
                status.Text = $"Sync failed: {ex.Message}";
                Log($"[Recovered projects] {ex.Message}");
            }
            finally
            {
                syncing = false;
                sync.IsEnabled = true;
            }
        };
        browser.ShowDialog();
    }

    private static string? FindDllMigrationScript()
    {
        // The Python x360-game-manager scripts directory is the single source of truth.
        // Never select older scripts copied into the Build Manager output/publish folder.
        string scriptsDirectory = @"C:\PycharmProjects\x360-game-manager\src\scripts";
        string launcher = Path.Combine(scriptsDirectory, "Invoke-RecoveredDllMigration.ps1");
        string migration = Path.Combine(scriptsDirectory, "Move-RecoveredDllSources.ps1");
        return File.Exists(launcher) && File.Exists(migration) ? launcher : null;
    }

    // Explicit pre-build inspection: does not compile, rewrite source, or install DLLs.
    private async void PrebuildCheck_Click(object sender, RoutedEventArgs e) => await RunXnaRedirectSelectedAsync(preview: true);
    private async void ScanXnaDlls_Click(object sender, RoutedEventArgs e) => await RunXnaRedirectSelectedAsync(preview: true);
    private async void PatchXnaDlls_Click(object sender, RoutedEventArgs e) => await RunXnaRedirectSelectedAsync(preview: false);

    private async Task RunXnaRedirectSelectedAsync(bool preview)
    {
        if (_cts != null) { Log("A DLL check or patch is already running. Wait for it to finish."); return; }
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more games first."); return; }
        bool force = System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift);
        if (!preview && MessageBox.Show(this,
            $"Install verified XNA-redirected DLLs for {selected.Count} selected game(s)?\nOriginal source DLLs will not be changed.",
            "Patch XNA dependencies", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        string config = Value(ConfigBox), arch = Value(TargetBox), framework = FrameworkBox.Text.Trim();
        await ExecuteAsync(async token => {
            foreach (var project in selected)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await AuditDllRecoveryAsync(project, token);
                    await ScanGameDllReferencesAsync(project, token, arch, force);
                    if (!preview)
                    {
                        SetDllPipelineForGame(project, 3, "Running", "Installing compatible DLLs");
                        bool success = await RedirectGameDllsAsync(project, config, arch, framework, false, token);
                        SetDllPipelineForGame(project, 3, success ? "Complete" : "Failed",
                            success ? "DLL patch completed" : "DLL patch failed or skipped");
                    }
                    
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Log($"{project.Name}: XNA redirection failed: {ex.Message}"); project.Status = "XNA redirect failed: " + ex.Message; }
            }
        });
    }

    // Source DLL inspection is independent of compilation and output installation.
    // It reports assembly references, not guaranteed FNA member/runtime compatibility.
    private sealed class DllScanCacheEntry
    {
        public string Fingerprint { get; set; } = "";
        public string Status { get; set; } = "";
        public string[] Messages { get; set; } = [];
    }

    private static bool IsOriginalPackageFolder(string name) =>
        name.Equals("584E07D1", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("584E07D2", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> EnumerateRecoveryProjects(string root, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string directory = pending.Pop();
            foreach (string file in Directory.EnumerateFiles(directory, "*.csproj"))
                yield return file;
            foreach (string child in Directory.EnumerateDirectories(directory))
            {
                string name = Path.GetFileName(child);
                if (IsOriginalPackageFolder(name) ||
                    name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                pending.Push(child);
            }
        }
    }

    private static string DllScanFingerprint(string root, string core, string buildCache, string arch, CancellationToken token)
    {
        var paths = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            try
            {
                foreach (var child in Directory.EnumerateDirectories(dir))
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(child);
                    if (IsOriginalPackageFolder(name) || name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("XnaRedirect-", StringComparison.OrdinalIgnoreCase)) continue;
                    pending.Push(child);
                }
                foreach (var file in Directory.EnumerateFiles(dir, "*.dll"))
                {
                    token.ThrowIfCancellationRequested();
                    paths.Add(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An inaccessible directory must never produce a reusable cache entry.
                throw new IOException("Cannot fingerprint DLL directory: " + dir, ex);
            }
        }
        var builder = new StringBuilder("DLL-SCAN-V2|" + arch + "|" + root + "\n");
        foreach (var path in paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            builder.Append(path).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
        }
        // Include verifier and framework binaries, including Build Manager's cached builds.
        var tools = new[] { Path.Combine(core, "tools", "XnaAssemblyRedirector") };
        foreach (var directory in tools.Append(Path.Combine(core, "FNA"))
                                       .Append(Path.Combine(core, "FNA.NetStub"))
                                       .Append(buildCache))
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var file in Directory.EnumerateFiles(directory, "*.dll", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                if (directory == buildCache && Path.GetFileName(file) is not ("FNA.dll" or "FNA.NetStub.dll"))
                    continue;
                if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;
                var info = new FileInfo(file);
                builder.Append(file).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
            }
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private async Task ScanGameDllReferencesAsync(GameProject project, CancellationToken token, string arch, bool force = false)
    {
        string root = Path.GetDirectoryName(Path.GetFullPath(project.Path))!;
        string core = Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!;
        string cacheDirectory = Path.Combine(Path.GetDirectoryName(LibraryStorage.SettingsPath)!, "dll-scan-cache-v3");
        string cacheKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
        string cachePath = Path.Combine(cacheDirectory, cacheKey + ".json");
        string? fingerprint = null;
        try { fingerprint = await Task.Run(() => DllScanFingerprint(root, core, _storage.BuildCache, arch, token), token); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log("DLL cache disabled for this scan: " + ex.Message); }
        if (!force && fingerprint != null && File.Exists(cachePath))
        {
            try
            {
                var cached = System.Text.Json.JsonSerializer.Deserialize<DllScanCacheEntry>(await File.ReadAllTextAsync(cachePath, token));
                if (cached != null && cached.Fingerprint == fingerprint)
                {
                    Log($"[DLL cache hit] {project.Name} — unchanged DLLs and verifier inputs.");
                    foreach (string message in cached.Messages) Log(message);
                    project.Status = cached.Status;
                    return;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log("DLL cache read failed; rescanning: " + ex.Message); }
        }
        Log($"[DLL cache miss] {project.Name} — scanning original libraries.");
        var captured = new List<string>();
        void ScanLog(string message) { Log(message); captured.Add(message); }
        await ScanGameDllReferencesUncachedAsync(project, arch, token, ScanLog);
        if (fingerprint != null && !project.Status.Contains("failed", StringComparison.OrdinalIgnoreCase) &&
            !project.Status.Contains("incomplete", StringComparison.OrdinalIgnoreCase) &&
            !project.Status.Contains("missing", StringComparison.OrdinalIgnoreCase) &&
            !project.Status.Contains("unavailable", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Directory.CreateDirectory(cacheDirectory);
                var entry = new DllScanCacheEntry { Fingerprint = fingerprint, Status = project.Status, Messages = captured.ToArray() };
                string temp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllTextAsync(temp, System.Text.Json.JsonSerializer.Serialize(entry), token);
                File.Move(temp, cachePath, true);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log("DLL cache write failed: " + ex.Message); }
        }
    }

    private async Task ScanGameDllReferencesUncachedAsync(GameProject project, string arch, CancellationToken token, Action<string> ScanLog)
    {
        string root = Path.GetDirectoryName(Path.GetFullPath(project.Path))!;
        ScanLog($"=== DLL compatibility: {project.Name} ===");
        var report = await Task.Run(() =>
        {
            var dlls = new List<string>();
            var xnaFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var xnaFiles = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            int unreadable = 0;
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                string folder = pending.Pop();
                try
                {
                    foreach (string child in Directory.EnumerateDirectories(folder))
                    {
                        string name = Path.GetFileName(child);
                        if (IsOriginalPackageFolder(name) || name is "bin" or "obj" or ".git" ||
                            name.StartsWith("XnaRedirect-", StringComparison.OrdinalIgnoreCase)) continue;
                        pending.Push(child);
                    }
                    foreach (string dll in Directory.EnumerateFiles(folder, "*.dll"))
                    {
                        token.ThrowIfCancellationRequested();
                        dlls.Add(dll);
                        try
                        {
                            using var asm = AssemblyDefinition.ReadAssembly(dll);
                            var refs = asm.MainModule.AssemblyReferences
                                .Where(r => r.Name.StartsWith("Microsoft.Xna.Framework", StringComparison.OrdinalIgnoreCase))
                                .Select(r => r.Name + " " + r.Version).Distinct().ToArray();
                            if (refs.Length == 0) continue;
                            xnaFolders.Add(folder);
                            if (!xnaFiles.TryGetValue(folder, out var files)) xnaFiles[folder] = files = [];
                            files.Add(dll);
                            ScanLog($"[XNA reference] {Path.GetRelativePath(root, dll)}: {string.Join(", ", refs)}");
                        }
                        catch (Exception ex)
                        {
                            unreadable++;
                            ScanLog($"[Uninspectable DLL] {Path.GetRelativePath(root, dll)}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                { ScanLog($"[Cannot access] {folder}: {ex.Message}"); unreadable++; }
            }
            return (count: dlls.Count, folders: xnaFolders.OrderBy(p => p).ToArray(), xnaFiles, unreadable);
        }, token);
        ScanLog($"DLL inventory: {report.count} DLL(s), {report.folders.Length} folder(s) containing XNA references, {report.unreadable} inspection issue(s).");
        if (report.folders.Length == 0)
        {
            project.Status = report.unreadable == 0 ? "DLL compatibility: no legacy XNA references" : "DLL compatibility: incomplete scan";
            return;
        }

        string core = Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!;
        string tool = Path.Combine(core, "tools", "XnaAssemblyRedirector", "bin", "Release", "net9.0", "XnaAssemblyRedirector.dll");
        if (!File.Exists(tool))
            tool = Path.Combine(core, "tools", "XnaAssemblyRedirector", "bin", "Debug", "net9.0", "XnaAssemblyRedirector.dll");
        if (!File.Exists(tool))
        {
            ScanLog("[Verification unavailable] Build tools/XnaAssemblyRedirector first: " + tool);
            project.Status = "DLL compatibility: verification tool missing";
            return;
        }
        string? Locate(string assembly, string projectFolder)
        {
            // Prefer build-cache outputs, which correspond to the Build Manager's active builds.
            foreach (string baseDir in new[] { _storage.BuildCache, Path.Combine(core, projectFolder) })
            {
                if (!Directory.Exists(baseDir)) continue;
                try
                {
                    var matches = Directory.EnumerateFiles(baseDir, assembly, SearchOption.AllDirectories)
                        .Where(p => !p.Contains(Path.DirectorySeparatorChar + "ref" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(p => p.Contains(Path.DirectorySeparatorChar + "x64" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ==
                            arch.Equals("x64", StringComparison.OrdinalIgnoreCase))
                        .ThenByDescending(File.GetLastWriteTimeUtc).ToArray();
                    if (matches.Length > 0) return matches[0];
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ScanLog("DLL lookup: " + ex.Message); }
            }
            return null;
        }
        string? fna = Locate("FNA.dll", "FNA");
        string? stub = Locate("FNA.NetStub.dll", "FNA.NetStub");
        if (fna == null || stub == null)
        {
            ScanLog($"[Verification unavailable] FNA: {fna ?? "not found"}; NetStub: {stub ?? "not found"}. Build both libraries first.");
            project.Status = "DLL compatibility: FNA/NetStub binaries missing";
            return;
        }
        int unsupported = 0, failed = 0;
        var verifiedSets = new HashSet<string>(StringComparer.Ordinal);
        foreach (string folder in report.folders)
        {
            token.ThrowIfCancellationRequested();
            // Equivalence is checked across scanned directories.
            // Hash only XNA-dependent DLLs, not unrelated assets.
            string signature = await Task.Run(() =>
            {
                var parts = report.xnaFiles[folder].OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .Select(file => Path.GetFileName(file).ToUpperInvariant() + ":" +
                        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))));
                return string.Join("|", parts);
            }, token);
            if (!verifiedSets.Add(signature))
            {
                ScanLog("[Duplicate DLL set] " + Path.GetRelativePath(root, folder) + " — identical libraries already verified; skipped.");
                continue;
            }
            ScanLog("=== Verify XNA DLLs: " + Path.GetRelativePath(root, folder) + " ===");
            var messages = new List<string>();
            int exit = await ProcessRunner.RunAsync("dotnet",
                [tool, "--mode", "verify", "--input", folder, "--fna", fna, "--netstub", stub],
                core, line => { ScanLog(line); messages.Add(line); }, token);
            if (exit != 0) failed++;
            // The redirector reports UNSUPPORTED when a referenced XNA type cannot map.
            if (messages.Any(line => line.Contains("UNSUPPORTED", StringComparison.OrdinalIgnoreCase))) unsupported++;
        }
        project.Status = failed > 0 ? $"DLL compatibility: verification failed in {failed} folder(s)" :
            unsupported > 0 ? $"DLL compatibility: unsupported XNA types in {unsupported} folder(s)" :
            report.unreadable > 0 ? "DLL compatibility: verified XNA types; some DLLs unreadable" :
            "DLL compatibility: XNA types verified (members/runtime unverified)";
        ScanLog(project.Name + ": " + project.Status);
    }

    private async Task<bool> RedirectGameDllsAsync(GameProject project, string config, string arch,
        string framework, bool preview, CancellationToken token)
    {
        string core = Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!;
        string script = Path.Combine(core, "tools", "XnaAssemblyRedirector", "Install-XnaRedirectedDlls.ps1");
        string gameRoot = _storage.GameFolder(project.Path);
        if (!Directory.Exists(gameRoot))
            gameRoot = Path.GetDirectoryName(Path.GetFullPath(project.Path))!;
        Log($"{project.Name}: scanning original DLLs under {gameRoot} (root-first discovery).");
        // Build Manager publishes playable games directly into _storage.GameFolder.
        // Prefer that real output over stale archive/bin copies.
        string playable = _storage.GameFolder(project.Path);
        string output;
        if (Directory.Exists(playable) &&
            Directory.EnumerateFiles(playable, "*.exe", SearchOption.TopDirectoryOnly).Any())
        {
            output = playable;
            Log($"{project.Name}: using playable build output: {output}");
        }
        else
        {
            string bin = Path.Combine(Path.GetDirectoryName(project.Path)!, "bin");
            if (!Directory.Exists(bin)) { Log($"{project.Name}: DLLs verified; installation deferred until a successful build creates an output directory."); return false; }
            var candidates = Directory.EnumerateDirectories(bin, "*", SearchOption.AllDirectories)
                .Where(d => {
                    var parts = Path.GetRelativePath(bin, d).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    return parts.Any(p => p.Equals(config, StringComparison.OrdinalIgnoreCase)) &&
                        parts.Any(p => p.Equals(arch, StringComparison.OrdinalIgnoreCase)) &&
                        (string.IsNullOrWhiteSpace(framework) || parts.Any(p => p.Equals(framework, StringComparison.OrdinalIgnoreCase)));
                })
                .Where(d => Directory.EnumerateFiles(d, "*.exe", SearchOption.TopDirectoryOnly).Any())
                .ToArray();
            if (candidates.Length != 1) {
                Log($"{project.Name}: no unambiguous {arch}/{config} executable output (found {candidates.Length}); DLL installation deferred until build succeeds.");
                return false;
            }
            output = candidates[0];
        }
        const string platypus = "Platypus (World) (XBLIG)";
        if (Path.GetFileNameWithoutExtension(project.Path).Equals(platypus, StringComparison.OrdinalIgnoreCase))
        {
            string archive = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project.Path)!, ".."));
            string dependencies = Path.Combine(archive, "Recovered DLL Projects", "By Game", platypus, "Dependencies");
            string[] names = { "PackedImageContent_Win.dll", "AnimationModelContentWin.dll" };
            // Use the same validated assemblies the migrated project compiles against.
            if (names.Any(name => !File.Exists(Path.Combine(dependencies, name))))
            {
                Log($"[Platypus] Missing repaired dependencies in {dependencies}. Restore the migration outputs.");
                return false;
            }
            foreach (string name in names)
            {
                token.ThrowIfCancellationRequested();
                string sourceDll = Path.Combine(dependencies, name);
                string deployedDll = Path.Combine(output, name);
                if (preview)
                {
                    Log($"[Platypus] Would deploy {sourceDll} to {deployedDll}");
                    continue;
                }
                File.Copy(sourceDll, deployedDll, overwrite: true);
                using var sourceStream = File.OpenRead(sourceDll);
                using var deployedStream = File.OpenRead(deployedDll);
                if (!System.Security.Cryptography.SHA256.HashData(sourceStream)
                    .SequenceEqual(System.Security.Cryptography.SHA256.HashData(deployedStream)))
                {
                    Log($"[Platypus] Repaired DLL verification failed: {deployedDll}");
                    return false;
                }
                Log($"[Platypus] Verified repaired DLL: {deployedDll}");
            }
            return true;
        }
        if (!File.Exists(script)) { Log("XNA discovery installer missing: " + script); return false; }
        Log($"{project.Name}: {(preview ? "discovering" : "patching")} XNA dependencies in {output}");
        var args = new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
            "-GameRoot", gameRoot, "-TargetDirectory", output };
        if (preview) args.Add("-WhatIf");
        int exit = await ProcessRunner.RunAsync("powershell.exe", args, core, Log, token);
        if (exit != 0) { Log($"{project.Name}: redirector exit code {exit}"); return false; }
        Log($"{project.Name}: XNA dependency {(preview ? "discovery" : "installation")} completed.");
        return true;
    }

    private void GameLibraryHelp_Click(object sender, RoutedEventArgs e)
    {
        var background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(15, 23, 42));
        var panelBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59));
        var muted = new SolidColorBrush(System.Windows.Media.Color.FromRgb(203, 213, 225));
        var accent = new SolidColorBrush(System.Windows.Media.Color.FromRgb(147, 197, 253));
        var dialog = new Window
        {
            Title = "Game DLL compatibility · Help",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 600,
            Height = 510,
            MinWidth = 460,
            MinHeight = 370,
            Background = background,
            Foreground = Brushes.White,
            ShowInTaskbar = false
        };
        var layout = new DockPanel { Margin = new Thickness(20) };
        dialog.Content = layout;
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        var close = new Button { Content = "Close", MinWidth = 100, Padding = new Thickness(14, 7, 14, 7),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235)), Foreground = Brushes.White };
        close.Click += (_, _) => dialog.Close();
        footer.Children.Add(close);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        layout.Children.Add(scroll);
        var content = new StackPanel();
        scroll.Content = content;
        content.Children.Add(new TextBlock { Text = "Game DLL compatibility", FontSize = 23, FontWeight = FontWeights.Bold,
            Foreground = accent, Margin = new Thickness(0, 0, 0, 6) });
        content.Children.Add(new TextBlock { Text = "Automatic XNA library compatibility checking after a successful Build or Rebuild.",
            TextWrapping = TextWrapping.Wrap, Foreground = muted, Margin = new Thickness(0, 0, 0, 14) });
        void Section(string heading, string explanation)
        {
            var border = new Border { Background = panelBrush, CornerRadius = new CornerRadius(7),
                Padding = new Thickness(13, 10, 13, 10), Margin = new Thickness(0, 0, 0, 9) };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = heading, FontWeight = FontWeights.SemiBold,
                Foreground = accent, Margin = new Thickness(0, 0, 0, 4) });
            stack.Children.Add(new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap,
                Foreground = muted });
            border.Child = stack;
            content.Children.Add(border);
        }
        Section("1 · Discover", "Finds original game DLL dependencies and scans legacy Microsoft.Xna.Framework references.");
        Section("2 · Verify", "Checks whether referenced types can be mapped to FNA and FNA.NetStub. This does not guarantee runtime compatibility.");
        Section("3 · Install safely", "Installs supported redirected DLL copies into the selected game's build output. Original source DLLs are preserved.");
        Section("4 · Review results", "Unsupported libraries, skipped dependencies, output paths and warnings are written to the Build Output tab.");
        Section("When does it run?", "Source DLL reference inventory runs before Build / Rebuild, even if compilation fails. Installation runs only after successful Build / Rebuild. Scan XNA DLLs performs the independent inventory; Patch XNA DLLs invokes the installer.");
        dialog.ShowDialog();
    }

    private async void Build_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more projects."); return; }
        var action = Value(ActionBox).ToLowerInvariant();
        if (action is "build" or "rebuild") ClearLog();
        bool redirectAfterBuild = true; // Automatic after successful Build/Rebuild; manual post-build retry also available.
        Log($"DLL recovery references are audited before Build/Rebuild; XNA DLL installation is attempted after successful compilation; action: {action}.");
        await ExecuteAsync(async token =>
        {
            foreach (var project in selected)
            {
                token.ThrowIfCancellationRequested();
                if (action != "restore" && _activeGameProjects.Contains(Path.GetFullPath(project.Path)))
                {
                    Log($"Skipped {project.Name}: close the running game before {action}.");
                    continue;
                }
                string context = $"{Value(ConfigBox)} / {Value(TargetBox)} / {Value(GameFrameworkBox)} / {Value(NetworkBackendBox)}";
                string operation = char.ToUpperInvariant(action[0]) + action[1..];
                project.Status = $"In progress: {operation} ({context})";
                if (action is "build" or "rebuild")
                    SetDllPipelineForGame(project, 0, "Running", "Inspecting DLL dependencies before build");
                SetDllPipelineForGame(project, 2, "Running", $"Build action: {operation}");
                var warnings = new ConcurrentDictionary<string, byte>();
                var errors = new ConcurrentDictionary<string, byte>();
                void BuildOutput(string line)
                {
                    string diagnostic = line.Trim();
                    const System.Text.RegularExpressions.RegexOptions ignoreCase =
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase;
                    if (System.Text.RegularExpressions.Regex.IsMatch(diagnostic, @"\berror\s+\w+\s*:", ignoreCase))
                    {
                        if (errors.TryAdd(diagnostic, 0)) Log(line);
                        return;
                    }
                    if (System.Text.RegularExpressions.Regex.IsMatch(diagnostic, @"\bwarning\s+\w+\s*:", ignoreCase))
                    {
                        if (warnings.TryAdd(diagnostic, 0)) Log(line);
                        return;
                    }
                    Log(line);
                }
                try
                {
                if (action is "build" or "rebuild")
                {
                    var auditTimer = Stopwatch.StartNew();
                    try { await AuditDllRecoveryAsync(project, token); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception scanError) { Log($"WARNING: DLL recovery audit unavailable: {scanError.Message}"); }
                    finally { Log($"[TIMING] DLL recovery audit: {auditTimer.Elapsed.TotalSeconds:F2}s"); }
                }
                token.ThrowIfCancellationRequested();
                Log("[BUILD] Preparing framework and network profile.");
                string core=Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!;
                var profile=GameBuildProfiles.Prepare(project.Path,Value(GameFrameworkBox),Value(NetworkBackendBox),Value(MonoGamePlatformBox),MonoGameVersionBox.Text.Trim(),core,_storage.BuildCache);
                Log($"Build profile: {profile.Framework} / {profile.Network}. Project and submission metadata are unchanged.");
                if(profile.ConvertXna && action is not ("clean" or "restore")) {
                    if(ConvertXna3BuildBox.IsChecked!=true && ConvertSceneBuildBox.IsChecked!=true)throw new InvalidOperationException("Choose at least one XNA source conversion option.");
                    string repair=Path.Combine(AppContext.BaseDirectory,"scripts","repair_xna3.py");if(!File.Exists(repair))repair=_storage.ScriptPath("repair_xna3.py");
                    if(!File.Exists(repair))throw new FileNotFoundException("The bundled XNA source converter is missing.",repair);
                    Log("Source conversion backup: "+GameBuildProfiles.BackupConversion(project.Path));
                    var conversion=new List<string>{"-3","-X","utf8",repair,Path.GetDirectoryName(project.Path)!};
                    if(ConvertXna3BuildBox.IsChecked==true)conversion.Add("--convert-xna3");if(ConvertSceneBuildBox.IsChecked==true)conversion.Add("--cron-bloom");
                    int converted=await ProcessRunner.RunAsync("py.exe",conversion,Path.GetDirectoryName(project.Path)!,Log,token);
                    if(converted!=0)throw new InvalidOperationException("XNA source conversion failed; build was not started. Restore from the logged backup if needed.");
                }
                var args = new List<string>();
                bool vs = UseVsBox.IsChecked == true;
                string exe = vs ? MsbuildPathBox.Text.Trim() : "dotnet";
                if (vs && !File.Exists(exe)) throw new FileNotFoundException("Specify an existing MSBuild.exe path.", exe);
                if (!vs) args.Add(action == "restore" ? "restore" : "build");
                args.Add(project.Path);
                _storage.Archive = Path.GetFullPath(RootBox.Text.Trim());
                if (vs) args.Add(action switch { "rebuild" => "-t:Rebuild", "clean" => "-t:Clean", "restore" => "-t:Restore", _ => "-t:Build" });
                else if (action == "rebuild") args.Add("-t:Rebuild");
                else if (action == "clean") args.Add("-t:Clean");
                string buildRuntime = CompatibleRuntimeIdentifier(Value(TargetBox), RuntimeBox.Text);
                if (!string.Equals(buildRuntime, RuntimeBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
                    Log($"RuntimeIdentifier corrected for {Value(TargetBox)}: {RuntimeBox.Text.Trim()} -> {buildRuntime}");
                var properties = GameBuildPropertyArguments(project.Path, Value(ConfigBox), Value(TargetBox),
                    FrameworkBox.Text.Trim(), buildRuntime, profile.Arguments);
                args.AddRange(properties);
                if (!string.IsNullOrWhiteSpace(DefineConstantsBox.Text))
                    Log("Note: DefineConstants overrides the project's evaluated symbols for this build.");
                if (action != "restore" && !vs && NoRestoreBox.IsEnabled && NoRestoreBox.IsChecked == true) args.Add("--no-restore");
                Log($"> {exe} {string.Join(" ", args.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a))}");
                    string workingDirectory = vs ? Path.GetDirectoryName(project.Path)! : _storage.SdkWorkingDirectory(project.Path);
                    long projectModifiedTicks = action is "build" or "rebuild"
                        ? File.GetLastWriteTimeUtc(project.Path).Ticks : 0;
                    int code = await ProcessRunner.RunAsync(exe, args, workingDirectory, BuildOutput, token);
                    if (action is "build" or "rebuild")
                        SaveRebuilderBuildResult(project.Path, code, context, projectModifiedTicks);
                    if (code == 0 && (action is "build" or "rebuild"))
                    {
                        try
                        {
                            string name = await EvaluateGameAssemblyNameAsync(exe, vs, project.Path,
                                workingDirectory, properties, token);
                            Log($"[LAUNCH] Evaluated AssemblyName: {name}");
                        }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            Log($"WARNING: Could not refresh AssemblyName for {project.Name}: {error.Message}");
                        }
                    }
                    _latestBuildErrors[Path.GetFullPath(project.Path)] = errors.Keys.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray();
                    SetDllPipelineForGame(project, 2, code == 0 ? "Complete" : "Failed",
                        $"{operation} finished with exit code {code}; {errors.Count} errors, {warnings.Count} warnings");
                    if (redirectAfterBuild && code == 0 && (action is "build" or "rebuild"))
                    {
                        Log($"=== XNA DLL redirection: {project.Name} [{Value(ConfigBox)}/{Value(TargetBox)}] ===");
                        bool redirected = await RedirectGameDllsAsync(project, Value(ConfigBox),
                            Value(TargetBox), FrameworkBox.Text.Trim(), false, token);
                        SetDllPipelineForGame(project, 3, redirected ? "Complete" : "Failed",
                            redirected ? "Post-build DLL redirection finished" : "Post-build DLL redirection failed or was skipped");
                        if (!redirected)
                        {
                            project.Status = "Build succeeded; XNA DLL redirection failed or skipped — see log";
                            Log($"WARNING: {project.Name}: build succeeded but XNA redirection did not complete.");
                            continue;
                        }
                    }
                    else if (redirectAfterBuild && (action is "clean" or "restore"))
                        Log("XNA DLL redirection skipped for Clean/Restore.");
                    else if (redirectAfterBuild && code != 0)
                        Log("XNA DLL installation deferred: build failed. Pre-build DLL inventory above remains valid; no DLLs were modified.");
                    project.Status = code == 0
                        ? $"{operation} succeeded ({context}); {warnings.Count} warning(s)" + (action == "clean" ? "; outputs cleaned — rebuild before running" : "")
                        : $"{operation} failed ({context}); exit {code}, {errors.Count} error(s), {warnings.Count} warning(s) — see build log";
                }
                catch (OperationCanceledException) { project.Status = $"{operation} cancelled ({context})"; throw; }
                catch (Exception ex) { project.Status = $"{operation} failed ({context}): {ex.GetBaseException().Message}"; throw; }
            }
        });
    }
    private void SaveRebuilderBuildResult(string projectPath, int exitCode, string context, long projectModifiedTicks)
    {
        string? temp = null;
        try
        {
            string fullPath = Path.GetFullPath(projectPath);
            string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant())));
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "IndieGames.BuildManager", "build-results");
            Directory.CreateDirectory(directory);
            string result = Path.Combine(directory, key + ".json");
            temp = result + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(new
            {
                exitCode,
                context,
                builtAt = DateTimeOffset.UtcNow,
                projectModifiedTicks
            }));
            File.Move(temp, result, overwrite: true);
        }
        catch (Exception error)
        {
            Log($"Could not record the Rebuilder build result: {error.Message}");
        }
        finally
        {
            try { if (temp != null) File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void InjectStartup_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more projects."); return; }
        if (MessageBox.Show($"Inject startup diagnostics into {selected.Count} selected project(s)? Source backups will be created.",
            "Confirm source changes", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        foreach (var project in selected)
        {
            try { Log($"{project.Name}: {StartupDiagnosticsInjector.Inject(project.Path)}"); }
            catch (Exception ex) { Log($"{project.Name}: {ex.Message}"); }
        }
    }

    private void InjectFnaVersions_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more projects."); return; }
        foreach (var project in selected)
        {
            try { Log($"{project.Name}: {StartupDiagnosticsInjector.InjectVersions(project.Path)}"); }
            catch (Exception ex) { Log($"{project.Name}: {ex.Message}"); }
        }
    }

    private async void RepairWindowTitle_Click(object sender, RoutedEventArgs e)
    {
        var selected=Selected();
        if(selected.Count==0) { Log("Select game rows first."); return; }
        await ExecuteAsync(async token => {
            foreach(var project in selected)
            {
                token.ThrowIfCancellationRequested();
                Log(project.Name+": "+await Task.Run(()=>GameTitleRepair.Apply(project.Path),token));
            }
        });
    }

    private void XnaRepairHelp_Click(object sender, RoutedEventArgs e) => SharingHelpWindow.ShowXnaHelp(this);
    private async void InstallOverlay_Click(object sender, RoutedEventArgs e)
    {
        var selected=Selected();if(selected.Count==0){Log("Select one or more game rows first.");return;}
        string core=Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!;
        await ExecuteAsync(async token=>{
            foreach(var game in selected){token.ThrowIfCancellationRequested();try{var result=await Task.Run(()=>GameOverlayInstaller.Install(game.Path,core,token),token);Log($"{game.Name}: {result.Status} — {result.Message}");if(result.Backup!=null)Log("Overlay backup: "+result.Backup);}catch(OperationCanceledException){throw;}catch(Exception ex){Log($"{game.Name}: overlay installation failed — {ex.GetBaseException().Message}");}}
        });
    }
    private void ConvertXnaBinary_Click(object sender, RoutedEventArgs e) => new XnaConversionWindow(_storage, Selected().FirstOrDefault()?.Path) { Owner=this }.ShowDialog();
    private void OpenGameLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string folder=GameProcessLauncher.DefaultLogDirectory; Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute=true });
        }
        catch(Exception ex) { Log("Could not open game logs: "+ex.Message); }
    }

    private void ProjectsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GameSelectionCount == null) return;
        var selected = Selected();
        var project = ProjectsGrid.SelectedItem as GameProject;
        if (_architectureReady && selected.Count == 1 && project != null)
        {
            _loadingBuildPreferences = true;
            try
            {
                var preferences = ProjectBuildPreferences.Load(project.Path);
                void Choose(ComboBox box, string value) => box.SelectedItem = box.Items.Cast<ComboBoxItem>()
                    .FirstOrDefault(item => item.Content?.ToString() == value) ?? box.Items[0];
                Choose(GameFrameworkBox, preferences.Framework);
                Choose(NetworkBackendBox, preferences.Network);
                Choose(MonoGamePlatformBox, preferences.MonoPlatform);
                MonoGameVersionBox.Text = preferences.MonoVersion;
            }
            catch (Exception error)
            {
                GameFrameworkBox.SelectedIndex = NetworkBackendBox.SelectedIndex = MonoGamePlatformBox.SelectedIndex = 0;
                Log($"Could not load build preferences for {project.Name}: {error.Message}");
            }
            finally { _loadingBuildPreferences = false; }
            _updatingArchitecture = true;
            try
            {
                // Multiple conditional choices cannot populate a single build option.
                string architecture = project.PlatformTarget.Trim();
                if (architecture is "x86" or "x64" or "AnyCPU")
                {
                    ChooseBuildArchitecture(architecture);
                }
                if (!project.RuntimeIdentifier.Contains(';'))
                    RuntimeBox.Text = CompatibleRuntimeIdentifier(architecture, project.RuntimeIdentifier);
                if (!project.TargetFramework.Contains(';') && !project.TargetFramework.Contains("$("))
                    FrameworkBox.Text = project.TargetFramework;
            }
            finally { _updatingArchitecture = false; }
        }
        UpdateBuildArchitectureRows();
        UpdateBuildProfileOptions();
        GameSelectionCount.Text = selected.Count == 0 ? "Select games to build or repair" :
            $"{selected.Count} game{(selected.Count == 1 ? "" : "s")} selected";
        OpenSelectedFolderButton.IsEnabled = project != null;
        BumpVersionButton.IsEnabled = selected.Count == 1;
        AddToSolutionButton.IsEnabled = selected.Count > 0;
        RemoveFromSolutionButton.IsEnabled = selected.Count > 0;
        SelectedGameName.Text = project?.Name ?? "No game selected";
        RefreshDllPipeline();
        SelectedGameFolderBox.Text = project == null ? "Select a row to see its folder" :
            Path.GetDirectoryName(Path.GetFullPath(project.Path))!;
        SelectedGameFolderBox.ToolTip = SelectedGameFolderBox.Text;
        SelectedGameDetails.Text = project == null ? "" :
            $"{Path.GetFileName(project.Path)} · {Display(project.TargetFramework)} · {Display(project.PlatformTarget)}" +
            (string.IsNullOrWhiteSpace(project.RuntimeIdentifier) ? "" : $" · {project.RuntimeIdentifier}") +
            (selected.Count > 1 ? $" · +{selected.Count - 1} other selected" : "");
        static string Display(string value) => string.IsNullOrWhiteSpace(value) ? "Project default" : value;
    }

    private void OpenSelectedFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ProjectsGrid.SelectedItem is not GameProject project) return;
        string folder = Path.GetDirectoryName(Path.GetFullPath(project.Path))!;
        if (!Directory.Exists(folder)) { Log($"Folder not found: {folder}"); return; }
        try { Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true }); }
        catch (Exception ex) { Log($"Could not open folder: {ex.Message}"); }
    }

    private void BumpVersion_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) { Log("Wait for the current operation to finish before changing the version."); return; }
        var selected = Selected();
        if (selected.Count != 1) return;
        var project = selected[0];
        Version current;
        try { current = ProjectVersionUpdater.Read(project.Path); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Game version", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

        var dialog = new Window
        {
            Title = $"Bump Version — {project.Name}",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = Background,
            Foreground = Foreground
        };
        var content = new StackPanel { Margin = new Thickness(18) };
        content.Children.Add(new TextBlock { Text = $"Current version: {current}" });
        content.Children.Add(new TextBlock { Text = "New executable version", Margin = new Thickness(0, 12, 0, 4) });
        var version = new TextBox
        {
            Text = current.Build < ushort.MaxValue
                ? $"{current.Major}.{current.Minor}.{Math.Max(0, current.Build) + 1}"
                : current.ToString()
        };
        content.Children.Add(version);
        content.Children.Add(new TextBlock { Text = "Rebuild the game to apply the new version.", Margin = new Thickness(0, 8, 0, 0) });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var save = new Button { Content = "Save Version", IsDefault = true, MinWidth = 105, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 75 };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        content.Children.Add(buttons);
        save.Click += (_, _) =>
        {
            try
            {
                ProjectVersionUpdater.Apply(project.Path, version.Text);
                project.Status = "Version saved; rebuild";
                Log($"Saved executable version {version.Text.Trim()} for {project.Name}. Rebuild to apply it.");
                dialog.DialogResult = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(dialog, ex.Message, "Game version", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        dialog.Content = content;
        dialog.Loaded += (_, _) => { version.Focus(); version.SelectAll(); };
        dialog.ShowDialog();
    }

    private void UpdateSolutionLabel()
    {
        SelectedSolutionName.Text = string.IsNullOrWhiteSpace(_storage.Solution) ? "Set solution in settings" : Path.GetFileName(_storage.Solution) + " · green rows are in the solution";
        SelectedSolutionName.ToolTip = _storage.Solution;
        EffectsScriptBox.Text = _storage.ScriptPath("Convert-XnbEffects.ps1");
        ScriptBox.Text = _storage.ScriptPath("fix_sdk1005.ps1");
    }

    private async void AddToSolution_Click(object sender, RoutedEventArgs e) => await UpdateSolutionAsync(true);
    private async void RemoveFromSolution_Click(object sender, RoutedEventArgs e) => await UpdateSolutionAsync(false);

    private async Task UpdateSolutionAsync(bool add)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select project rows first."); return; }
        string solution = _storage.Solution;
        if (string.IsNullOrWhiteSpace(solution) || !File.Exists(solution)) {
            Log($"Configured solution not found: {solution}. Update the solution path in Settings.");
            return;
        }
        await ExecuteAsync(async token => {
            try { await SolutionProjects.UpdateAsync(solution, selected.Select(p => p.Path), add, Log, token); await RefreshSolutionMembershipAsync(true); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log($"Solution update failed: {ex.Message}"); }
        });
    }

    private async Task RefreshSolutionMembershipAsync(bool force=false)
    {
        if (_checkingMembership) { _membershipPending |= force; return; }
        _checkingMembership=true;
        string solution=_storage.Solution, previous=_membershipStamp ?? "";
        try
        {
            var snapshot=await Task.Run(() => {
                var info=new FileInfo(solution);
                string stamp=solution + "|" + (info.Exists ? info.LastWriteTimeUtc.Ticks + ":" + info.Length : "missing");
                return !force && stamp==previous ? null : new { Stamp=stamp, Members=SolutionMembership.Read(solution) };
            });
            if (snapshot == null || solution != _storage.Solution || Dispatcher.HasShutdownStarted) return;
            foreach (var project in _projects) project.IsInSolution=snapshot.Members.Contains(Path.GetFullPath(project.Path));
            _membershipStamp=snapshot.Stamp; _membershipError=null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Xml.XmlException)
        {
            if (_membershipError!=ex.Message) { Log("Could not refresh solution membership: " + ex.Message); _membershipError=ex.Message; }
        }
        finally
        {
            _checkingMembership=false;
            if (_membershipPending) { _membershipPending=false; _=RefreshSolutionMembershipAsync(true); }
        }
    }

    private bool RepairWindowsPlatformWarning(string project, string diagnostics, bool preview)
    {
        if (!diagnostics.Split('\n').Any(line =>
                line.Contains("warning CA1416:", StringComparison.OrdinalIgnoreCase) &&
                line.TrimEnd().EndsWith("[" + project + "]", StringComparison.OrdinalIgnoreCase) &&
                line.Contains("reachable on all platforms", StringComparison.OrdinalIgnoreCase)))
            return false;

        var xml = System.Xml.Linq.XDocument.Load(project);
        string? Property(string name)
        {
            var values = xml.Root!.Elements()
                .Where(group => group.Name.LocalName == "PropertyGroup")
                .SelectMany(group => group.Elements().Where(element => element.Name.LocalName == name))
                .ToArray();
            return values.Length == 1 &&
                   values[0].Attribute("Condition") == null &&
                   values[0].Parent!.Attribute("Condition") == null
                ? values[0].Value.Trim()
                : null;
        }

        if (!string.Equals(Property("GenerateAssemblyInfo"), "false", StringComparison.OrdinalIgnoreCase) ||
            xml.Descendants().Any(node => node.Name.LocalName == "TargetFrameworks"))
            return false;
        var framework = System.Text.RegularExpressions.Regex.Match(Property("TargetFramework") ?? "",
            @"^net(?:[5-9]|[1-9]\d+)\.0-windows(?<version>\d+(?:\.\d+){1,3})?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!framework.Success)
            return false;

        string? declaredMinimum = Property("SupportedOSPlatformVersion");
        if (declaredMinimum == null &&
            xml.Descendants().Any(node => node.Name.LocalName == "SupportedOSPlatformVersion"))
            return false;
        string version = declaredMinimum ??
            (framework.Groups["version"].Success ? framework.Groups["version"].Value : "7.0");
        if (!Version.TryParse(version, out var minimum) || minimum < new Version(7, 0))
            return false;

        string file = Path.Combine(Path.GetDirectoryName(project)!, "WarningFixer.WindowsPlatform.g.cs");
        if (File.Exists(file))
        {
            Log($"Review CA1416: platform annotation file already exists. Check that the project compiles {file}");
            return false;
        }
        Log($"{(preview ? "PREVIEW" : "FIX")}: {file} · declare Windows {minimum} for CA1416");
        if (!preview)
        {
            using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(stream);
            writer.WriteLine($"[assembly: System.Runtime.Versioning.SupportedOSPlatform(\"windows{minimum}\")]");
        }
        return true;
    }

    private async Task<int> RunWarningFixerAsync(string project, bool preview, CancellationToken token)
    {
        Log("Warning Fixer: building to collect current diagnostics…");
        var output = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var arguments = new[] { "build", project, "-t:Rebuild", "-c", Value(ConfigBox), "-p:Platform=" + Value(TargetBox), "-v:q", "-p:GenerateFullPaths=true" };
        int exit = await ProcessRunner.RunAsync("dotnet", arguments, Path.GetDirectoryName(project)!, line => output.Enqueue(line), token);
        string log = string.Join(Environment.NewLine, output);
        var plan = SourceWarningFixer.Plan(log, Path.GetDirectoryName(project)!);
        bool platformRepair = RepairWindowsPlatformWarning(project, log, preview);
        foreach (var file in plan.Files) Log($"{(preview ? "PREVIEW" : "FIX")}: {file.Path} · {file.Count} safe change(s)");
        foreach (var group in plan.Review.GroupBy(line => System.Text.RegularExpressions.Regex.Match(line, @"\b(?:CS\d+|SYSLIB\d+)\b").Value))
            Log($"Review: {group.Key} · {group.Count()} warning(s) require a source-specific decision.");
        string reportDirectory = Path.Combine(_storage.BuildCache, "warning-reports", LibraryStorage.ProjectKey(project));
        Directory.CreateDirectory(reportDirectory);
        string report = Path.Combine(reportDirectory, DateTime.Now.ToString("yyyyMMdd-HHmmss-fffffff") + ".txt");
        File.WriteAllText(report, log + Environment.NewLine + "REQUIRES REVIEW" + Environment.NewLine + string.Join(Environment.NewLine, plan.Review));
        Log("Warning report: " + report);
        if (!preview && (plan.Files.Count > 0 || platformRepair))
        {
            if (plan.Files.Count > 0)
                Log("Warning repair backups: " + SourceWarningFixer.Apply(plan, Path.GetDirectoryName(project)!));
            exit = await ProcessRunner.RunAsync("dotnet", arguments, Path.GetDirectoryName(project)!, Log, token);
        }
        Log($"Warning Fixer: {plan.Files.Sum(file => file.Count) + (platformRepair ? 1 : 0)} {(preview ? "planned" : "applied")} change(s); build exit {exit}.");
        if (exit != 0 && preview) Log("Preview completed; the game has build errors. See the report for details.");
        return preview ? 0 : exit;
    }

    private async Task<int> RunDeepNullabilityAsync(string project, bool preview, CancellationToken token)
    {
        string folder = Path.GetDirectoryName(project)!;
        Log("Deep Nullability Analysis: resolving the project's source files, references and build symbols…");
        var output = new ConcurrentQueue<string>();
        int exit = await ProcessRunner.RunAsync("dotnet", ["msbuild", project, "-target:ResolveReferences",
            "-getItem:Compile,ReferencePath", "-getProperty:DefineConstants,LangVersion,Nullable",
            "-p:Platform=" + Value(TargetBox), "-p:Configuration=" + Value(ConfigBox), "-nologo", "-v:q"], folder, output.Enqueue, token);
        if (exit != 0) { foreach (var line in output) Log(line); return exit; }
        string json = string.Join(Environment.NewLine, output);
        int start = json.IndexOf('{');
        if (start < 0) throw new IOException("MSBuild did not return the evaluated project for deep analysis.");
        Log("Deep Nullability Analysis: tracing CS8618 members and checking proposed annotations with the compiler…");
        var plan = await Task.Run(() => DeepNullabilityAnalyzer.Plan(json[start..], folder, token), token);
        string directory = Path.Combine(_storage.BuildCache, "warning-reports", LibraryStorage.ProjectKey(project));
        Directory.CreateDirectory(directory);
        string report = Path.Combine(directory, "deep-nullability-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fffffff") + ".json");
        File.WriteAllText(report, System.Text.Json.JsonSerializer.Serialize(new { plan.WarningCount, plan.Findings, plan.Blockers,
            PlannedFiles = plan.Repairs.Files.Select(f => new { f.Path, f.Count }) }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        Log($"Deep Nullability Analysis: {plan.WarningCount} CS8618 warnings; {plan.Findings.Count} members; {plan.Repairs.Files.Sum(f => f.Count)} safe annotations. Report: {report}");
        foreach (var group in plan.Findings.GroupBy(f => f.Status)) Log($"{group.Key}: {group.Count()} member(s).");
        if (plan.Blockers.Count > 0) { Log("Source compilation is incomplete; no automatic edits are permitted. See report for blockers."); return 1; }
        if (preview || plan.Repairs.Files.Count == 0) return 0;
        token.ThrowIfCancellationRequested();
        Log("Deep analysis backups: " + SourceWarningFixer.Apply(plan.Repairs, folder));
        exit = await ProcessRunner.RunAsync("dotnet", ["build", project, "-c", Value(ConfigBox), "-p:Platform=" + Value(TargetBox), "-v:q"], folder, Log, token);
        if (exit != 0) {
            foreach (var file in plan.Repairs.Files)
                if (File.ReadAllText(file.Path) == file.Updated) File.WriteAllBytes(file.Path, file.Original);
            Log("Deep nullability edits reverted after the build failed; backups and analysis report are retained.");
        }
        return exit;
    }
    private async void RepairXnbReferences_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more games first."); return; }
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        string script = _storage.ScriptPath("Repair-XnbAssemblyReferences.ps1");
        if (!File.Exists(script)) {
            MessageBox.Show(this, "Missing fixer: " + script, "XNB assembly repair", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var choice = MessageBox.Show(this,
            "YES: Apply XNB reference repairs to selected games.\nNO: Preview repairs (-WhatIf).\nCANCEL: Do nothing.\n\nThis version does not delete C# source files or create compatibility assemblies.",
            "Repair XNB Assembly References", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
        if (choice == MessageBoxResult.Cancel) return;
        bool preview = choice == MessageBoxResult.No;
        string prefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var names = selected.Select(p => Path.GetFullPath(p.Path))
            .Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetRelativePath(archive, p).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0) { Log("No selected projects are inside the archive."); return; }
        OutputTabs.SelectedIndex = 0;
        await ExecuteAsync(async token => {
            foreach (string name in names) {
                token.ThrowIfCancellationRequested();
                Log($"=== XNB assembly {(preview ? "preview" : "repair")}: {name} ===");
                var args = new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                    "-Root", archive, "-Game", name };
                if (preview) args.Add("-WhatIf");
                int exit = await ProcessRunner.RunAsync("powershell.exe", args, archive, Log, token);
                Log($"XNB repair {name}: exit {exit}");
                if (exit != 0) break;
            }
        });
    }

    private async void BatchXnaFixes_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await BatchXnaFixesCoreAsync(sender, e);
        }
        catch (OperationCanceledException)
        {
            Log("Repair cancelled.");
        }
        catch (Exception ex)
        {
            Log(ex.ToString());
            MessageBox.Show(this, ex.GetBaseException().Message,
                "Repair failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task BatchXnaFixesCoreAsync(object sender, RoutedEventArgs e)
    {
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        if (!Directory.Exists(archive)) { Log($"Archive not found: {archive}"); return; }
        // Use the selected rows in the main grid; group multiple projects
        // belonging to the same game so the repair is applied once per game folder.
        string archivePrefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var games = Selected()
            .Select(p => Path.GetFullPath(p.Path))
            .Where(path => path.StartsWith(archivePrefix, StringComparison.OrdinalIgnoreCase))
            .Select(path => {
                string recoveredByGame = Path.Combine(archive, "Recovered DLL Projects", "By Game");
                string recoveredPrefix = Path.TrimEndingDirectorySeparator(recoveredByGame) + Path.DirectorySeparatorChar;
                if (path.StartsWith(recoveredPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string gameName = Path.GetRelativePath(recoveredByGame, path)
                        .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                    string folder = Path.Combine(archive, gameName);
                    string expected = Path.Combine(folder, gameName + ".csproj");
                    string? parent = File.Exists(expected) ? expected :
                        Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.csproj").OrderBy(file => file, StringComparer.OrdinalIgnoreCase).FirstOrDefault() : null;
                    return new { Name = gameName, Folder = folder, Project = parent ?? "" };
                }
                string relative = Path.GetRelativePath(archive, path);
                string topFolder = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                return new { Name = topFolder, Folder = Path.Combine(archive, topFolder), Project = path };
            })

            .Where(g => g.Project.Length > 0)            .GroupBy(g => g.Folder, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (games.Count == 0) {
            MessageBox.Show(this, "Select one or more game rows first.", "Batch repairs");
            return;
        }
        string script;
        try
        {
            script = _storage.ScriptPath("Xna-Repair-Functions.ps1");
        }
        catch (System.IO.FileNotFoundException)
        {
            script = _storage.ScriptPath("XnaRepairFunctions.ps1");
        }

        var buildErrors = games.SelectMany(g => _latestBuildErrors.TryGetValue(g.Project, out var lines)
            ? lines : Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var selectedProjectPaths = Selected().Select(p => Path.GetFullPath(p.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string recoveredBase = Path.Combine(archive, "Recovered DLL Projects", "By Game");
        var repairTargets = games.Select(game => new RepairCenterWindow.RepairTarget(
            game.Name, game.Folder, game.Project, game.Name, Recovered: false,
            InitiallyChecked: selectedProjectPaths.Contains(game.Project) ||
                !selectedProjectPaths.Any(path => path.StartsWith(
                    Path.Combine(recoveredBase, game.Name) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)))).ToList();
        var knownTargets = repairTargets.Select(target => target.Project).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var game in games)
        {
            string root = Path.Combine(recoveredBase, game.Name);
            if (!Directory.Exists(root)) continue;
            foreach (string project in EnumerateRecoveryProjects(root, CancellationToken.None)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileNameWithoutExtension(project);
                if (name.EndsWith(".WindowsXna31", StringComparison.OrdinalIgnoreCase) ||
                    !knownTargets.Add(project))
                    continue;
                repairTargets.Add(new RepairCenterWindow.RepairTarget(
                    name, Path.GetDirectoryName(project)!, project, game.Name, Recovered: true,
                    InitiallyChecked: selectedProjectPaths.Contains(project)));
            }
        }
        var dialog = new RepairCenterWindow(games.Select(g => g.Name).ToArray(),
            repairTargets.Select(target => target.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            buildErrors) { Owner = this };
        dialog.ConfigureRepairTargets(repairTargets);
        WindowAppearance.SizeToWorkArea(dialog);
        if (dialog.ShowDialog() != true) return;
        var selectedGames = dialog.SelectedRepairTargets;
        var selectedFixers = dialog.SourceRepairs
            .Select(fix => string.Equals(fix, "Python:fix_xna_bloom_component", StringComparison.OrdinalIgnoreCase)
                ? "Repair-XnaBloomComponent"
                : fix)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // Python repair identifiers are not PowerShell functions.
        var pythonFixers = selectedFixers
            .Where(f => f.StartsWith("Python:", StringComparison.OrdinalIgnoreCase))
            .Select(f => f["Python:".Length..].Trim())
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        selectedFixers = selectedFixers
            .Where(f => !f.StartsWith("Python:", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var selectedSdkFixers = dialog.SdkRepairs;
        bool repairXna3 = selectedFixers.Contains("Repair-Xna3");
        bool repairCronBloom = selectedFixers.Contains("Repair-CronBloom");
        bool repairAmbiguities = selectedFixers.Contains("Repair-Ambiguities");
        bool repairWarnings = selectedFixers.Contains("Repair-Warnings");
        bool deepNullability = selectedFixers.Contains("Repair-DeepNullability");
        selectedFixers = selectedFixers.Where(fix => fix is not ("Repair-Xna3" or "Repair-CronBloom" or "Repair-Ambiguities" or "Repair-Warnings" or "Repair-DeepNullability")).ToArray();
        // Separate fixer modules are loaded only when their functions are selected.
        var separateFixerScripts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Repair-BasicEffectLightingMatrices"] = "Repair-ContentAndLighting.ps1",
            ["Repair-ContentLocaleAliases"] = "Repair-ContentAndLighting.ps1",
            ["Repair-EmbeddedResources"] = "Repair-EmbeddedResources.ps1",
            ["Repair-XnaStartupObject"] = "BuildManager.StartupObjectRepair.ps1"
        };
        var additionalScripts = selectedFixers
            .Where(separateFixerScripts.ContainsKey)
            .Select(fix => (Fixer: fix, Script: fix == "Repair-XnaStartupObject"
                ? Path.Combine(AppContext.BaseDirectory, "scripts", separateFixerScripts[fix])
                : _storage.ScriptPath(separateFixerScripts[fix])))
            .ToArray();
        foreach (var entry in additionalScripts)
        {
            if (!File.Exists(entry.Script))
            {
                MessageBox.Show(this, $"Script for {entry.Fixer} is missing: {entry.Script}", "Repair Center");
                return;
            }
        }
        bool needsMainFixerScript = selectedFixers.Any(fix => !separateFixerScripts.ContainsKey(fix));
        string xna3Script = Path.Combine(AppContext.BaseDirectory, "scripts", "repair_xna3.py");
        bool sdkDoRestore = dialog.RestorePackages;
        bool sdkDoClean = dialog.CleanIntermediates;
        bool sdkFixRids = dialog.SetRuntimeIdentifiers;
        string sdkScript = _storage.ScriptPath("BuildSdkRepairs.ps1");
        if (needsMainFixerScript && !File.Exists(script)) {
            MessageBox.Show(this, "Source repair script is missing: " + script, "Repair Center"); return;
        }
        if (selectedSdkFixers.Length > 0 && !File.Exists(sdkScript)) {
            MessageBox.Show(this, "SDK repair script is missing: " + sdkScript, "Repair Center"); return;
        }
        string sdkFramework = string.IsNullOrWhiteSpace(FrameworkBox.Text)
            ? "net9.0-windows" : FrameworkBox.Text.Trim();
        string sdkPlatform = Value(TargetBox);
        if (sdkPlatform is not ("x64" or "x86")) sdkPlatform = "x64";
        bool whatIf = dialog.PreviewOnly;
        OutputTabs.SelectedIndex = 0;
        await ExecuteAsync(async token => {
            int succeeded = 0, failed = 0;
            foreach (var game in selectedGames) {
                var sdkFixersForTarget = game.Recovered ? Array.Empty<string>() : selectedSdkFixers;
                if (game.Recovered)
                    Log($"[RECOVERED PROJECT] {game.Name} · {game.GameName} · {game.Folder}");
                if (game.Recovered && selectedSdkFixers.Length > 0)
                    Log("[SKIP] Game SDK actions are disabled for recovered projects.");

                token.ThrowIfCancellationRequested();
                Log($"=== {(whatIf ? "PREVIEW" : "REPAIR")}: {game.Name} ===");
                // Run a wrapper using -Command so the function-only .ps1 can be dot-sourced.
                // EncodedCommand avoids escaping game names with quotes/apostrophes.
                string quote(string value) => "'" + value.Replace("'", "''") + "'";
                string commands = "$ErrorActionPreference='Stop'; " +
                    "if (" + (selectedFixers.Length > 0 ? "$true" : "$false") + ") { " +
                    (needsMainFixerScript ? ". " + quote(script) + "; " : "") +
                    string.Concat(additionalScripts.Select(entry => ". " + quote(entry.Script) + "; ")) +
                    "foreach($fix in @(" + string.Join(",", selectedFixers.Select(quote)) + ")) { " +
                    "if(-not (Get-Command $fix -CommandType Function -ErrorAction SilentlyContinue)) { throw \"Missing fixer: $fix\" }; " +
                    "$repairParams = @{ Root = " + quote(game.Folder) + "; ErrorAction = 'Stop' }; " +
                    (whatIf ? "$repairParams.WhatIf = $true; " : "") +
                    "Write-Host ('Repairing ' + (($fix -replace '^Repair-', '') -creplace '(?<=[a-z0-9])(?=[A-Z])', ' ')); " +
                    "try { & $fix @repairParams; if(-not $?) { throw ('Fixer failed: ' + $fix) }; " +
                    "Write-Host ('[SUCCESS] ' + $fix) } catch { Write-Host ('[FAILED] ' + $fix + ': ' + $_.Exception.Message); throw } " +
                    "} }; ";
                if (sdkFixersForTarget.Length > 0) {
                    if (whatIf) {
                        commands += "Write-Host 'PREVIEW: SDK fixes are listed but NOT executed (they do not support -WhatIf).'; " +
                            "Write-Host " + quote("SDK: " + string.Join(", ", sdkFixersForTarget)) + "; ";
                    } else {
                        commands += ". " + quote(sdkScript) + "; " +
                            "$game=" + quote(game.Folder) + "; " +
                            "$framework=" + quote(sdkFramework) + "; " +
                            "$platform=" + quote(sdkPlatform) + "; ";
                        foreach (string fix in sdkFixersForTarget) {
                            string sdkCommand = fix switch {
                                "Repair-NetSdk1005" =>
                                    "Repair-NetSdk1005 -Root " + quote(archive) +
                                    " -ProjectName " + quote(game.Name) + " -Framework $framework; ",
                                "Repair-SharedProjectAssets" =>
                                    "Repair-SharedProjectAssets -Game $game" +
                                    (sdkDoRestore ? " -Restore" : "") +
                                    (sdkDoClean ? " -Clean" : "") +
                                    (sdkFixRids ? " -FixRuntimeIdentifiers" : "") + "; ",
                                "Repair-SDK1047" =>
                                    "Repair-SDK1047 -Game $game -Framework $framework -Platform $platform" +
                                    (sdkDoClean ? " -Clean" : "") + "; ",
                                "Repair-SDK1032" =>
                                    "Repair-SDK1032 -Game $game -Framework $framework -Platform $platform" +
                                    (sdkDoRestore ? " -Restore" : "") + "; ",
                                "Rename-DllProjects" => "Rename-DllProjects -Game $game; ",
                                "Rename-DllProjects-Restore" => "Rename-DllProjects -Game $game -Restore; ",
                                "Format-XbligProjects" => "Format-XbligProjects -Game $game; ",
                                _ => ""
                            };
                            if (sdkCommand.Length == 0) continue;
                            commands += "Write-Host " + quote("[SDK REPAIR] Function: " + fix) + "; " +
                                "Write-Host " + quote("[SDK REPAIR] Command: " + sdkCommand.Trim()) + "; " +
                                sdkCommand + "if(-not $?) { throw " + quote("SDK fixer failed: " + fix) + " }; " +
                                "Write-Host " + quote("[SUCCESS] " + fix) + "; ";
                        }
                    }
                }
                // Repair output uses a single text stream.
                string repairOutput = "try { & { " + commands + " } *>&1 | ForEach-Object { " +
                    "if ($_ -is [System.Management.Automation.InformationRecord]) { " +
                    "if ($_.Tags -contains 'PSHOST') { [Console]::WriteLine([string]$_.MessageData.Message) } " +
                    "else { [Console]::WriteLine([string]$_.MessageData) } } " +
                    "elseif ($_ -is [System.Management.Automation.WarningRecord]) { " +
                    "[Console]::WriteLine('[WARNING] ' + $_.Message) } " +
                    "elseif ($_ -is [System.Management.Automation.ErrorRecord]) { " +
                    "[Console]::WriteLine('[ERROR] ' + ($_ | Out-String).TrimEnd()) } " +
                    "elseif ($_ -is [string]) { [Console]::WriteLine($_) } " +
                    "else { [Console]::WriteLine(($_ | Out-String).TrimEnd()) } " +
                    "}; exit 0 } catch { [Console]::WriteLine('[ERROR] ' + ($_ | Out-String).TrimEnd()); exit 1 }";
                string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(repairOutput));
                try {
                    int exit = 0;
                    if (!whatIf && (selectedFixers.Length > 0 || repairXna3 || repairCronBloom || repairAmbiguities || repairWarnings))
                        Log("Backup saved to " + GameBuildProfiles.BackupConversion(game.Project));
                    if (repairXna3 || repairCronBloom) {
                        if (!File.Exists(xna3Script))
                            xna3Script = _storage.ScriptPath("repair_xna3.py");
                        if (!File.Exists(xna3Script))
                            throw new FileNotFoundException("XNA 3.x repair script is missing.", xna3Script);
                        var arguments = new List<string> { "-3", "-X", "utf8", xna3Script, game.Folder };
                        if (repairXna3) arguments.Add("--convert-xna3");
                        if (repairCronBloom) arguments.Add("--cron-bloom");
                        if (whatIf) arguments.Add("--preview");
                        Log($"[REPAIR] Python: {string.Join(", ", arguments.Skip(4))}; Root = {game.Folder}; Preview = {whatIf}");
                        exit = await ProcessRunner.RunAsync("py.exe", arguments, game.Folder, Log, token);
                    }
                    if (exit == 0 && (selectedFixers.Length > 0 || sdkFixersForTarget.Length > 0)) {
                        exit = await ProcessRunner.RunAsync("powershell.exe",
                            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded],
                            game.Folder, Log, token);
                    }
                    // Dispatch Python repairs separately; never pass Python:* to Get-Command.
                    // The generic Python fixer convention is: script.py <game-folder>.
                    // Unknown preview contracts are deliberately skipped to prevent writes.
                    if (exit == 0)
                    {
                        foreach (string fixer in pythonFixers)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!System.Text.RegularExpressions.Regex.IsMatch(fixer, @"^[a-zA-Z][a-zA-Z0-9_]*$"))
                                throw new InvalidOperationException("Invalid Python fixer identifier: " + fixer);
                            string fileName = fixer + ".py";
                            string pythonScript = _storage.ScriptPath(fileName);
                            if (!File.Exists(pythonScript))
                                pythonScript = Path.Combine(AppContext.BaseDirectory, "scripts", fileName);
                            if (!File.Exists(pythonScript))
                                throw new FileNotFoundException("Python fixer script not found: " + fileName, pythonScript);
                            if (whatIf)
                            {
                                Log("[SKIP] Python fixer " + fixer + " (preview interface not verified; no changes made).");
                                continue;
                            }
                            Log("Repairing " + RepairDisplayName(fixer));
                            bool reportedNoChanges = false;
                            int pythonExit = await ProcessRunner.RunAsync("py.exe",
                                ["-3", "-X", "utf8", pythonScript, game.Folder], game.Folder, line =>
                                {
                                    if (IsEmptyRepairResult(line))
                                    {
                                        reportedNoChanges = true;
                                        return;
                                    }
                                    Log(line);
                                }, token);
                            if (pythonExit == 0 && reportedNoChanges)
                                Log("No changes needed - " + RepairDisplayName(fixer));
                            if (pythonExit != 0)
                            {
                                exit = pythonExit;
                                Log("[FAILED] Python fixer " + fixer + " (exit " + pythonExit + ")");
                                break;
                            }
                            if (!reportedNoChanges) Log("[SUCCESS] " + RepairDisplayName(fixer) + " completed");
                        }
                    }
                    if (exit == 0 && pythonFixers.Any(fixer =>
                        fixer is "fix_xna_vertex_elements" or "fix_xna_effect_begin_end" or
                            "fix_xna_spritebatch_begin" or "fix_xna_render_target" or
                            "fix_xna_renderstate" or "fix_graphics_render_states" or
                            "fix_graphics_vertex_declaration" or "fix_graphics_vertex_stream"))
                    {
                        string legacyFixer = _storage.ScriptPath("Repair-LegacyXnaGraphics.py");
                        if (!File.Exists(legacyFixer))
                            throw new FileNotFoundException("Legacy graphics fixer missing.", legacyFixer);
                        var legacyArgs = new List<string> { "-3", "-X", "utf8", legacyFixer, game.Folder };
                        if (!whatIf) legacyArgs.Add("--apply");
                        Log("Repairing legacy XNA graphics signatures");
                        exit = await ProcessRunner.RunAsync("py.exe", legacyArgs, game.Folder, Log, token);
                    }
                    if (exit == 0 && repairAmbiguities)
                    {
                        string ambiguityScript = _storage.ScriptPath("repair_ambiguities.py");
                        string platform = Value(TargetBox);
                        string configuration = Value(ConfigBox);
                        bool useVs = UseVsBox.IsChecked == true;
                        string engine = useVs ? MsbuildPathBox.Text.Trim() : "dotnet";
                        if (useVs && !File.Exists(engine))
                            throw new FileNotFoundException("Specify an existing MSBuild.exe path.", engine);

                        _storage.Archive = Path.GetFullPath(RootBox.Text.Trim());
                        string core = Path.GetDirectoryName(Path.GetFullPath(_storage.Solution))!;
                        var profile = GameBuildProfiles.Prepare(game.Project, Value(GameFrameworkBox),
                            Value(NetworkBackendBox), Value(MonoGamePlatformBox), MonoGameVersionBox.Text.Trim(),
                            core, _storage.BuildCache);
                        string runtime = CompatibleRuntimeIdentifier(platform, RuntimeBox.Text);
                        var buildArguments = new List<string>();
                        if (!useVs) buildArguments.Add("build");
                        buildArguments.Add(game.Project);
                        if (useVs) buildArguments.Add("-t:Build");
                        buildArguments.AddRange(GameBuildPropertyArguments(game.Project, configuration, platform,
                            FrameworkBox.Text.Trim(), runtime, profile.Arguments));
                        buildArguments.AddRange(["-nologo", "-v:q", "-p:GenerateFullPaths=true"]);
                        if (!useVs && NoRestoreBox.IsEnabled && NoRestoreBox.IsChecked == true)
                            buildArguments.Add("--no-restore");

                        string workingDirectory = useVs ? Path.GetDirectoryName(game.Project)! :
                            _storage.SdkWorkingDirectory(game.Project);
                        string buildContext = System.Text.Json.JsonSerializer.Serialize(new
                        {
                            command = new[] { engine }.Concat(buildArguments),
                            cwd = workingDirectory
                        });
                        Log($"Ambiguous Types: collecting diagnostics with {configuration} / {platform} / {profile.Framework} / {profile.Network}.");
                        var arguments = new List<string> { "-3", "-X", "utf8", ambiguityScript,
                            "--project", game.Project, "--build-context", buildContext };
                        if (!whatIf) arguments.Add("--apply");
                        exit = await ProcessRunner.RunAsync("py.exe", arguments, game.Folder, Log, token);
                    }
                    if (exit == 0 && (repairWarnings || deepNullability) &&
                        (File.Exists(Path.Combine(game.Folder, "Highscores", "HighscoreComponent.cs")) ||
                         File.Exists(Path.Combine(game.Folder, "HighscoreComponent.cs"))))
                    {
                        string highscoreFixer = _storage.ScriptPath("Repair-SharedHighscoreNullability.ps1");
                        var arguments = new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy",
                            "Bypass", "-File", highscoreFixer, "-Root", game.Folder };
                        if (whatIf) arguments.Add("-WhatIf");
                        exit = await ProcessRunner.RunAsync("powershell.exe", arguments, game.Folder, Log, token);
                    }
                    if (exit == 0 && repairWarnings)
                        exit = await RunWarningFixerAsync(game.Project, whatIf, token);
                    if (exit == 0 && deepNullability)
                        exit = await RunDeepNullabilityAsync(game.Project, whatIf, token);
                    if (exit == 0) succeeded++; else { failed++; Log($"FAILED: {game.Name} (exit {exit})"); }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { failed++; Log($"FAILED: {game.Name}: {ex.Message}"); }
            }
            string result = failed == 0 ? "Repair complete" : "Repair failed";
            string mode = whatIf ? " (preview)" : "";
            Log($"{result}{mode} - {succeeded} game(s) completed, {failed} failed.");
        });
    }

    private async void RecoverPcmWaveBanks_Click(object sender, RoutedEventArgs e, bool install)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more game rows first."); return; }
        if (install && MessageBox.Show(this,
            "Replace selected games' Content XWB banks with PCM-rebuilt copies?\n\n" +
            "Original banks will be backed up and a recovery report written. Rebuild the game afterward.",
            "Install recovered PCM wave banks", MessageBoxButton.YesNo,
            MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        string prefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var folders = selected.Select(p => Path.GetFullPath(p.Path))
            .Select(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(archive, Path.GetRelativePath(archive, path)
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
                : Path.GetDirectoryName(path)!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        await ExecuteAsync(async token =>
        {
            foreach (string folder in folders)
            {
                token.ThrowIfCancellationRequested();
                string content = Path.Combine(folder, "Content");
                if (!Directory.Exists(content)) { Log("[AUDIO] Missing Content folder: " + content); continue; }
                Log($"=== PCM XACT recovery: {Path.GetFileName(folder)} ({(install ? "install" : "preview")}) ===");
                SetMediaRecoveryStatus(selected, prefix, folder, AudioRecoveryStage, "Running", "See Build Output for progress.");
                var results = await WaveBankConverter.RecoverFromDecodedAsync(content, Log, token, install);
                SetMediaRecoveryStatus(selected, prefix, folder, AudioRecoveryStage, results.Any(r => r.Status == "Failed") ? "Failed" : results.Any(r => r.Status == "Staged") ? "Review" : results.Any(r => r.Status == "Installed") ? "Complete" : "Not needed", "See Build Output for details.");
                Log($"[AUDIO] {results.Count(r => r.Status is "Staged" or "Installed")} rebuilt; " +
                    $"{results.Count(r => r.Status == "Failed")} failed; " +
                    $"{results.Count(r => r.Status == "Skipped")} skipped.");
                if (install) Log("[AUDIO] Rebuild and redeploy the game to update its runtime Content directory.");
            }
        });
    }

    private async void ConvertWaveBanks_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more game rows first."); return; }
        string decoder = WaveBankDecoderBox.Text.Trim();
        if (!File.Exists(decoder)) { Log($"Wave bank decoder not found: {decoder}"); return; }
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        string prefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var folders = selected.Select(p => Path.GetFullPath(p.Path))
            .Select(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(archive, Path.GetRelativePath(archive, path)
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
                : Path.GetDirectoryName(path)!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await ExecuteAsync(async token =>
        {
            foreach (string folder in folders)
            {
                token.ThrowIfCancellationRequested();
                string content = Path.Combine(folder, "Content");
                if (!Directory.Exists(content)) { Log($"SKIP: No Content folder: {folder}"); continue; }
                Log($"=== Converting wave banks: {Path.GetFileName(folder)} ===");
                SetMediaRecoveryStatus(selected, prefix, folder, AudioRecoveryStage, "Running", "See Build Output for progress.");
                var results = await WaveBankConverter.ConvertAsync(content, decoder, Log, token);
                SetMediaRecoveryStatus(selected, prefix, folder, AudioRecoveryStage, results.Any(r => r.Status == "Failed") ? "Failed" : results.Any(r => r.Status == "Converted") ? "Complete" : "Not needed", "See Build Output for details.");
                Log($"Wave banks: {results.Count(r => r.Status == "Converted")} converted, " +
                    $"{results.Count(r => r.Status == "Skipped")} already PCM, {results.Count(r => r.Status == "Failed")} failed. " +
                    "Rebuild the game to copy updated wave banks to bin.");
            }
        });
    }

    private async void ConvertXnbFonts_Click(object sender, RoutedEventArgs e)
        => await ConvertGraphicsContentAsync(textures: false);

    private void RoundLineLab_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var root = @"C:\source\Indie-Games-Core\tools\FnaShaderDemo\ShaderDemo.Browser\bin";
            var candidates = new[]
            {
                System.IO.Path.Combine(root, @"Release\net10.0-windows\ShaderDemo.Browser.exe"),
                System.IO.Path.Combine(root, @"Debug\net10.0-windows\ShaderDemo.Browser.exe")
            };
            var executable = candidates.FirstOrDefault(System.IO.File.Exists);
            if (executable == null)
            {
                Log("RoundLine Lab: ShaderDemo.Browser.exe not found. Build ShaderDemo.Browser first.");
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = executable,
                Arguments = "--roundline-lab",
                WorkingDirectory = System.IO.Path.GetDirectoryName(executable)!,
                UseShellExecute = true
            });
            Log("Opened RoundLine Parameter Laboratory.");
        }
        catch (Exception ex) { Log("RoundLine Lab: " + ex.Message); }
    }

    private async void ShaderDemos_Click(object sender, RoutedEventArgs e)
    {
        try { await ShaderDemoLauncher.OpenAsync(Log); }
        catch (Exception error) { Log("Shader demo browser: " + error.Message); }
    }

    private async void ConvertVideos_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more game rows first."); return; }
        string ffmpeg = AudioFfmpegBox.Text.Trim();
        if (!File.Exists(ffmpeg)) { Log("FFmpeg not found: " + ffmpeg); return; }
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        string prefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var projects = selected.Select(p => new { Project = Path.GetFullPath(p.Path) })
            .Select(p => new
            {
                p.Project,
                Folder = p.Project.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    ? Path.Combine(archive, Path.GetRelativePath(archive, p.Project)
                        .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
                    : Path.GetDirectoryName(p.Project)!
            })
            .GroupBy(p => p.Folder, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First()).ToList();
        await ExecuteAsync(async token =>
        {
            foreach (var game in projects)
            {
                string content = Path.Combine(game.Folder, "Content");
                if (!Directory.Exists(content)) { Log("SKIP: No Content folder: " + game.Folder); continue; }
                Log("=== Converting videos: " + Path.GetFileName(game.Folder) + " ===");
                var results = await VideoConverterImproved.ConvertAsync(content, ffmpeg, Log, token);
                Log($"Videos: {results.Count(r => r.Status == "Converted")} converted/upgraded, " +
                    $"{results.Count(r => r.Status == "Skipped")} current, " +
                    $"{results.Count(r => r.Status == "Failed")} failed.");
                if (results.Any(r => r.Status == "Failed"))
                {
                    Log("Deployment skipped because one or more conversions failed. Existing game videos preserved.");
                    continue;
                }
                string installed = _storage.GameFolder(game.Project);
                var deployed = await VideoConverterImproved.DeployAsync(content, installed, Log, token);
                Log($"Installed videos: {deployed.Updated} updated, {deployed.Current} already current, " +
                    $"{deployed.Failed} failed. Restart the game to reload videos.");
            }
        });
    }

    private async void ConvertXnbTextures_Click(object sender, RoutedEventArgs e)
        => await ConvertGraphicsContentAsync(textures: true);

    private async void ConvertXnbModels_Click(object sender, RoutedEventArgs e)
        => await ConvertGraphicsContentAsync(textures: false, models: true);

    private async Task ConvertGraphicsContentAsync(bool textures, bool models = false)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more game rows first."); return; }
        string extractor = EffectsExtractorBox.Text.Trim();
        if (!File.Exists(extractor)) { Log($"XNB extractor not found: {extractor}"); return; }
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        string prefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var folders = selected.Select(p => Path.GetFullPath(p.Path))
            .Select(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(archive, Path.GetRelativePath(archive, path)
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
                : Path.GetDirectoryName(path)!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await ExecuteAsync(async token =>
        {
            foreach (string folder in folders)
            {
                token.ThrowIfCancellationRequested();
                string content = Path.Combine(folder, "Content");
                if (!textures && !models)
                {
                    await ConvertGameFontsAsync(folder, content, extractor, token);
                    continue;
                }
                if (!Directory.Exists(content)) { Log($"SKIP: No Content folder: {folder}"); continue; }
                string kind = models ? "Models" : textures ? "Textures" : "Fonts";
                Log($"=== Converting {kind}: {Path.GetFileName(folder)} ===");
                if (models)
                {
                    await ConvertModelsAsync(folder, content, extractor, token);
                    continue;
                }
                var results = await Task.Run(() =>
                    SpriteFontConverter.ConvertTextures(content, extractor, Log, token), token);
                Log($"{kind}: {results.Count(r => r.Status == "Converted")} converted, " +
                    $"{results.Count(r => r.Status == "Skipped")} up to date, {results.Count(r => r.Status == "Failed")} failed. " +
                    "Rebuild the game to copy updated content to bin.");
            }
        });
    }

    private async Task ConvertGameFontsAsync(
        string folder, string content, string extractor, CancellationToken token)
    {
        string shared = Path.Combine(folder, "SharedContent");
        string[] roots = new[] { content, shared }.Where(Directory.Exists).ToArray();
        if (roots.Length == 0)
        {
            Log($"[SKIP] No Content or SharedContent folder: {folder}");
            return;
        }

        Log($"=== Converting Fonts: {Path.GetFileName(folder)} ===");
        int converted = 0;
        int skipped = 0;
        int failed = 0;
        foreach (string root in roots)
        {
            token.ThrowIfCancellationRequested();
            Log($"[FONT] Scanning {root}");
            var results = await Task.Run(() =>
                SpriteFontConverter.ConvertFonts(root, extractor, Log, token), token);
            converted += results.Count(r => r.Status == "Converted");
            skipped += results.Count(r => r.Status == "Skipped");
            failed += results.Count(r => r.Status == "Failed");
        }

        Log($"Fonts: {converted} converted, {skipped} up to date, {failed} failed. " +
            "Rebuild the game to deploy updated fonts.");
    }

    private async Task ConvertModelsAsync(string folder, string content, string extractor, CancellationToken token)
    {
        string modelRoot = Path.Combine(content, "Models");
        if (!Directory.Exists(modelRoot))
        {
            Log($"[SKIP] No Content\\Models folder: {folder}");
            return;
        }

        var candidates = new List<string>();
        foreach (string input in Directory.EnumerateFiles(modelRoot, "*.xnb", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            using var header = new System.IO.BinaryReader(File.OpenRead(input));
            if (header.BaseStream.Length >= 10 &&
                header.ReadByte() == 'X' && header.ReadByte() == 'N' &&
                header.ReadByte() == 'B' && header.ReadByte() == 'x')
                candidates.Add(input);
        }
        if (candidates.Count == 0)
        {
            Log("Models: no Xbox XNB assets found in Content\\Models.");
            return;
        }

        string run = Guid.NewGuid().ToString("N");
        string scratch = Path.Combine(Path.GetTempPath(), "xnb-models-" + run);
        string backupRoot = Path.Combine(folder, ".backups", "xnb-models-" + run);
        int converted = 0;
        int unchanged = 0;
        int failed = 0;
        Directory.CreateDirectory(scratch);
        try
        {
            Log($"[MODEL BATCH] Opening one extractor console for {candidates.Count} Xbox XNB files in {modelRoot}");
            int exit = await RunModelExtractorInWindowAsync(extractor, modelRoot, scratch, token);
            token.ThrowIfCancellationRequested();
            if (exit != 0)
            {
                Log($"[FAILED] Model conversion exited with code {exit}. No outputs installed.");
                return;
            }

            foreach (string input in candidates)
            {
                token.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(modelRoot, input);
                string output = Path.Combine(scratch, relative);
                string pending = input + "." + run + ".tmp";
                try
                {
                    if (!IsWindowsModel(output))
                    {
                        unchanged++;
                        Log($"[SKIP] {relative}: no verified Windows model output.");
                        continue;
                    }

                    string backup = Path.Combine(backupRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(output, pending);
                    token.ThrowIfCancellationRequested();
                    File.Replace(pending, input, backup);
                    converted++;
                    Log($"[SUCCESS] {relative}");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failed++;
                    Log($"[FAILED] {relative}: {ex.Message}");
                }
                finally
                {
                    if (File.Exists(pending)) File.Delete(pending);
                }
            }
        }
        finally
        {
            try { Directory.Delete(scratch, recursive: true); }
            catch (IOException ex) { Log($"[WARNING] Model conversion cleanup: {ex.Message}"); }
            catch (UnauthorizedAccessException ex) { Log($"[WARNING] Model conversion cleanup: {ex.Message}"); }
        }

        Log($"Models: {converted} converted, {unchanged} without verified model output, {failed} failed.");
        if (converted > 0)
            Log($"Backups: {backupRoot}. Rebuild the game to deploy converted models.");
    }

    private static async Task<int> RunModelExtractorInWindowAsync(
        string extractor, string input, string output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = Path.GetFullPath(extractor),
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(extractor))!,
            UseShellExecute = false,
            CreateNoWindow = false
        };
        foreach (string argument in new[] { "--input", input, "--output", output, "--convert-to-windows" })
            startInfo.ArgumentList.Add(argument);

        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start XNB Extractor.");
        try
        {
            await process.WaitForExitAsync(token);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            throw;
        }
    }

    private static bool IsWindowsModel(string path)
    {
        if (!File.Exists(path)) return false;

        using var reader = new System.IO.BinaryReader(File.OpenRead(path));
        if (reader.BaseStream.Length < 10 ||
            reader.ReadByte() != 'X' || reader.ReadByte() != 'N' ||
            reader.ReadByte() != 'B' || reader.ReadByte() != 'w')
            return false;
        byte version = reader.ReadByte();
        byte flags = reader.ReadByte();
        if (version is not (4 or 5) || (flags & 0xC0) != 0 ||
            reader.ReadInt32() != reader.BaseStream.Length)
            return false;

        int count = reader.Read7BitEncodedInt();
        if (count is < 1 or > 256) return false;
        var types = new string[count];
        for (int i = 0; i < count; i++)
        {
            int length = reader.Read7BitEncodedInt();
            if (length is < 1 or > 8192 || length + sizeof(int) > reader.BaseStream.Length - reader.BaseStream.Position)
                return false;
            types[i] = System.Text.Encoding.UTF8.GetString(reader.ReadBytes(length)).Split(',')[0].Trim();
            reader.ReadInt32();
        }

        if (reader.Read7BitEncodedInt() < 0) return false;
        int primary = reader.Read7BitEncodedInt();
        return primary > 0 && primary <= types.Length &&
            types[primary - 1] == "Microsoft.Xna.Framework.Content.ModelReader";
    }

    private async void RepairXmaAudio_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select a game first."); return; }
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        string prefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var folders = selected.Select(p => Path.GetFullPath(p.Path))
            .Select(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(archive, Path.GetRelativePath(archive, path)
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
                : Path.GetDirectoryName(path)!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // Python tools are installed in the Build Manager scripts folder, not necessarily
        // in LibraryStorage's shared PowerShell script location. Resolve without throwing.
        string scriptName = "Repair-XmaSoundEffects-Batch.py";
        string[] scriptCandidates =
        [
            Path.Combine(AppContext.BaseDirectory, "scripts", scriptName),
            Path.Combine(AppContext.BaseDirectory, scriptName),
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_storage.Solution)) ?? "", "IndieGames.BuildManager", "scripts", scriptName),
            Path.Combine(@"C:\PycharmProjects\x360-game-manager\src\scripts", scriptName),
            @"C:\PycharmProjects\x360-game-manager\src\audio\xma\Repair-XmaSoundEffects-Batch.py"
        ];
        string? script = scriptCandidates.FirstOrDefault(candidate =>
            File.Exists(candidate) &&
            File.Exists(Path.Combine(Path.GetDirectoryName(candidate) ?? "", "Repair-XmaSoundEffect.py")));
        if (script is null)
        {
            Log("[ERROR] XMA2 repair script not found. Checked: " + string.Join("; ", scriptCandidates));
            MessageBox.Show(this, "Repair-XmaSoundEffects-Batch.py was not found. Check the Build Output log for searched paths.",
                "XMA2 repair unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!File.Exists(script)) { Log($"Missing repair script: {script}"); return; }
        string ffmpeg = AudioFfmpegBox.Text.Trim();
        if (!File.Exists(ffmpeg)) { Log($"Missing FFmpeg: {ffmpeg}"); return; }
        string pythonExecutable;
        try
        {
            pythonExecutable = PythonLauncher.Resolve();
            Log($"XMA2 Python: {pythonExecutable}");
        }
        catch (Exception ex)
        {
            Log($"ERROR: Python unavailable: {ex.Message}");
            MessageBox.Show(this, ex.Message, "Python not found", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        await ExecuteAsync(async token =>
        {
            foreach (string folder in folders)
            {
                token.ThrowIfCancellationRequested();
                string content = Path.Combine(folder, "Content");
                if (!Directory.Exists(content)) { Log($"SKIP: {content} not found"); continue; }
                Log($"=== Repair XMA2 SoundEffects: {Path.GetFileName(folder)} ===");
                SetMediaRecoveryStatus(selected, prefix, folder, AudioRecoveryStage, "Running", "See Build Output for progress.");
                int code = await ProcessRunner.RunAsync(pythonExecutable,
                    [script, "--content", content, "--ffmpeg", ffmpeg, "--install"],
                    folder, Log, token);
                SetMediaRecoveryStatus(selected, prefix, folder, AudioRecoveryStage, code == 0 ? "Complete" : "Failed", "See Build Output for details.");
                Log(code == 0 ? "XMA2 repair complete. Rebuild to deploy PCM assets." :
                    $"XMA2 repair failed (exit {code}). See xma2-repair-reports.");
            }
        });
    }

    private async void ConvertXnbAudio_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more game rows first."); return; }
        string script = _storage.ScriptPath("Convert-XnbAudio.ps1");
        string extractor = EffectsExtractorBox.Text.Trim();
        string ffmpeg = AudioFfmpegBox.Text.Trim();
        foreach (string path in new[] { script, extractor, ffmpeg })
            if (!File.Exists(path)) { Log($"Audio conversion dependency not found: {path}"); return; }
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        string prefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var folders = selected.Select(p => Path.GetFullPath(p.Path))
            .Select(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(archive, Path.GetRelativePath(archive, path)
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
                : Path.GetDirectoryName(path)!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await ExecuteAsync(async token =>
        {
            foreach (string folder in folders)
            {
                token.ThrowIfCancellationRequested();
                string content = Path.Combine(folder, "Content");
                if (!Directory.Exists(content)) { Log($"SKIP: No Content folder: {folder}"); continue; }
                Log($"=== Converting Songs and Sounds: {Path.GetFileName(folder)} ===");
                SetMediaRecoveryStatus(selected, prefix, folder, AudioRecoveryStage, "Running", "See Build Output for progress.");
                int code = await ProcessRunner.RunAsync("powershell.exe",
                    ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                     "-ContentDirectory", content, "-ExtractorExe", extractor, "-FfmpegExe", ffmpeg, "-Install"],
                    folder, Log, token);
                SetMediaRecoveryStatus(selected, prefix, folder, AudioRecoveryStage,
                    code == 0 ? "Complete" : code == 2 ? "Not needed" : "Failed", $"Audio converter exit code {code}. See Build Output.");
                Log(code switch
                {
                    0 => "Audio converted. Rebuild the game to copy updated content to bin.",
                    2 => "Skipped: no Song or SoundEffect XNBs. Use Repairs → Wave banks for XACT wave banks.",
                    _ => "Audio conversion had failures. Review the log and audio-conversion report."
                });
            }
        });
    }

    private async void RepairKnownShaders_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more game rows first."); return; }
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        string prefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var games = selected.GroupBy(p => {
            string path = Path.GetFullPath(p.Path);
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(archive, Path.GetRelativePath(archive, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
                : Path.GetDirectoryName(path)!;
        }, StringComparer.OrdinalIgnoreCase).ToList();
        await ExecuteAsync(async token =>
        {
            foreach (var game in games)
            {
                token.ThrowIfCancellationRequested();
                string project = Path.Combine(game.Key, Path.GetFileName(game.Key) + ".csproj");
                if (!File.Exists(project)) project = game.First().Path;
                Log($"=== Known shader repairs: {Path.GetFileName(game.Key)} ===");
                SetMediaRecoveryStatus(selected, prefix, game.Key, ShaderRecoveryStage, "Running", "See Build Output for progress.");
                try
                {
                    var results = await Task.Run(() => KnownShaderRepair.RepairAsync(project, Log, token, backupRoot: CentralShaderWorkspace(archive, game.Key, "shader-repair-backups")), token);
                    SetMediaRecoveryStatus(selected, prefix, game.Key, ShaderRecoveryStage, results.Any(r => r.Status is "Unsupported" or "Conflict") ? "Review" : results.Any(r => r.Status is "Repaired" or "UpToDate") ? "Complete" : "Not needed", "See Build Output for details.");
                    Log($"Known shaders: {results.Count(r => r.Status == "Repaired")} repaired, " +
                        $"{results.Count(r => r.Status == "UpToDate")} up to date, " +
                        $"{results.Count(r => r.Status == "Unsupported")} unrecognized, " +
                        $"{results.Count(r => r.Status == "Conflict")} custom-source conflicts. Rebuild the game to deploy updated shaders.");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    SetMediaRecoveryStatus(selected, prefix, game.Key, ShaderRecoveryStage, "Failed", ex.Message);
                    Log($"Shader repair failed: {ex.Message}");
                }
            }
        });
    }


    private static string CentralShaderWorkspace(string archive, string gameFolder, string kind)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(archive));
        string parent = Path.GetDirectoryName(root)
            ?? throw new InvalidOperationException("Select an archive directory below the drive root.");
        string workspace = Path.Combine(parent, Path.GetFileName(root) + "-shader-recovery");
        string relative = Path.GetRelativePath(root, Path.GetFullPath(gameFolder));
        if (relative == "." || relative == ".." || Path.IsPathRooted(relative) ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(gameFolder).ToUpperInvariant())));
            return Path.Combine(workspace, "external", key, kind);
        }
        return Path.Combine(workspace, "games", relative, kind);
    }

    private async void RecoverShaders_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more game rows first."); return; }
        string decompiler = ShaderDecompilerBox.Text.Trim();
        if (!File.Exists(decompiler)) { Log("Decompiler project missing: " + decompiler); return; }
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        string prefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var folders = selected.Select(p => Path.GetFullPath(p.Path))
            .Select(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(archive, Path.GetRelativePath(archive, path)
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
                : Path.GetDirectoryName(path)!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        bool recurse = ShaderRecoveryRecurseBox.IsChecked == true;
        bool overwrite = ShaderRecoveryOverwriteBox.IsChecked == true;
        if (overwrite && MessageBox.Show(this,
            "Replace previously recovered HLSL and compiled review outputs? Original game XNBs will not be changed.",
            "Confirm shader recovery overwrite", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await ExecuteAsync(async token =>
        {
            foreach (string folder in folders)
            {
                token.ThrowIfCancellationRequested();
                Log("=== Recovering shader source: " + Path.GetFileName(folder) + " ===");
                SetMediaRecoveryStatus(selected, prefix, folder, ShaderRecoveryStage, "Running", "See Build Output for progress.");
                try
                {
                    string workspace = CentralShaderWorkspace(archive, folder, "shader-recovery");
                    string[] roots = ShaderContentRoots(folder);
                    foreach (string root in roots)
                    {
                        token.ThrowIfCancellationRequested();
                        string output = ShaderWorkspaceForRoot(workspace, root);
                        Log($"Shader input: {root}");
                        Log($"Shader workspace: {output}");
                        await ShaderRecovery.RunAsync(folder, decompiler, recurse, overwrite, Log, token, output,
                            contentRoot: root);
                    }
                    if (roots.Length == 0) Log($"[SKIP] No Content or SharedContent folder: {folder}");
                    SetMediaRecoveryStatus(selected, prefix, folder, ShaderRecoveryStage,
                        "Review", "Shader scan finished. See Build Output for recovered, unsupported and failed assets.");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    SetMediaRecoveryStatus(selected, prefix, folder, ShaderRecoveryStage, "Failed", ex.Message);
                    Log("Shader recovery failed: " + ex.Message);
                }
            }
        });
    }

    private async void PackageRecoveredShaders_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more game rows first."); return; }
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        string prefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var folders = selected.Select(p => Path.GetFullPath(p.Path))
            .Select(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(archive, Path.GetRelativePath(archive, path)
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
                : Path.GetDirectoryName(path)!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        bool deploy = ShaderDeployBox.IsChecked == true;
        if (deploy && MessageBox.Show(this,
            "Replace game Content XNBs with compiled recovered effects? Original assets will be backed up. " +
            "Compilation does not guarantee correct visuals. Test your game after deployment.",
            "Confirm recovered shader deployment", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await ExecuteAsync(async token =>
        {
            foreach (string folder in folders)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    Log("=== Packaging recovered shaders: " + Path.GetFileName(folder) + " ===");
                    SetMediaRecoveryStatus(selected, prefix, folder, ShaderRecoveryStage, "Running", "See Build Output for progress.");
                    string workspace = CentralShaderWorkspace(archive, folder, "shader-recovery");
                    var candidates = await Task.Run(() => ShaderDeployment.Prepare(folder, Log, token, workspace), token);
                    SetMediaRecoveryStatus(selected, prefix, folder, ShaderRecoveryStage, "Review", "See Build Output for details.");
                    if (!deploy) { Log($"Packaged {candidates.Count} effect(s) for review; no game files changed."); continue; }
                    var summary = await Task.Run(() => ShaderDeployment.Deploy(folder, candidates, Log, token, CentralShaderWorkspace(archive, folder, "shader-repair-backups")), token);
                    SetMediaRecoveryStatus(selected, prefix, folder, ShaderRecoveryStage, summary.Deployed > 0 ? "Complete" : "Review", "See Build Output for details.");
                    Log($"Deployment: {summary.Deployed} installed, {summary.Skipped} skipped. Rebuild and test the game.");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    SetMediaRecoveryStatus(selected, prefix, folder, ShaderRecoveryStage, "Failed", ex.Message);
                    Log("Shader packaging/deployment failed: " + ex.Message);
                }
            }
        });
    }

    private static string[] ShaderContentRoots(string gameFolder) =>
        new[] { Path.Combine(gameFolder, "Content"), Path.Combine(gameFolder, "SharedContent") }
            .Where(Directory.Exists).ToArray();

    private static string ShaderWorkspaceForRoot(string workspace, string root) =>
        Path.GetFileName(root).Equals("SharedContent", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(workspace, "SharedContent")
            : workspace;

    private async void ConvertXnbEffects_Click(object sender, RoutedEventArgs e)
    {
        var selected = Selected();
        if (selected.Count == 0) { Log("Select one or more game rows first."); return; }

        string script = EffectsScriptBox.Text.Trim();
        string extractor = EffectsExtractorBox.Text.Trim();
        if (!File.Exists(script)) { Log($"Effect conversion script not found: {script}"); return; }
        if (!File.Exists(extractor)) { Log($"XNB extractor not found: {extractor}"); return; }

        string decompilerProject = ShaderDecompilerBox.Text.Trim();
        if (!File.Exists(decompilerProject)) { Log("Decompiler project missing: " + decompilerProject); return; }
        string decompilerDll;
        try { decompilerDll = ShaderRecovery.FindDecompilerDll(decompilerProject); }
        catch (Exception ex) { Log("Shader classifier unavailable: " + ex.Message); return; }

        // Group projects belonging to the same archive game to avoid duplicate conversion.
        string archive = Path.GetFullPath(RootBox.Text.Trim());
        string prefix = Path.TrimEndingDirectorySeparator(archive) + Path.DirectorySeparatorChar;
        var folders = selected.Select(p => Path.GetFullPath(p.Path))
            .Select(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(archive, Path.GetRelativePath(archive, path)
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0])
                : Path.GetDirectoryName(path)!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        bool recurse = EffectsRecurseBox.IsChecked == true;
        bool overwrite = EffectsOverwriteBox.IsChecked == true;
        if (overwrite && MessageBox.Show(this,
            $"Overwrite existing extracted effects in {folders.Count} selected game(s)?",
            "Confirm overwrite", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        await ExecuteAsync(async token =>
        {
            int success = 0, failed = 0, skipped = 0;
            foreach (string folder in folders)
            {
                token.ThrowIfCancellationRequested();
                string[] roots = ShaderContentRoots(folder);
                if (roots.Length == 0)
                {
                    Log($"[SKIP] No Content or SharedContent folder: {folder}");
                    skipped++;
                    continue;
                }
                Log($"=== Converting XNB effects: {Path.GetFileName(folder)} ===");
                SetMediaRecoveryStatus(selected, prefix, folder, ShaderRecoveryStage, "Running", "See Build Output for progress.");
                string workspace = CentralShaderWorkspace(archive, folder, "effect-recovery");
                bool gameFailed = false;
                foreach (string content in roots)
                {
                    token.ThrowIfCancellationRequested();
                    Log($"Input: {content}");
                    // Explicit PowerShell array avoids -File argument-binding ambiguity.
                    static string Q(string value) => "'" + value.Replace("'", "''") + "'";
                    string command = "$ErrorActionPreference='Stop'; & " + Q(script) +
                        " -InputPath " + Q(content) +
                        " -OutputDirectory " + Q(ShaderWorkspaceForRoot(workspace, content)) +
                        " -ExtractorExe " + Q(extractor) +
                        " -DecompilerDll " + Q(decompilerDll) +
                        " -ExtractorArguments @('--input','{input}','--output','{output}','--loader','--parser','--extract')" +
                        (recurse ? " -Recurse" : "") + (overwrite ? " -Overwrite" : "") +
                        "; if (-not $?) { exit 1 }";
                    string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command));
                    var args = new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded };
                    try
                    {
                        int code = await ProcessRunner.RunAsync("powershell.exe", args, folder, Log, token);
                        if (code != 0)
                        {
                            gameFailed = true;
                            Log($"Conversion failed (exit {code}): {content}");
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { gameFailed = true; Log($"Conversion failed: {ex.Message}"); }
                }
                SetMediaRecoveryStatus(selected, prefix, folder, ShaderRecoveryStage,
                    gameFailed ? "Failed" : "Review", "See Build Output for details.");
                if (gameFailed) failed++;
                else { success++; Log("Shader scan finished. Review per-folder reports for unsupported effects."); }
            }
            Log($"XNB effects complete: {success} succeeded, {failed} failed, {skipped} skipped.");
        });
    }

    private async void Fixer_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await FixerCoreAsync(sender, e);
        }
        catch (OperationCanceledException)
        {
            Log("Repair cancelled.");
        }
        catch (Exception ex)
        {
            Log(ex.ToString());
            MessageBox.Show(this, ex.GetBaseException().Message,
                "Repair failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task FixerCoreAsync(object sender, RoutedEventArgs e)
    {
        var project = Selected().FirstOrDefault();
        if (project is null) { Log("Select a project first."); return; }
        if (!File.Exists(ScriptBox.Text)) { Log("PowerShell script not found."); return; }
        var confirm = MessageBox.Show($"Run this script?\\n{ScriptBox.Text}\\n\\nProject: {project.Name}\\n\\nReview the script parameters first. The initial integration passes no project parameters.", "Confirm fixer", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        await ExecuteAsync(async token =>
        {
            var code = await ProcessRunner.RunAsync("powershell.exe",
                ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", ScriptBox.Text],
                Path.GetDirectoryName(project.Path)!, Log, token);
            Log($"Fixer exit code: {code}");
        });
    }
}


// Display-only conversion: preserve the original MSBuild property on GameProject.
public sealed class RuntimeIdentifierDisplayConverter : System.Windows.Data.IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter,
        System.Globalization.CultureInfo culture)
    {
        string runtime = values.Length > 0 ? values[0] as string ?? "" : "";
        string platform = values.Length > 1 ? values[1] as string ?? "" : "";
        runtime = runtime.Trim();
        platform = platform.Trim();
        if (!runtime.Contains("$(", StringComparison.Ordinal))
            return runtime;

        string architecture = platform.ToLowerInvariant() switch
        {
            "x86" => "x86",
            "x64" => "x64",
            "arm64" => "arm64",
            _ => ""
        };
        if (architecture.Length == 0)
            return "Not resolved (" + runtime + ")";

        // Expand only the known architecture placeholders. Other MSBuild properties
        // need full MSBuild evaluation and must not be presented as resolved.
        string resolved = System.Text.RegularExpressions.Regex.Replace(runtime,
            @"\$\((PlatformTarget|Platform)\)", architecture,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return resolved.Contains("$(", StringComparison.Ordinal)
            ? "Not resolved (" + runtime + ")"
            : resolved;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter,
        System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
