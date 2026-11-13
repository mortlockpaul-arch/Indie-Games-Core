# Build Manager HLSL decompiler comparison

Extract this package anywhere and run from PowerShell:

```powershell
py .\install.py C:\source\Indie-Games-Core
py .\install.py C:\source\Indie-Games-Core --apply
dotnet build C:\source\Indie-Games-Core\tools\XnaEffectDecompiler\XnaEffectDecompiler.csproj -c Release -p:Platform=x64
dotnet build C:\source\Indie-Games-Core\IndieGames.BuildManager\IndieGames.BuildManager.csproj -c Release -p:Platform=x64
```

Launch the updated Build Manager and use **Recover** for Ball Track Builder. The existing scan, extraction and source matching steps still run. Recover adds a comparison pass over the files under `shader-recovery\xbox-native-inspection`, including supported file extensions in its subdirectories. The console prints the input, candidate and output counts and the path to `xbox-hlsl-comparison\<run>\hlsl-comparison.json`.

The built-in backend accepts Windows FX 2.0 effect payloads. The default external backend calls `tools\HLSLDecompiler\cmd_Decompiler.exe -D <staged-input>` for standalone and embedded DXBC shader containers with SHDR/SHEX chunks. Native Xbox effect wrappers and big-endian shader records can yield zero DXBC candidates. Configure a backend with `"format": "raw"` only when it accepts the original input bytes. The pass does not rewrite Xbox bytes as DXBC.

The report lists per-input candidates, backend outcomes, exit codes, logs and output files. When at least two backends return source for the same candidate, it compares SHA-256 hashes after normalizing line endings and trimming outer whitespace. This measures text agreement. The output stays in the comparison directory for review and is never deployed to Content.

## Additional backends

Create `tools\HLSLDecompiler\backends.json` to set the external backend list. Include the cmd_Decompiler entry to keep it enabled. The built-in FX 2.0 backend is always available.

```json
[
  {"name":"cmd_Decompiler","executable":"cmd_Decompiler.exe","arguments":["-D","{input}"],"format":"dxbc"},
  {"name":"Additional backend","executable":"C:\\Tools\\OtherDecompiler.exe","arguments":["{input}","{output}"],"format":"dxbc"}
]
```

Executable paths can be absolute or relative to `tools\HLSLDecompiler`. Use `{output}` to pass the destination path, omit it for tools that write a sibling .hlsl, or set `"stdoutIsHlsl": true` for tools that emit source to stdout. Each invocation gets a fresh working directory and a 30-second timeout.

To try a file or a folder of extracted records elsewhere, pass it directly to the rebuilt CLI:

```powershell
dotnet $DecompilerDll --compare-hlsl $ExtractedFileOrFolder $ReportFolder 'C:\source\Indie-Games-Core\tools'
```

Set `$DecompilerDll` to the rebuilt XnaEffectDecompiler.dll. A directory scan includes .bin, .dxbc, .fxbin, .fxb and .cso. A single file can use any extension. The installer previews by default and creates .hlsl-comparison.bak copies when applied.
