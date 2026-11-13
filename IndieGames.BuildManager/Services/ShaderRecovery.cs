using System.IO;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Linq;
using System.Collections.Generic;

namespace IndieGames.BuildManager.Services;

/// <summary>Recovers XNB effects and compiles review artifacts. Never modifies Content assets.</summary>
public static class ShaderRecovery
{
    private static Dictionary<string, List<(string Hash, string Fxb)>> IndexOtherShaderCandidates(
        string gameFolder, Action<string> log, CancellationToken token)
    {
        var index = new Dictionary<string, List<(string Hash, string Fxb)>>(StringComparer.OrdinalIgnoreCase);
        string? archive = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameFolder)));
        if (archive is null)
            return index;

        try
        {
            foreach (string other in Directory.EnumerateDirectories(archive))
            {
                token.ThrowIfCancellationRequested();
                if (string.Equals(other, Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameFolder)),
                    StringComparison.OrdinalIgnoreCase))
                    continue;

                string recovery = Path.Combine(other, "build", "shader-recovery", "xbox-source-matches");
                if (!Directory.Exists(recovery))
                    continue;

                foreach (string path in Directory.EnumerateFiles(recovery, "*.fxb.json", SearchOption.AllDirectories))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        string fxb = path[..^5];
                        if (!File.Exists(fxb) || !IsWindowsFx20(fxb))
                            continue;

                        using var record = JsonDocument.Parse(File.ReadAllText(path));
                        var entry = record.RootElement;
                        string name = Path.GetFileName(entry.GetProperty("sourceXnb").GetString()) ?? "";
                        string originalHash = entry.GetProperty("sourceXnbSha256").GetString() ?? "";
                        string effectHash = entry.GetProperty("compiledFxbSha256").GetString() ?? "";
                        if (name.Length == 0 || originalHash.Length != 64 ||
                            !string.Equals(HashFile(fxb), effectHash, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!index.TryGetValue(name, out var candidates))
                        {
                            candidates = new List<(string Hash, string Fxb)>();
                            index.Add(name, candidates);
                        }
                        candidates.Add((originalHash.ToUpperInvariant(), fxb));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                        JsonException or KeyNotFoundException or InvalidOperationException)
                    {
                        log("[SHARED SHADER] Skipped candidate record: " + path + " (" + ex.Message + ")");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("[SHARED SHADER] Candidate scan incomplete: " + ex.Message);
        }

        return index;
    }

    private static string SharedShaderDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IndieGames.BuildManager", "shader-repair-library");

    private static bool StageApprovedSharedShader(string originalHash, string relative,
        string destination, bool overwrite, Action<string> log)
    {
        string approval = Path.Combine(SharedShaderDirectory, originalHash + ".json");
        if (!File.Exists(approval))
            return false;

        try
        {
            using var record = JsonDocument.Parse(File.ReadAllText(approval));
            var entry = record.RootElement;
            var effect = Convert.FromBase64String(entry.GetProperty("compiledFxbBase64").GetString() ?? "");
            string effectHash = Convert.ToHexString(SHA256.HashData(effect));
            if (effect.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(effect) != 0xFEFF0901 ||
                !string.Equals(effectHash, entry.GetProperty("compiledFxbSha256").GetString(),
                    StringComparison.OrdinalIgnoreCase))
            {
                log("[SHARED SHADER] Invalid approved replacement: " + approval);
                return false;
            }

            bool alreadyStaged = File.Exists(destination) && HashFile(destination) == effectHash;
            if (!alreadyStaged && File.Exists(destination) && !overwrite)
            {
                log("[SHARED SHADER] Existing review candidate differs for " + relative +
                    ". Enable overwrite to stage the approved replacement: " + approval);
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (!alreadyStaged)
                WriteSharedShaderReviewFile(destination, effect, overwrite);

            string provenance = JsonSerializer.Serialize(new
            {
                sourceXnb = relative,
                sourceXnbSha256 = originalHash,
                compiledFxb = destination,
                compiledFxbSha256 = effectHash,
                approval,
                validation = "approved-shared-exact-original-xnb",
                deployed = false
            }, new JsonSerializerOptions { WriteIndented = true });
            WriteSharedShaderReviewFile(destination + ".json",
                System.Text.Encoding.UTF8.GetBytes(provenance), overwrite: true);

            log("[SHARED SHADER] Approved exact match staged for review: " + relative);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            FormatException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            log("[SHARED SHADER] Could not stage " + relative + ": " + ex.Message);
            return false;
        }
    }

    private static void WriteSharedShaderReviewFile(string path, byte[] bytes, bool overwrite)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string HashFile(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static bool IsWindowsFx20(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[4];
        return stream.Read(header) == 4 &&
            BinaryPrimitives.ReadUInt32LittleEndian(header) == 0xFEFF0901;
    }

    private sealed record ScanEntry(string File, string Kind, string Error);

    internal static string FindDecompilerDll(string project)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(project))!;
        string bin = Path.Combine(directory, "bin");
        if (!Directory.Exists(bin))
            throw new FileNotFoundException("Build XnaEffectDecompiler before shader recovery: " + project);
        // Prefer the newest build, not an old Release artifact.
        string? dll = Directory.EnumerateFiles(bin, "XnaEffectDecompiler.dll", SearchOption.AllDirectories)
            .Where(p => !p.Contains(Path.DirectorySeparatorChar + "publish" + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        return dll ?? throw new FileNotFoundException("No built XnaEffectDecompiler.dll found under " + bin);
    }

    private static List<ScanEntry> ReadScan(string manifest, string content, bool recurse)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Unexpected shader scan manifest format");
        var result = new List<ScanEntry>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            string file = item.GetProperty("file").GetString() ?? "";
            string kind = item.GetProperty("kind").GetString() ?? "Error";
            string error = item.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";
            string full = Path.GetFullPath(file);
            string relative = Path.GetRelativePath(content, full);
            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || Path.IsPathRooted(relative))
                throw new InvalidDataException("Scan manifest references a file outside Content: " + file);
            if (!recurse && Path.GetDirectoryName(relative) is { Length: > 0 })
                continue;
            result.Add(new ScanEntry(full, kind, error));
        }
        return result;
    }

    private static async Task WriteKnownModelMaterialAuditAsync(string content, string outputRoot,
        IReadOnlyList<ScanEntry> entries, Action<string> log, CancellationToken token)
    {
        var candidates = new[]
        {
            new { Path = "Characters/kong.xnb", Sha256 = "BBDD25714FF35C2A01B39EC1DB4A3415A4A955D79A32123BFFC22B44E64336F0",
                Materials = 1, Stride = 60, Layout = "Position, Byte4 blend indices, float4 blend weights, normal, two UV sets" },
            new { Path = "GameModes/flag.xnb", Sha256 = "9E08B915D8CEF86E1234B9D6081C87A543A619948C65AE7ABB34B79D82B6ADBB",
                Materials = 2, Stride = 32, Layout = "Position, normal, UV" }
        };

        var models = new List<object>();
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries.FirstOrDefault(e => Path.GetRelativePath(content, e.File).Replace('\\', '/')
                .Equals(candidate.Path, StringComparison.OrdinalIgnoreCase));
            if (entry == null) continue;
            string hash = HashFile(entry.File);
            if (!hash.Equals(candidate.Sha256, StringComparison.OrdinalIgnoreCase)) continue;
            models.Add(new
            {
                sourceXnb = candidate.Path, sha256 = hash, materialReferences = candidate.Materials,
                externalEffect = "Shaders/ModelShader.xnb", vertexStride = candidate.Stride,
                vertexLayout = candidate.Layout, vertexFloatByteOrder = "BigEndian"
            });
            log($"[XBOX MODEL] {candidate.Path}: {candidate.Materials} external material reference(s) to " +
                $"Shaders/ModelShader, {candidate.Stride}-byte vertices with big-endian floats.");
        }

        string report = Path.Combine(outputRoot, "known-model-materials.json");
        if (models.Count == 0)
        {
            if (File.Exists(report)) File.Delete(report);
            return;
        }

        var effect = entries.FirstOrDefault(e => Path.GetRelativePath(content, e.File).Replace('\\', '/')
            .Equals("Shaders/ModelShader.xnb", StringComparison.OrdinalIgnoreCase));
        var result = new { models, shader = new { path = "Shaders/ModelShader.xnb", scanKind = effect?.Kind } };
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(result,
            new JsonSerializerOptions { WriteIndented = true }), token);
        log("[XBOX MODEL] Known model material audit: " + report);
    }

    public static async Task RunAsync(string gameFolder, string decompilerProject, bool recurse,
        bool overwrite, Action<string> log, CancellationToken token, string? workspace = null, string? contentRoot = null)
    {
        string content = contentRoot ?? Path.Combine(gameFolder, "Content");
        if (!Directory.Exists(content)) { log("SKIP: Content folder missing: " + gameFolder); return; }
        if (!File.Exists(decompilerProject)) throw new FileNotFoundException("XnaEffectDecompiler project missing", decompilerProject);
        string outputRoot = workspace ?? Path.Combine(gameFolder, "build", "shader-recovery");
        Directory.CreateDirectory(outputRoot);
        string decompilerDll = FindDecompilerDll(decompilerProject);
        string manifest = Path.Combine(outputRoot, "effect-scan-manifest.json");
        var options = new EnumerationOptions { RecurseSubdirectories = recurse, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint };
        var xnbFiles = Directory.EnumerateFiles(content, "*.xnb", options).ToArray();
        // The scanner's manifest contains a cheap timestamp/length fingerprint for each XNB.
        // No decompression is needed on subsequent runs if the manifest is still current.
        bool scanCurrent = !overwrite && File.Exists(manifest);
        if (scanCurrent)
        {
            try
            {
                using var cached = JsonDocument.Parse(await File.ReadAllTextAsync(manifest, token));
                var entries = cached.RootElement.EnumerateArray().ToArray();
                var files = new HashSet<string>(xnbFiles.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
                scanCurrent = entries.Length == files.Count && entries.All(item =>
                {
                    string path = Path.GetFullPath(item.GetProperty("file").GetString()!);
                    if (!files.Contains(path) || !File.Exists(path)) return false;
                    var info = new FileInfo(path);
                    string fingerprint = info.LastWriteTimeUtc.Ticks + ":" + info.Length;
                    return item.GetProperty("fingerprint").GetString() == fingerprint;
                });
            }
            catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException
                or InvalidOperationException or ArgumentException)
            {
                scanCurrent = false;
            }
        }
        if (!scanCurrent)
        {
            log($"Classifying {xnbFiles.Length} XNB assets in one batch...");
            string temporaryManifest = manifest + ".tmp-" + Guid.NewGuid().ToString("N") + ".json";
            try
            {
                var args = new List<string> { decompilerDll, "--scan", content, temporaryManifest };
                if (recurse) args.Add("--recurse");
                int scanExit = await ProcessRunner.RunAsync("dotnet", args.ToArray(),
                    Path.GetDirectoryName(decompilerProject)!, line =>
                    {
                        if (line.StartsWith("Scanned ", StringComparison.OrdinalIgnoreCase)
                            || line.StartsWith("Shader scan complete:", StringComparison.OrdinalIgnoreCase))
                            log(line);
                    }, token);
                if (!File.Exists(temporaryManifest))
                    throw new InvalidOperationException($"Shader scanner produced no manifest (exit {scanExit}). " +
                        "Check the XnaEffectDecompiler build and its dependencies.");
                // Scanner exit 1 indicates malformed assets; retain valid entries for recovery.
                File.Move(temporaryManifest, manifest, overwrite: true);
            }
            finally { if (File.Exists(temporaryManifest)) File.Delete(temporaryManifest); }
        }
        else log("Shader classification cache is current; skipping XNB rescan.");

        var scanEntries = ReadScan(manifest, content, recurse);
        await WriteKnownModelMaterialAuditAsync(content, outputRoot, scanEntries, log, token);
        int nonEffects = scanEntries.Count(e => e.Kind == "NonEffect");
        int unsupported = scanEntries.Count(e => e.Kind is "UnsupportedXboxEffect" or "UnsupportedSharedResources");
        int scanErrors = scanEntries.Count(e => e.Kind == "Error");
        var effects = scanEntries.Where(e => e.Kind == "Effect").ToArray();
        log($"Shader classification: {scanEntries.Count} XNBs, {effects.Length} Windows FX 2.0 effects, " +
            $"{unsupported} unsupported Xbox effects, {nonEffects} non-effects, {scanErrors} scan errors.");
        foreach (var entry in scanEntries.Where(e => e.Kind == "Error").Take(10))
            log("SCAN WARNING: " + Path.GetRelativePath(content, entry.File) + ": " + entry.Error);
        if (scanErrors > 10) log($"... and {scanErrors - 10} more scan warnings (see {manifest}).");
        if (unsupported > 0)
        {
            log($"[XBOX] Inspecting {scanEntries.Count(e => e.Kind == "UnsupportedXboxEffect")} native effect payloads...");
            string nativeRoot = Path.Combine(outputRoot, "xbox-native-inspection");
            int nativeExit = await ProcessRunner.RunAsync("dotnet",
                [decompilerDll, "--extract-xbox-batch", manifest, nativeRoot],
                Path.GetDirectoryName(decompilerProject)!, line => log(line), token);
            if (nativeExit != 0)
                log("[WARNING] Some Xbox-native effects could not be extracted; inspect xbox-effects-report.json.");
            log("[XBOX] Native payloads are inspection artifacts only; FNA cannot load them as Windows FX 2.0.");
        }
        // Record exactly what the existing decompiler was asked to do. The scanner and
        // --extract-xbox-batch inspect Xbox-native payloads; neither operation runs the
        // Windows FX 2.0 HLSL decompiler on those payloads.
        if (scanEntries.Any(e => e.Kind == "UnsupportedXboxEffect"))
            await WriteXboxDecompilationAuditAsync(content, outputRoot, decompilerDll,
                scanEntries, log, token);
        // Xbox source matching is a review-only fallback, never bytecode reconstruction.
        // It is intentionally independent of Windows FX 2.0 decompilation.
        if (scanEntries.Any(e => e.Kind == "UnsupportedXboxEffect"))
            await MatchXboxSourcesAsync(gameFolder, content, outputRoot, scanEntries, overwrite, log, token);
        // Audit game-side shader readiness without treating extracted Xbox FXBIN as FXB.
        // The review report is written even when there are no Windows effects to decompile.
        if (scanEntries.Any(e => e.Kind == "UnsupportedXboxEffect"))
        {
            string toolsDirectory = Path.GetFullPath(Path.Combine(
                Path.GetDirectoryName(decompilerProject)!, ".."));
            string nativeInput = Path.Combine(outputRoot, "xbox-native-inspection");
            if (Directory.Exists(nativeInput))
            {
                int comparisonExit = await ProcessRunner.RunAsync("dotnet",
                    [decompilerDll, "--compare-hlsl", nativeInput,
                        Path.Combine(outputRoot, "xbox-hlsl-comparison"), toolsDirectory],
                    Path.GetDirectoryName(decompilerProject)!, line => log(line), token);
                if (comparisonExit != 0)
                    log($"[HLSL] Comparison exited with code {comparisonExit}.");
            }
        }

        await WriteShaderReadinessAsync(content, outputRoot, scanEntries, log, token);
        if (effects.Length == 0)
        {
            log($"Shader recovery: no Windows FX 2.0 effects to recover. No assets deployed. Manifest: {manifest}");
            return;
        }

        string compiler = KnownShaderRepair.FindCompiler();
        if (!File.Exists(compiler)) throw new FileNotFoundException("Windows SDK fxc.exe not found", compiler);
        int recovered = 0, compiled = 0, failed = 0, skipped = 0;
        foreach (var entry in effects)
        {
            string asset = entry.File;
            token.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(content, asset);
            string fx = Path.Combine(outputRoot, "recovered-hlsl", Path.ChangeExtension(relative, ".fx"));
            string fxb = Path.Combine(outputRoot, "compiled-fna", Path.ChangeExtension(relative, ".fxb"));
            string report = fxb + ".json";
            string staged = fx + ".tmp-" + Guid.NewGuid().ToString("N") + ".fx";
            string temporaryFxb = fxb + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                string sourceHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(asset, token)));
                bool sourceCurrent = false;
                bool artifactsCurrent = false;
                if (File.Exists(fx) && File.Exists(report))
                {
                    try
                    {
                        using var existing = JsonDocument.Parse(await File.ReadAllTextAsync(report, token));
                        var previous = existing.RootElement;
                        sourceCurrent = string.Equals(previous.GetProperty("sourceSha256").GetString(),
                            sourceHash, StringComparison.OrdinalIgnoreCase);
                        artifactsCurrent = sourceCurrent && File.Exists(fxb) &&
                            string.Equals(previous.GetProperty("recoveredFxSha256").GetString(), HashFile(fx), StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(previous.GetProperty("compiledFxbSha256").GetString(), HashFile(fxb), StringComparison.OrdinalIgnoreCase) &&
                            IsWindowsFx20(fxb);
                    }
                    catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
                    {
                        sourceCurrent = false;
                    }
                }

                // A report is only valid when both the recovered source and compiled effect exist.
                // On overwrite, invalidate it before rebuilding so failed attempts cannot be deployed.
                if (overwrite && File.Exists(report)) File.Delete(report);
                if (!overwrite && artifactsCurrent)
                {
                    skipped++;
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(fx)!);
                Directory.CreateDirectory(Path.GetDirectoryName(fxb)!);

                if (overwrite || !sourceCurrent || !File.Exists(fx))
                {
                    // Run the already-built DLL, not `dotnet run` for every asset.
                    // Keep verbose decompiler output out of the main UI unless it fails.
                    var diagnostics = new List<string>();
                    int code = await ProcessRunner.RunAsync("dotnet",
                        [decompilerDll, asset, staged, "--force"],
                        Path.GetDirectoryName(decompilerProject)!, line =>
                        {
                            if (diagnostics.Count < 12) diagnostics.Add(line);
                        }, token);
                    if (code != 0)
                        foreach (string line in diagnostics.Take(3)) log("  " + line);
                    if (code != 0 || !File.Exists(staged))
                    {
                        // Not every XNB is an effect. Keep existing assets and do not create a deployable report.
                        if (code == 0)
                        {
                            skipped++;
                            log("SKIP: not a supported effect XNB: " + relative);
                        }
                        else
                        {
                            failed++;
                            log("FAILED decompilation (exit " + code + "): " + relative);
                        }
                        continue;
                    }
                    File.Move(staged, fx, overwrite: true);
                    foreach (string suffix in new[] { "metadata.json", "original.fx" })
                    {
                        string from = Path.ChangeExtension(staged, suffix);
                        if (File.Exists(from)) File.Move(from, Path.ChangeExtension(fx, suffix), overwrite: true);
                    }
                    recovered++;
                }
                else
                {
                }

                // Never retain a stale deployable report if compilation fails.
                if (File.Exists(report)) File.Delete(report);
                int compileCode = await ProcessRunner.RunAsync(compiler,
                    ["/nologo", "/T", "fx_2_0", "/O3", "/Fo", temporaryFxb, fx],
                    outputRoot, log, token);
                if (compileCode != 0 || !File.Exists(temporaryFxb))
                {
                    failed++;
                    log("FAILED FX compilation: " + relative);
                    continue;
                }

                if (!IsWindowsFx20(temporaryFxb))
                    throw new InvalidDataException("FXC output is not Windows FX 2.0 bytecode: " + relative);
                File.Move(temporaryFxb, fxb, overwrite: true);
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new
                {
                    sourceXnb = relative,
                    sourceSha256 = sourceHash,
                    recoveredFxSha256 = HashFile(fx),
                    compiledFxbSha256 = HashFile(fxb),
                    validation = "fxc-compiled-only; runtime-not-verified",
                    recoveredFx = Path.GetRelativePath(outputRoot, fx),
                    compiledFxb = Path.GetRelativePath(outputRoot, fxb),
                    deployed = false
                }, new JsonSerializerOptions { WriteIndented = true }), token);
                compiled++;
                log("COMPILED: " + relative);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                failed++;
                if (File.Exists(report)) File.Delete(report);
                log($"FAILED: {relative}: {e.Message}");
            }
            finally
            {
                foreach (string leftover in new[] { staged, temporaryFxb,
                    Path.ChangeExtension(staged, "metadata.json"), Path.ChangeExtension(staged, "original.fx") })
                    if (File.Exists(leftover)) File.Delete(leftover);
            }
        }
        log($"Shader recovery: {recovered} recovered, {compiled} compiled, {skipped} unchanged, " +
            $"{failed} failed, {unsupported} unsupported Xbox effects, {nonEffects} non-effects ignored. " +
            $"No assets deployed. Review: {outputRoot}");
    }
    /// <summary>
    /// Report the state of each scanned effect without implying that native Xbox
    /// bytecode can be converted by trimming its wrapper or swapping its magic.
    /// This is a diagnostic inventory, not a deployment manifest.
    /// </summary>
    private static async Task WriteShaderReadinessAsync(string content, string outputRoot,
        IReadOnlyList<ScanEntry> entries, Action<string> log, CancellationToken token)
    {
        var results = new List<object>();
        int missing = 0, sourceCandidates = 0, windowsCompiled = 0;
        foreach (var entry in entries.Where(e => e.Kind is "Effect" or "UnsupportedXboxEffect"))
        {
            token.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(content, entry.File);
            string relativeFxb = Path.ChangeExtension(relative, ".fxb");
            string relativeFx = Path.ChangeExtension(relative, ".fx");
            string gameFxb = Path.Combine(content, relativeFxb);
            string compiledFxb = Path.Combine(outputRoot, "compiled-fna", relativeFxb);
            string reviewFxb = Path.Combine(outputRoot, "xbox-source-matches", relativeFxb);
            string sourceFx = Path.Combine(content, relativeFx);
            bool gameReady = File.Exists(gameFxb) && IsWindowsFx20(gameFxb);
            bool recoveredWindows = File.Exists(compiledFxb) && IsWindowsFx20(compiledFxb);
            bool reviewCandidate = File.Exists(reviewFxb) && IsWindowsFx20(reviewFxb);
            bool hasSource = File.Exists(sourceFx);
            string status;
            if (gameReady) status = "WindowsFxbPresentInContentRuntimeUnverified";
            else if (entry.Kind == "UnsupportedXboxEffect")
            {
                status = reviewCandidate ? "XboxSourceCandidateCompiledReviewOnly" :
                    hasSource ? "XboxSourceFoundRequiresReviewCompilation" :
                    "XboxNativeNoWindowsFxb";
            }
            else status = recoveredWindows ? "WindowsFxbCompiledReviewOnly" : "WindowsEffectNotCompiled";
            if (status == "XboxNativeNoWindowsFxb") missing++;
            if (reviewCandidate || hasSource) sourceCandidates++;
            if (gameReady) windowsCompiled++;
            results.Add(new
            {
                sourceXnb = relative, classification = entry.Kind, status,
                contentFxb = gameReady ? gameFxb : null,
                recoveredWindowsFxb = recoveredWindows ? compiledFxb : null,
                reviewCandidateFxb = reviewCandidate ? reviewFxb : null,
                exactSourceFx = hasSource ? sourceFx : null,
                runtimeVerified = false,
                deployableAutomatically = false
            });
            if (entry.Kind == "UnsupportedXboxEffect")
                log($"[SHADER] {relativeFxb}: {status}");
        }
        string report = Path.Combine(outputRoot, "shader-readiness.json");
        string temporary = report + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new
            {
                purpose = "DiagnosticOnlyNoAutomaticDeployment",
                missingXboxWindowsFxb = missing,
                exactSourceOrReviewCandidates = sourceCandidates,
                windowsFxbAlreadyInContent = windowsCompiled,
                effects = results
            }, new JsonSerializerOptions { WriteIndented = true }), token);
            File.Move(temporary, report, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        log($"[SHADER] Readiness: {missing} Xbox effects without a Windows FXB in Content. Report: {report}");
    }

    /// <summary>
    /// Honest, per-asset audit of Xbox-native decompilation eligibility. Do not invoke
    /// the Windows-effect CLI on Xbox-native bytes: its supported format is different.
    /// This report is intentionally not a deployable-candidate manifest.
    /// </summary>
    private static async Task WriteXboxDecompilationAuditAsync(string content, string outputRoot,
        string decompilerDll, IReadOnlyList<ScanEntry> entries, Action<string> log,
        CancellationToken token)
    {
        string directory = Path.Combine(outputRoot, "xbox-decompilation-audit");
        Directory.CreateDirectory(directory);
        var native = entries.Where(e => e.Kind == "UnsupportedXboxEffect").ToArray();
        var results = new List<object>();
        foreach (var entry in native)
        {
            token.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(content, entry.File);
            results.Add(new
            {
                sourceXnb = relative,
                sourceSha256 = HashFile(entry.File),
                status = "NotAttemptedUnsupportedXboxFormat",
                scanner = "XnaEffectDecompiler --scan",
                extractor = "XnaEffectDecompiler --extract-xbox-batch",
                hlslDecompilerInvoked = false,
                reason = "The existing HLSL recovery command accepts Windows FX 2.0 effects; Xbox-native effect payloads require a supported translation backend before invocation.",
                deployable = false
            });
        }
        string report = Path.Combine(directory, "decompilation-attempts.json");
        string temporary = report + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new
            {
                decompilerDll,
                nativeEffectCount = native.Length,
                attempted = 0,
                unsupportedNotAttempted = native.Length,
                succeeded = 0,
                failed = 0,
                effects = results
            }, new JsonSerializerOptions { WriteIndented = true }), token);
            File.Move(temporary, report, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        log($"[XBOX] HLSL decompiler: 0 attempted, {native.Length} not attempted (unsupported Xbox format). Audit: {report}");
        log("[XBOX] XnaEffectDecompiler was used for scanning and native extraction; its Windows HLSL recovery was not invoked on these Xbox effects.");
    }

    /// <summary>
    /// Find existing HLSL for Xbox-native effects using exact Content-relative paths only.
    /// A matching filename is not proof of semantic equivalence; output is review-only.
    /// </summary>
    private static async Task MatchXboxSourcesAsync(string gameFolder, string content,
        string outputRoot, IReadOnlyList<ScanEntry> entries, bool overwrite,
        Action<string> log, CancellationToken token)
    {
        var native = entries.Where(e => e.Kind == "UnsupportedXboxEffect").ToArray();
        string reviewRoot = Path.Combine(outputRoot, "xbox-source-matches");
        var priorCandidates = IndexOtherShaderCandidates(gameFolder, log, token);
        Directory.CreateDirectory(reviewRoot);
        string? compiler = null;
        try
        {
            string found = KnownShaderRepair.FindCompiler();
            if (File.Exists(found)) compiler = found;
        }
        catch (Exception ex) { log("[XBOX] FXC unavailable: " + ex.Message); }

        int matched = 0, compiled = 0, cached = 0, ambiguous = 0, missing = 0, failed = 0;
        var records = new List<object>();
        foreach (var entry in native)
        {
            token.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(content, entry.File);
            string originalHash = HashFile(entry.File);
            string sharedDestination = Path.Combine(reviewRoot, Path.ChangeExtension(relative, ".fxb"));
            if (StageApprovedSharedShader(originalHash, relative, sharedDestination, overwrite, log))
            {
                records.Add(new { sourceXnb = relative, compiledFxb = sharedDestination,
                    status = "ApprovedSharedRepairStaged" });
                continue;
            }
            if (priorCandidates.TryGetValue(Path.GetFileName(relative), out var sameName))
            {
                foreach (var candidate in sameName)
                    log("[SHARED SHADER] " + relative + " - " +
                        (candidate.Hash == originalHash ? "exact original, approval required" : "same name only") +
                        ": " + candidate.Fxb);
            }
            string relativeFx = Path.ChangeExtension(relative, ".fx");
            // Only exact relative paths; do not search arbitrary similarly named shaders.
            string[] roots = [content,
                Path.Combine(outputRoot, "recovered-hlsl"),
                Path.Combine(gameFolder, "Shaders")];
            var candidates = roots.Select(root => Path.GetFullPath(Path.Combine(root, relativeFx)))
                .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (candidates.Length == 0)
            {
                missing++;
                records.Add(new { sourceXnb = relative, status = "NoExactSourceMatch" });
                continue;
            }
            if (candidates.Length > 1)
            {
                ambiguous++;
                records.Add(new { sourceXnb = relative, status = "AmbiguousExactSourceMatches", candidates });
                log("[XBOX] REVIEW multiple .fx sources: " + relative);
                continue;
            }
            matched++;
            string source = candidates[0];
            string destination = Path.Combine(reviewRoot, Path.ChangeExtension(relative, ".fxb"));
            string report = destination + ".json";
            string sourceHash = HashFile(source);
            string xnbHash = HashFile(entry.File);
            if (!overwrite && File.Exists(destination) && File.Exists(report))
            {
                try
                {
                    using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(report, token));
                    var r = doc.RootElement;
                    if (r.GetProperty("sourceFxSha256").GetString() == sourceHash &&
                        r.GetProperty("sourceXnbSha256").GetString() == xnbHash &&
                        r.GetProperty("compiledFxbSha256").GetString() == HashFile(destination) &&
                        IsWindowsFx20(destination))
                    {
                        cached++;
                        records.Add(new { sourceXnb = relative, sourceFx = source,
                            compiledFxb = destination, status = "PreviouslyCompiledUnverified" });
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException) { }
            }
            if (compiler is null)
            {
                failed++;
                records.Add(new { sourceXnb = relative, sourceFx = source, status = "FxcUnavailable" });
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            string temporary = destination + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                var diagnostics = new List<string>();
                int exit = await ProcessRunner.RunAsync(compiler,
                    ["/nologo", "/T", "fx_2_0", "/O3", "/Fo", temporary, source],
                    outputRoot, line => { if (diagnostics.Count < 20) diagnostics.Add(line); }, token);
                if (exit != 0 || !File.Exists(temporary) || !IsWindowsFx20(temporary))
                {
                    failed++;
                    records.Add(new { sourceXnb = relative, sourceFx = source,
                        status = "CompilationFailed", exitCode = exit, diagnostics });
                    log("[XBOX] FAILED source compilation: " + relative);
                    continue;
                }
                // Only publish an output and its provenance together after validation.
                File.Move(temporary, destination, overwrite: true);
                var provenance = new
                {
                    sourceXnb = relative, sourceXnbSha256 = xnbHash,
                    sourceFx = source, sourceFxSha256 = sourceHash,
                    compiledFxb = destination, compiledFxbSha256 = HashFile(destination),
                    validation = "exact-path-source-match; fxc-compiled; shader-equivalence-not-verified",
                    deployed = false
                };
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(provenance,
                    new JsonSerializerOptions { WriteIndented = true }), token);
                compiled++;
                records.Add(new { sourceXnb = relative, sourceFx = source,
                    compiledFxb = destination, status = "CompiledUnverified" });
                log("[XBOX] COMPILED candidate (review only): " + relative);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failed++;
                records.Add(new { sourceXnb = relative, sourceFx = source,
                    status = "Error", error = ex.Message });
                log("[XBOX] FAILED: " + relative + ": " + ex.Message);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        string inventory = Path.Combine(reviewRoot, "source-match-report.json");
        await File.WriteAllTextAsync(inventory, JsonSerializer.Serialize(records,
            new JsonSerializerOptions { WriteIndented = true }), token);
        log($"[XBOX] Source matching: {native.Length} native effects, {matched} exact matches, " +
            $"{compiled} compiled, {cached} cached, {ambiguous} ambiguous, {missing} unmatched, {failed} failed.");
        log("[XBOX] Compiled candidates are NOT proven equivalent to original Xbox effects. No assets deployed. Report: " + inventory);
    }

}
