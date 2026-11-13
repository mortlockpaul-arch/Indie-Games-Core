# FNA shader loading probe (non-destructive)

1. Stage an XNB using Windows PowerShell 5.1:

   `powershell.exe -NoProfile -File .\Stage-EffectProbe.ps1`

   This writes `build\shader-probe\AdvancedRadialBlur.xnb` and does not touch the game's `Content` directory.

2. Build with the **actual FNA.dll used by the game**:

   `dotnet build .\FNA.ShaderProbe.csproj -c Release -p:FnaDll="C:\source\Indie-Games-Core\FNA\bin\x64\Debug\net8.0\FNA.dll"`

   Change the DLL path if needed. Match the FNA DLL's target framework and architecture; the sample project targets net8.0.

3. Ensure the executable output has the matching FNA native libraries (SDL, FNA3D, FAudio, MojoShader, etc.) and any runtime dependencies. For the first test, copy the native files from a **known working game output** into the probe's `bin\Release\net8.0` directory. Do not copy DLLs from different architectures.

4. Run:

   `dotnet run --no-build -c Release --project .\FNA.ShaderProbe.csproj -- "D:\indie-game-archive\Adamant Ants (World) (XBLIG)\build\shader-probe\AdvancedRadialBlur.xnb"`

A successful `LOAD OK` confirms loading and enumeration only; it does **not** establish visual rendering correctness. An exception or native dependency failure is diagnostic: share the complete console output.

The probe deliberately avoids `ShaderDeployment.Deploy` and `KnownShaderRepair.RepairAsync` so original game assets remain untouched.
