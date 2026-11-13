using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace IndieGames.BuildManager.Services;

/// <summary>Shared Python interpreter resolution for external repair scripts.</summary>
internal static class PythonLauncher
{
    public static string Resolve()
    {
        var candidates = new List<string>();
        void Add(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && !candidates.Contains(path, StringComparer.OrdinalIgnoreCase))
                candidates.Add(path);
        }
        Add(Environment.GetEnvironmentVariable("INDIE_GAMES_PYTHON"));
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Add(Path.Combine(local, "Programs", "Python", "Python311", "python.exe"));
        foreach (var version in new[] { "3.11", "3.13", "3.14" })
        {
            var viaLauncher = FromPyLauncher(version);
            Add(viaLauncher);
        }
        foreach (var folder in new[] { "Python313", "Python314", "Python311" })
            Add(Path.Combine(local, "Programs", "Python", folder, "python.exe"));
        foreach (var candidate in candidates)
        {
            if (!File.Exists(candidate) || candidate.Contains("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsUsable(candidate)) return candidate;
        }
        throw new FileNotFoundException("No working Python interpreter found. Set INDIE_GAMES_PYTHON to the full path of python.exe (Python 3.11 recommended).");
    }

    private static string? FromPyLauncher(string version)
    {
        try
        {
            var psi = new ProcessStartInfo("py", $"-{version} -c \"import sys; print(sys.executable)\"")
            {
                UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return null;
            var result = p.StandardOutput.ReadToEnd().Trim();
            if (!p.WaitForExit(4000)) { p.Kill(true); return null; }
            return p.ExitCode == 0 ? result : null;
        }
        catch { return null; }
    }

    private static bool IsUsable(string executable)
    {
        try
        {
            var psi = new ProcessStartInfo(executable, "-c \"import sys; print(sys.version_info.major)\"")
            {
                UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            var output = p.StandardOutput.ReadToEnd().Trim();
            if (!p.WaitForExit(4000)) { p.Kill(true); return false; }
            return p.ExitCode == 0 && output == "3";
        }
        catch { return false; }
    }
}