PORTABLE BUILD MANAGER PATCH

1. Back up C:\source\Indie-Games-Core\IndieGames.BuildManager\IndieGames.BuildManager.csproj.
2. Replace it with IndieGames.BuildManager.csproj from this bundle.
3. Add PortablePaths.cs to IndieGames.BuildManager\Services\PortablePaths.cs (SDK-style project automatically compiles it).
4. Run Sync-BuildManagerScripts.ps1 once on your development PC to copy the current scripts into IndieGames.BuildManager\scripts.
5. Commit IndieGames.BuildManager\scripts to your core repository so future builds need no PyCharm path.
6. Update C# build-command construction to use PortablePaths.LayoutProps and PortablePaths.LayoutTargets, and use PortablePaths.Script("name.ps1") for PowerShell calls. The uploaded ProcessRunner.cs does not contain those call sites; no blind replacements were made.
7. Publish normally and verify win-x64\scripts and win-x86\scripts exist. Publish scripts remain alongside the exe.
8. Do not assume FNA sources, the .NET SDK, Python, or external tools are bundled. Provision/configure these separately.

No changes to ProcessRunner.cs are required; the original is included for reference.
