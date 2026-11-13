using System;
using System.IO;

namespace IndieGames.BuildManager.Services;

public static class PortablePaths
{
    public static string InstallDirectory => Path.GetFullPath(AppContext.BaseDirectory);
    public static string ScriptsDirectory => Path.Combine(InstallDirectory, "scripts");
    public static string Script(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name)
            throw new ArgumentException("Provide a script filename, not a path.", nameof(name));
        var path = Path.Combine(ScriptsDirectory, name);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Build Manager script is missing from the installation: {path}. Reinstall or republish Build Manager.", path);
        return path;
    }
    public static string LayoutProps => Script("BuildManager.Layout.props");
    public static string LayoutTargets => Script("BuildManager.Layout.targets");
    public static string XnaPatchScript => Script("BuildManager.PatchXnaDependencies.ps1");
    public static string UserDataDirectory
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IndieGames.BuildManager");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
    public static string BuildCacheDirectory
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("INDIEGAMES_BUILD_CACHE");
            var dir = string.IsNullOrWhiteSpace(configured) ? Path.Combine(UserDataDirectory, "build-cache") : Path.GetFullPath(configured);
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
