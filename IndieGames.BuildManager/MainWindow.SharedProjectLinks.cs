using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Xml.Linq;

namespace IndieGames.BuildManager;

public partial class MainWindow
{
    private bool _linkingSharedProjects;

    private async void LinkSharedProjects_Click(object sender, RoutedEventArgs e)
    {
        if (_linkingSharedProjects || _cts != null)
        {
            Log("Wait for the current operation to finish.");
            return;
        }

        var projects = Selected().Select(game => game.Path).ToArray();
        if (projects.Length == 0)
        {
            Log("Select one or more games to link their shared projects.");
            return;
        }

        _linkingSharedProjects = true;
        try
        {
            foreach (string project in projects)
            {
                try
                {
                    foreach (string line in await System.Threading.Tasks.Task.Run(() => LinkSharedProjects(project)))
                        Log(line);
                }
                catch (Exception error)
                {
                    Log($"[Shared projects] {project}: {error.Message}");
                }
            }
        }
        finally
        {
            _linkingSharedProjects = false;
        }
    }

    private static List<string> LinkSharedProjects(string project)
    {
        var results = new List<string>();
        var game = new FileInfo(Path.GetFullPath(project)).Directory!;
        DirectoryInfo? archive = game.Parent;
        while (archive != null && !Directory.Exists(Path.Combine(archive.FullName, "Recovered DLL Projects", "Shared")))
            archive = archive.Parent;

        if (archive == null)
        {
            results.Add($"[Shared projects] {game.Name}: no shared recovery folder found above the game.");
            return results;
        }

        string recovery = Path.Combine(archive.FullName, "Recovered DLL Projects");
        string shared = Path.Combine(recovery, "Shared");
        string gameLinks = Path.Combine(recovery, "By Game", game.Name);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in XDocument.Load(project).Root!.Elements()
                     .Where(group => group.Name.LocalName == "ItemGroup" && group.Attribute("Condition") == null)
                     .SelectMany(group => group.Elements())
                     .Where(item => item.Name.LocalName == "ProjectReference" && item.Attribute("Condition") == null))
        {
            string? include = ((string?)reference.Attribute("Include"))?.Trim();
            if (string.IsNullOrEmpty(include) || include.IndexOfAny(new[] { '$', '%', '@', '*', '?', ';' }) >= 0)
                continue;

            string referencedProject = Path.GetFullPath(Path.Combine(game.FullName, include));
            if (!referencedProject.StartsWith(shared + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!File.Exists(referencedProject))
            {
                results.Add($"[Shared projects] Missing project: {referencedProject}");
                continue;
            }

            string target = Path.GetDirectoryName(referencedProject)!;
            if (target.Equals(shared, StringComparison.OrdinalIgnoreCase))
            {
                results.Add($"[Shared projects] Give this project its own directory before linking: {referencedProject}");
                continue;
            }
            if (!seen.Add(target))
                continue;

            string link = Path.Combine(gameLinks, Path.GetFileName(target));
            try
            {
                results.Add($"[Shared projects] {CreateRecoveryJunction(gameLinks, link, target)}");
            }
            catch (Exception error)
            {
                results.Add($"[Shared projects] {link}: {error.Message}");
            }
        }

        if (results.Count == 0)
            results.Add($"[Shared projects] {game.Name}: no direct, unconditional project references under Shared.");
        return results;
    }

    private static string CreateRecoveryJunction(string parent, string link, string target)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        string command = "$ErrorActionPreference = 'Stop'\n" +
            $"$parent = {Quote(parent)}\n$link = {Quote(link)}\n$target = {Quote(target)}\n" +
            """
            foreach ($folder in @((Split-Path -LiteralPath $parent), $parent)) {
                $item = Get-Item -LiteralPath $folder -Force -ErrorAction SilentlyContinue
                if ($item -and (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
                    throw "Expected a regular directory: $folder"
                }
            }
            $existing = Get-Item -LiteralPath $link -Force -ErrorAction SilentlyContinue
            if ($existing) {
                if ($existing.LinkType -eq 'Junction' -and @($existing.Target) -contains $target) {
                    "Already linked: $link"
                    exit 0
                }
                throw "Destination already exists: $link"
            }
            [void][IO.Directory]::CreateDirectory($parent)
            New-Item -Path $link -ItemType Junction -Value $target | Out-Null
            "Linked: $link -> $target"
            """;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
            "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Windows PowerShell.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(error.GetAwaiter().GetResult().Trim());
        return output.GetAwaiter().GetResult().Trim();
    }
}
