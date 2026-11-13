using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using IndieGames.BuildManager.Services;

namespace IndieGames.CatalogueMaintainer;

internal sealed class CatalogueWindow : Window
{
    public CatalogueWindow()
    {
        Title = "Indie Games Catalogue Maintainer";
        SetResourceReference(StyleProperty, "MaintainerWindow");
        Width = 1050;
        Height = 700;
        MinWidth = 760;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        string script = Path.Combine(AppContext.BaseDirectory, "scripts", "Merge-CatalogueSubmissions.ps1");
        var layout = new DockPanel { Margin = new Thickness(14) };
        Content = layout;
        var header = new StackPanel(); DockPanel.SetDock(header, Dock.Top); layout.Children.Add(header);
        header.Children.Add(new TextBlock { Text = "Catalogue pull requests", FontSize = 19, Margin = new Thickness(0,0,0,7) });
        header.Children.Add(new TextBlock { Text = "Preview first. Select READY rows to merge. Duplicate games and failed checks are excluded.",
            Margin = new Thickness(0,0,0,12) });
        var footer = new StackPanel(); DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
        var status = new TextBlock { Text = "Select Refresh to retrieve open pull requests.", Margin = new Thickness(0,8,0,8) };
        footer.Children.Add(status);
        var output = new TextBox { IsReadOnly = true, Height = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        footer.Children.Add(output);
        void Log(string line)
        {
            output.AppendText(line + Environment.NewLine);
            output.ScrollToEnd();
        }
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        footer.Children.Add(actions);
        var refresh = new Button { Content = "Refresh / Preview", MinWidth = 135, Margin = new Thickness(5) };
        var merge = new Button { Content = "Merge selected READY PRs", MinWidth = 185, Margin = new Thickness(5), IsEnabled = false };
        var close = new Button { Content = "Close", MinWidth = 80, Margin = new Thickness(5) };
        var connect = new Button { Content = "Connect GitHub…", Margin = new Thickness(5) };
        var mine = new Button { Content = "My Submissions", Margin = new Thickness(5) };
        var review = new Button { Content = "Review Submissions", Margin = new Thickness(5) };
        actions.Children.Add(connect);
        actions.Children.Add(mine);
        actions.Children.Add(review);
        actions.Children.Add(refresh);
        actions.Children.Add(merge);
        var publish = new Button { Content = "Publish Globally…", Margin = new Thickness(5) };
        actions.Children.Add(publish);
        actions.Children.Add(close);

        void OpenSubmissions(bool mineOnly)
        {
            const string pulls = "https://github.com/mortlockpaul-arch/Indie-Games-Catalogue/pulls";
            string url = mineOnly ? pulls + "?q=is%3Apr+author%3A%40me" : pulls;
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log("Could not open submissions: " + ex.Message);
            }
        }

        mine.Click += (_, _) => OpenSubmissions(true);
        review.Click += (_, _) => OpenSubmissions(false);
        var grid = new DataGrid {
            AutoGenerateColumns = false, IsReadOnly = true, SelectionMode = DataGridSelectionMode.Extended,
            SelectionUnit = DataGridSelectionUnit.FullRow, CanUserAddRows = false,
            RowHeaderWidth = 0
        };
        grid.Columns.Add(new DataGridTextColumn { Header = "PR", Binding = new System.Windows.Data.Binding("Number"), Width = 55 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Status", Binding = new System.Windows.Data.Binding("Status"), Width = 90 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Author", Binding = new System.Windows.Data.Binding("Author"), Width = 150 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Game / Submission", Binding = new System.Windows.Data.Binding("Title"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Reason", Binding = new System.Windows.Data.Binding("Reason"), Width = 230 });
        layout.Children.Add(grid);
        var entries = new ObservableCollection<CataloguePrRow>();
        grid.ItemsSource = entries;
        bool busy = false;
        grid.SelectionChanged += (_, _) => merge.IsEnabled = !busy && grid.SelectedItems.OfType<CataloguePrRow>().Any(p => p.Status == "READY");
        string report = Path.Combine(Path.GetTempPath(), "buildmanager-catalogue-" + Guid.NewGuid().ToString("N") + ".json");
        async Task RefreshAsync()
        {
            if (busy) return;
            busy = true; refresh.IsEnabled = false; merge.IsEnabled = false;
            status.Text = "Checking GitHub permissions, duplicates and validation…";
            try {
                if (!File.Exists(script))
                    throw new FileNotFoundException("Rebuild Catalogue Maintainer to restore its bundled script.", script);
                if (File.Exists(report)) File.Delete(report);
                int code = await ProcessRunner.RunAsync("powershell.exe",
                    ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-ReportPath", report],
                    Path.GetDirectoryName(script)!, Log, CancellationToken.None);
                if (code != 0 || !File.Exists(report)) throw new InvalidOperationException("Catalogue preview failed; see the output below.");
                string json = await File.ReadAllTextAsync(report);
                var parsed = System.Text.Json.JsonSerializer.Deserialize<List<CataloguePrRow>>(json,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
                entries.Clear(); foreach (var row in parsed.OrderByDescending(p => p.Number)) entries.Add(row);
                status.Text = $"{entries.Count} open PR(s); {entries.Count(p => p.Status == "READY")} ready. Ctrl+click to select multiple rows.";
            } catch (Exception ex) { status.Text = "Preview failed: " + ex.Message; Log(status.Text); }
            finally { busy = false; refresh.IsEnabled = true; }
        }
        connect.Click += async (_, _) =>
        {
            if (busy) return;
            busy = true;
            refresh.IsEnabled = merge.IsEnabled = connect.IsEnabled = false;
            status.Text = "Complete GitHub sign-in in the terminal and browser.";
            try
            {
                using var login = Process.Start(new ProcessStartInfo("gh.exe", "auth login --hostname github.com --web")
                {
                    UseShellExecute = true
                }) ?? throw new InvalidOperationException("Could not start GitHub CLI.");
                await login.WaitForExitAsync();
                if (login.ExitCode != 0)
                {
                    status.Text = $"GitHub sign-in exited with code {login.ExitCode}.";
                    Log(status.Text);
                    return;
                }
            }
            catch (Exception ex)
            {
                status.Text = "Could not sign in with GitHub CLI: " + ex.Message;
                Log(status.Text);
                return;
            }
            finally
            {
                busy = false;
                connect.IsEnabled = refresh.IsEnabled = true;
            }
            await RefreshAsync();
        };
        refresh.Click += async (_, _) => await RefreshAsync();
        merge.Click += async (_, _) => {
            if (busy) return;
            int[] numbers = grid.SelectedItems.OfType<CataloguePrRow>().Where(p => p.Status == "READY").Select(p => p.Number).Distinct().ToArray();
            if (numbers.Length == 0) return;
            if (MessageBox.Show(this, $"Administrator squash-merge {numbers.Length} selected PR(s): {string.Join(", ", numbers.Select(n => "#" + n))}?\n\nThis bypasses approval rules and cannot be undone automatically.",
                "Confirm catalogue merges", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            busy = true; refresh.IsEnabled = false; merge.IsEnabled = false;
            status.Text = "Merging selected pull requests; see the output below…";
            try {
                string scriptLiteral = script.Replace("'", "''");
                string selectedNumbers = string.Join(",", numbers.Select(number =>
                    number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                // Windows PowerShell 5.1 needs to evaluate the Boolean switch in PowerShell code.
                string command = $"& '{scriptLiteral}' -Apply -Confirm:$false -Numbers '{selectedNumbers}'";
                int code = await ProcessRunner.RunAsync("powershell.exe",
                    ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command],
                    Path.GetDirectoryName(script)!, Log, CancellationToken.None);
                status.Text = code == 0 ? "Merge run completed. Refreshing…" : $"Merge run returned exit code {code}; see the output below.";
            } catch (Exception ex) { Log("Catalogue merge error: " + ex.Message); status.Text = ex.Message; }
            finally { busy = false; refresh.IsEnabled = true; await RefreshAsync(); }
        };
        publish.Click += async (_, _) =>
        {
            if (busy) return;
            busy = true;
            publish.IsEnabled = refresh.IsEnabled = merge.IsEnabled = false;
            var progress = new ProgressBar { Height = 6, IsIndeterminate = true };
            footer.Children.Insert(1, progress);
            string snapshotReport = Path.Combine(Path.GetTempPath(), "catalogue-snapshots-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                string cleanup = Path.Combine(AppContext.BaseDirectory, "scripts", "Publish-SnapshotCleanup.ps1");
                if (!File.Exists(cleanup)) throw new FileNotFoundException("The bundled snapshot cleanup script is missing.", cleanup);
                string scriptLiteral = cleanup.Replace("'", "''");
                string reportLiteral = snapshotReport.Replace("'", "''");

                Task<int> RunCleanupAsync(string arguments)
                {
                    string invocation = $"& '{scriptLiteral}' {arguments}";
                    string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(invocation));
                    return ProcessRunner.RunAsync("powershell.exe",
                        ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded],
                        Path.GetDirectoryName(cleanup)!, Log, CancellationToken.None);
                }

                status.Text = "Loading approved snapshots from the global catalogue…";
                int code = await RunCleanupAsync($"-ListPath '{reportLiteral}'");
                if (code != 0 || !File.Exists(snapshotReport))
                    throw new InvalidOperationException("Could not load approved snapshots. See the output below.");

                var snapshots = JsonSerializer.Deserialize<List<SnapshotRow>>(await File.ReadAllTextAsync(snapshotReport)) ?? [];
                if (snapshots.Count == 0)
                {
                    status.Text = "No approved snapshots are available for cleanup.";
                    return;
                }

                status.Text = "Select snapshots for global cleanup.";
                var selection = SelectSnapshots(snapshots);
                if (selection is null)
                {
                    status.Text = "Global catalogue submission cancelled.";
                    return;
                }

                var (remove, keep) = selection.Value;
                string hashes = string.Join(",", remove.Select(hash => $"'{hash}'"));
                string arguments = $"-RemoveInfoHash @({hashes})";
                if (keep is not null) arguments += $" -KeepInfoHash '{keep}'";

                File.Delete(snapshotReport);
                status.Text = "Checking selected snapshots against the global catalogue…";
                code = await RunCleanupAsync($"{arguments} -PreviewPath '{reportLiteral}'");
                if (code != 0 || !File.Exists(snapshotReport))
                    throw new InvalidOperationException("Snapshot preview failed. See the output below.");
                var verified = JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(snapshotReport)) ?? [];
                if (verified.Count != remove.Length + (keep is null ? 0 : 1))
                    throw new InvalidOperationException("Snapshot preview returned an incomplete selection.");
                string summary = string.Join("\n", verified.Take(8));
                if (verified.Count > 8) summary += $"\n…and {verified.Count - 8} more. The full list is in the output.";
                if (MessageBox.Show(this, summary + "\n\nOpen a pull request for these global catalogue changes?",
                        "Confirm global snapshot cleanup", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                        MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    status.Text = "Global catalogue submission cancelled.";
                    return;
                }
                status.Text = "Submitting global catalogue cleanup…";
                code = await RunCleanupAsync(arguments + " -Publish -Confirm:$false");
                if (code != 0) throw new InvalidOperationException("Snapshot submission failed. See the output below.");
                status.Text = "Cleanup PR opened. Review and merge it on GitHub to publish the change.";
            }
            catch (Exception ex)
            {
                status.Text = "Publish Globally failed: " + ex.Message;
                Log(status.Text);
            }
            finally
            {
                try { File.Delete(snapshotReport); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                footer.Children.Remove(progress);
                busy = false;
                publish.IsEnabled = refresh.IsEnabled = true;
                merge.IsEnabled = grid.SelectedItems.OfType<CataloguePrRow>().Any(row => row.Status == "READY");
            }
        };
        Closing += (_, e) => e.Cancel = busy;
        Loaded += async (_, _) => await RefreshAsync();
        close.Click += (_, _) => Close();
        Closed += (_, _) => { try { if (File.Exists(report)) File.Delete(report); } catch { } };
    }

    private (string[] Remove, string? Keep)? SelectSnapshots(List<SnapshotRow> snapshots)
    {
        var dialog = new Window
        {
            Owner = this, Title = "Publish Globally", Width = 740, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize
        };
        dialog.SetResourceReference(StyleProperty, "MaintainerWindow");
        var panel = new StackPanel { Margin = new Thickness(16) };
        dialog.Content = panel;
        panel.Children.Add(new TextBlock { Text = "Find approved snapshots by game, package type or version." });
        var search = new TextBox { Margin = new Thickness(0, 6, 0, 10) };
        panel.Children.Add(search);
        panel.Children.Add(new TextBlock { Text = "Select snapshots to remove. Use Ctrl+click to select multiple rows." });
        var removeList = new ListBox
        {
            Height = 250, Margin = new Thickness(0, 6, 0, 10),
            SelectionMode = SelectionMode.Extended, DisplayMemberPath = nameof(SnapshotRow.Label)
        };
        panel.Children.Add(removeList);
        panel.Children.Add(new TextBlock { Text = "Keep a matching snapshot (optional)" });
        var keepList = new ComboBox { Margin = new Thickness(0, 6, 0, 10) };
        panel.Children.Add(keepList);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var preview = new Button { Content = "Preview", IsDefault = true, Margin = new Thickness(5), IsEnabled = false };
        buttons.Children.Add(preview);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(5) });
        panel.Children.Add(buttons);

        var ordered = snapshots.OrderBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Kind).ThenByDescending(row => row.Version).ThenBy(row => row.Hash).ToArray();
        removeList.ItemsSource = ordered;
        keepList.Items.Add(new ComboBoxItem { Content = "None" });
        keepList.SelectedIndex = 0;
        search.TextChanged += (_, _) =>
        {
            string query = search.Text.Trim();
            // Clear selections so a hidden row cannot be included in a removal.
            removeList.UnselectAll();
            removeList.ItemsSource = ordered.Where(row => row.Label.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        };
        removeList.SelectionChanged += (_, _) =>
        {
            var selected = removeList.SelectedItems.Cast<SnapshotRow>().ToArray();
            var previous = (keepList.SelectedItem as ComboBoxItem)?.Tag as SnapshotRow;
            keepList.Items.Clear();
            keepList.Items.Add(new ComboBoxItem { Content = "None" });
            keepList.SelectedIndex = 0;
            foreach (var candidate in ordered.Where(row => selected.Length > 0 && !selected.Contains(row) &&
                selected.All(item => string.Equals(item.Title, row.Title, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(item.Kind, row.Kind, StringComparison.OrdinalIgnoreCase))))
            {
                var option = new ComboBoxItem { Content = candidate.Label, Tag = candidate };
                keepList.Items.Add(option);
                if (candidate == previous) keepList.SelectedItem = option;
            }
            preview.IsEnabled = selected.Length > 0;
        };
        preview.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => search.Focus();
        if (dialog.ShowDialog() != true) return null;

        return (removeList.SelectedItems.Cast<SnapshotRow>().Select(row => row.Hash).ToArray(),
            ((keepList.SelectedItem as ComboBoxItem)?.Tag as SnapshotRow)?.Hash);
    }

    private sealed class SnapshotRow
    {
        public string Hash { get; set; } = "";
        public string Title { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Version { get; set; } = "";
        public string Label => $"{Title} | {Kind} | {Version} | {Hash[..12]}";
    }

    private sealed class CataloguePrRow
    {
        public int Number { get; set; }
        public string Title { get; set; } = "";
        public string Author { get; set; } = "";
        public string Status { get; set; } = "";
        public string Reason { get; set; } = "";
    }
}
