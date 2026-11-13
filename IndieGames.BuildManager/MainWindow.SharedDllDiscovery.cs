using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace IndieGames.BuildManager;

public partial class MainWindow
{
    private int ReportSharedDllCandidates(
        string gameRoot, IEnumerable<string> referencedAssemblies, CancellationToken token)
    {
        const string packageFolder = "584E07D1";
        var linked = new HashSet<string>(referencedAssemblies, StringComparer.OrdinalIgnoreCase);
        var originals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in new[] { gameRoot, Path.Combine(gameRoot, packageFolder) })
        {
            if (!Directory.Exists(folder)) continue;
            foreach (string path in Directory.EnumerateFiles(folder, "*.dll"))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    string? name = AssemblyName.GetAssemblyName(path).Name;
                    if (name is not null && !linked.Contains(name))
                        originals.TryAdd(name, path);
                }
                catch (BadImageFormatException) { /* Native or invalid DLL. */ }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Log($"[WARNING] Cannot inspect DLL {path}: {error.Message}");
                }
            }
        }
        if (originals.Count == 0) return 0;

        DirectoryInfo? archive = new DirectoryInfo(gameRoot).Parent;
        string? shared = null;
        while (archive is not null)
        {
            token.ThrowIfCancellationRequested();
            string folder = Path.Combine(archive.FullName, "Recovered DLL Projects", "Shared");
            if (Directory.Exists(folder))
            {
                shared = folder;
                break;
            }
            archive = archive.Parent;
        }
        if (shared is null) return 0;

        var matches = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in EnumerateRecoveryProjects(shared, token))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var project = XDocument.Load(path).Root;
                if (project is null) continue;
                var names = project.Elements()
                    .Where(group => group.Name.LocalName == "PropertyGroup")
                    .SelectMany(group => group.Elements())
                    .Where(property => property.Name.LocalName == "AssemblyName")
                    .Select(property => property.Value.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                string name = names.Length == 0 ? Path.GetFileNameWithoutExtension(path) : names[0];
                if (names.Length > 1 || !originals.ContainsKey(name)) continue;
                if (!matches.TryGetValue(name, out var projects))
                    matches.Add(name, projects = new List<string>());
                projects.Add(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
            {
                Log($"[WARNING] Cannot inspect shared recovery project {path}: {error.Message}");
            }
        }

        foreach (var match in matches.OrderBy(match => match.Key, StringComparer.OrdinalIgnoreCase))
        {
            string input = Path.GetRelativePath(gameRoot, originals[match.Key]);
            string message = match.Value.Count == 1
                ? "Shared replacement candidate"
                : $"{match.Value.Count} shared replacement candidates";
            Log($"[DLL recovery] {input}: {message}. Review before adding a ProjectReference.");
            foreach (string project in match.Value.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                Log($"  {project}");
        }
        return matches.Count;
    }
}
