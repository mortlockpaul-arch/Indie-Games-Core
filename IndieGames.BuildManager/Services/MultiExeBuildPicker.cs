using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace IndieGames.BuildManager.Services;

internal static class MultiExeBuildPicker
{
    internal sealed record Build(string ProjectPath, string OutputDirectory)
    {
        public string Label => Path.GetFileNameWithoutExtension(ProjectPath) +
            Environment.NewLine + OutputDirectory;
    }

    internal static bool HasDeployment(string directory)
    {
        try
        {
            return Directory.Exists(directory) &&
                Directory.EnumerateFiles(directory, "*.runtimeconfig.json")
                    .Any(config => File.Exists(config[..^".runtimeconfig.json".Length] + ".exe"));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static Build? Choose(Window owner, IReadOnlyList<Build> builds, string selectedProject)
    {
        var list = new ListBox
        {
            ItemsSource = builds,
            DisplayMemberPath = nameof(Build.Label),
            Margin = new Thickness(0, 0, 0, 12),
        };
        list.SelectedItem = builds.FirstOrDefault(build =>
            string.Equals(build.ProjectPath, selectedProject, StringComparison.OrdinalIgnoreCase))
            ?? builds[0];

        var dialog = new Window
        {
            Owner = owner,
            Title = "Choose game build",
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 650,
            Height = 300,
            MinWidth = 400,
            MinHeight = 220,
            ShowInTaskbar = false,
            Background = owner.Background,
            Foreground = owner.Foreground,
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var run = new Button { Content = "Run selected build", IsDefault = true, Padding = new Thickness(12, 5, 12, 5) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0), Padding = run.Padding };
        run.Click += (_, _) => { if (list.SelectedItem is Build) dialog.DialogResult = true; };
        list.MouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(list, source) is ListBoxItem item &&
                item.Content is Build build)
            {
                list.SelectedItem = build;
                dialog.DialogResult = true;
            }
        };
        buttons.Children.Add(run);
        buttons.Children.Add(cancel);
        var layout = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        layout.Children.Add(list);
        dialog.Content = layout;
        return dialog.ShowDialog() == true ? list.SelectedItem as Build : null;
    }
}
