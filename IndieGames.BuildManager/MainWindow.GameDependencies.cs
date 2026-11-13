using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Mono.Cecil;

namespace IndieGames.BuildManager;

public partial class MainWindow
{
    private sealed record DependencyNode(string Name, string Status, string Detail, List<DependencyNode> Children);

    private async void GameDependencies_Click(object sender, RoutedEventArgs e)
    {
        var game = Selected().FirstOrDefault();
        if (game is null) { Log("Select a game first."); return; }

        string project = Path.GetFullPath(game.Path);
        string build = _storage.GameFolder(project);
        string cache = _storage.BuildCache;
        using var cancellation = new CancellationTokenSource();
        var header = new TextBlock { Text = game.Name, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White };
        var detail = new TextBlock { Text = "Reading deployed assembly metadata…", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 6, 0, 12) };
        var tree = new TreeView { Background = new SolidColorBrush(Color.FromRgb(22, 33, 50)), BorderThickness = new Thickness(0), Padding = new Thickness(6) };
        var panel = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(detail, Dock.Top);
        panel.Children.Add(header);
        panel.Children.Add(detail);
        panel.Children.Add(tree);
        var window = new Window
        {
            Owner = this, Title = "Game dependencies", Content = panel,
            Width = 980, Height = 680, MinWidth = 520, MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 38)),
            ShowInTaskbar = false
        };
        void CancelDependencyScan(object? sender, EventArgs args) => cancellation.Cancel();
        window.Closed += CancelDependencyScan;
        window.Show();
        try
        {
            var roots = await Task.Run(() => ReadGameDependencyTree(project, build, cache, cancellation.Token), cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            detail.Text = build + "\nSelect a row to see its path and provenance. References are read from assembly metadata.";
            foreach (var root in roots) tree.Items.Add(CreateDependencyItem(root, true));
            tree.SelectedItemChanged += (_, args) =>
            {
                if (args.NewValue is TreeViewItem { Tag: DependencyNode node })
                    detail.Text = node.Detail;
            };
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (window.IsVisible) detail.Text = ex.Message;
        }
        finally
        {
            // The cancellation source is owned by this method and the window can outlive the scan.
            window.Closed -= CancelDependencyScan;
        }
    }

    private static TreeViewItem CreateDependencyItem(DependencyNode node, bool expanded = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = node.Name, Foreground = Brushes.WhiteSmoke, VerticalAlignment = VerticalAlignment.Center });
        var badge = node.Status switch
        {
            "Redirected to FNA" => Color.FromRgb(17, 103, 112),
            "Recompiled" => Color.FromRgb(32, 91, 154),
            "Unavailable" => Color.FromRgb(151, 59, 66),
            _ => Color.FromRgb(56, 73, 96)
        };
        row.Children.Add(new Border
        {
            Margin = new Thickness(9, 2, 4, 2), Padding = new Thickness(6, 2, 6, 2),
            Background = new SolidColorBrush(badge), CornerRadius = new CornerRadius(4),
            Child = new TextBlock { Text = node.Status, Foreground = Brushes.White, FontSize = 11 }
        });
        var item = new TreeViewItem { Header = row, Tag = node, IsExpanded = expanded, ToolTip = node.Detail };
        foreach (var child in node.Children) item.Items.Add(CreateDependencyItem(child));
        return item;
    }

    private static List<DependencyNode> ReadGameDependencyTree(string project, string build, string cache, CancellationToken token)
    {
        if (!Directory.Exists(build)) throw new DirectoryNotFoundException($"Build the game first. Output folder missing: {build}");
        string archive = Path.GetDirectoryName(project)!;
        var files = Directory.EnumerateFiles(build).Where(path =>
            Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        var assemblies = new Dictionary<string, (string Identity, AssemblyNameReference[] References, string[] Native, bool Entry)>(StringComparer.OrdinalIgnoreCase);
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var manifests = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string manifestFolder = Path.Combine(cache, "xna-redirect", "manifests");
        string stem = Path.GetFileNameWithoutExtension(project);
        if (Directory.Exists(manifestFolder))
        {
            foreach (string manifest in Directory.EnumerateFiles(manifestFolder, "*.txt"))
            {
                token.ThrowIfCancellationRequested();
                if (!Path.GetFileName(manifest).StartsWith(stem + "-", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (string line in File.ReadLines(manifest))
                {
                    token.ThrowIfCancellationRequested();
                    string path = line.Trim();
                    if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) continue;
                    string name = Path.GetFileName(path);
                    if (!manifests.TryGetValue(name, out var sources)) manifests[name] = sources = [];
                    if (!sources.Contains(path, StringComparer.OrdinalIgnoreCase)) sources.Add(path);
                }
            }
        }

        string Hash(string path)
        {
            token.ThrowIfCancellationRequested();
            if (!hashes.TryGetValue(path, out var value))
            {
                using var input = File.OpenRead(path);
                hashes[path] = value = Convert.ToHexString(SHA256.HashData(input));
            }
            return value;
        }

        foreach (string path in files.Values)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var assembly = AssemblyDefinition.ReadAssembly(path);
                var module = assembly.MainModule;
                assemblies[path] = (assembly.Name.FullName, module.AssemblyReferences.ToArray(),
                    module.ModuleReferences.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    module.EntryPoint != null);
            }
            catch (BadImageFormatException) { }
        }

        // Use deployed .deps.json project entries as evidence of source-built output.
        var projectOutputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(build, "*.deps.json"))
        {
            token.ThrowIfCancellationRequested();
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var json = document.RootElement;
            if (!json.TryGetProperty("libraries", out var libraries) ||
                !json.TryGetProperty("targets", out var targets)) continue;
            foreach (var target in targets.EnumerateObject())
            foreach (var library in target.Value.EnumerateObject())
            {
                if (!libraries.TryGetProperty(library.Name, out var entry) ||
                    !entry.TryGetProperty("type", out var type) || type.GetString() != "project" ||
                    !library.Value.TryGetProperty("runtime", out var runtime)) continue;
                foreach (var asset in runtime.EnumerateObject())
                    projectOutputs.TryAdd(Path.GetFileName(asset.Name), $"{library.Name} in {path}");
            }
        }

        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DependencyNode Visit(string path, string? requested)
        {
            token.ThrowIfCancellationRequested();
            if (!assemblies.TryGetValue(path, out var assembly))
                return new(Path.GetFileName(path), "Native file", $"Deployed file: {path}", []);
            string name = Path.GetFileName(path);
            bool fna = assembly.References.Any(r => r.Name.Equals("FNA", StringComparison.OrdinalIgnoreCase));
            string status = fna ? "References FNA" : "Deployed assembly";
            string detail = $"Deployed file: {path}\nAssembly identity: {assembly.Identity}";
            if (requested != null) detail += $"\nRequested: {requested}";
            if (manifests.TryGetValue(name, out var sources))
            {
                string? source = sources.FirstOrDefault(candidate => File.Exists(candidate) && Hash(candidate) == Hash(path));
                if (source != null)
                {
                    string? original = Path.GetDirectoryName(Path.GetDirectoryName(source));
                    original = original == null ? null : Path.Combine(original, "Original", name);
                    bool newlyUsesFna = false;
                    if (fna && original != null && File.Exists(original))
                    {
                        using var input = AssemblyDefinition.ReadAssembly(original);
                        newlyUsesFna = input.MainModule.AssemblyReferences.Any(r =>
                            r.Name.Equals("Microsoft.Xna.Framework", StringComparison.OrdinalIgnoreCase) ||
                            r.Name.StartsWith("Microsoft.Xna.Framework.", StringComparison.OrdinalIgnoreCase));
                        detail += $"\nStaged original: {original}";
                    }
                    status = newlyUsesFna ? "Redirected to FNA" : "XNA prebuild output";
                    detail += $"\nMatching prebuild output: {source}";
                }
            }
            if (status is "Deployed assembly" or "References FNA")
            {
                foreach (string folder in new[] { archive, Path.Combine(archive, "584E07D1") })
                {
                    string original = Path.Combine(folder, name);
                    if (File.Exists(original) && Hash(original) == Hash(path))
                    {
                        status = "Archive copy";
                        detail += $"\nMatching archive file: {original}";
                        break;
                    }
                }
            }
            if (status is ("Deployed assembly" or "References FNA") &&
                projectOutputs.TryGetValue(name, out var projectEvidence))
            {
                status = "Recompiled";
                detail += $"\nProject output recorded by: {projectEvidence}";
                if (assembly.Entry) detail += $"\nSelected game project: {project}";
            }
            if (assembly.Entry && status is ("Deployed assembly" or "References FNA"))
            {
                status = "Game assembly";
                detail += $"\nSelected game project: {project}";
            }
            if (!expanded.Add(path)) return new(name, status, detail + "\nDependencies listed at the first occurrence.", []);

            var children = new List<DependencyNode>();
            foreach (var reference in assembly.References.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (files.TryGetValue(reference.Name + ".dll", out var dependency) &&
                    assemblies.TryGetValue(dependency, out var target))
                {
                    children.Add(string.Equals(reference.FullName, target.Identity, StringComparison.OrdinalIgnoreCase)
                        ? Visit(dependency, reference.FullName)
                        : new(reference.Name, "Identity differs", $"Requested: {reference.FullName}\nLocal candidate: {dependency}\nFound: {target.Identity}", []));
                }
                else
                    children.Add(new(reference.Name, "External or missing", $"Requested: {reference.FullName}\nNo managed candidate beside the executable.", []));
            }
            foreach (string native in assembly.Native.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                string leaf = Path.GetFileName(native);
                if (files.TryGetValue(leaf, out var dependency) || files.TryGetValue(leaf + ".dll", out dependency))
                    children.Add(new(native, "Native file", $"Declared module: {native}\nLocal candidate: {dependency}", []));
                else
                    children.Add(new(native, "External or missing", $"Declared native module: {native}\nNo candidate beside the executable.", []));
            }
            return new(name, status, detail, children);
        }

        var roots = new List<DependencyNode>();
        foreach (string exe in files.Values.Where(p => Path.GetExtension(p).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(p => Path.GetFileNameWithoutExtension(p).Equals(stem, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                     .ThenBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (assemblies.TryGetValue(exe, out var nativeOrManaged) && nativeOrManaged.Entry)
                roots.Add(Visit(exe, null));
            else if (files.TryGetValue(Path.GetFileNameWithoutExtension(exe) + ".dll", out var entry) &&
                     assemblies.TryGetValue(entry, out var managed) && managed.Entry)
                roots.Add(new(Path.GetFileName(exe), ".NET launcher", $"Executable: {exe}\nManaged entry: {entry}", [Visit(entry, null)]));
            else
                roots.Add(new(Path.GetFileName(exe), "Executable", $"Executable: {exe}\nNo matching managed entry assembly was found.", []));
        }
        if (roots.Count == 0)
        {
            foreach (var pair in assemblies.Where(item => item.Value.Entry))
                roots.Add(Visit(pair.Key, null));
        }
        if (roots.Count == 0) throw new InvalidOperationException($"No game executable or managed entry assembly found in {build}.");
        return roots;
    }
}
