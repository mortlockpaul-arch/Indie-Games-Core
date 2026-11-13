using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

internal static class ExternalHlslComparison
{
    private sealed record Backend(string Name, string Executable, string[] Arguments, string Format = "dxbc", bool StdoutIsHlsl = false);
    private sealed record Attempt(string Backend, string Status, int? ExitCode = null, string? Hlsl = null,
        string? Sha256 = null, string? Diagnostics = null);
    private sealed record Candidate(int Offset, byte[] Bytes, string Format);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 4)
        {
            Console.Error.WriteLine("Usage: --compare-hlsl <input-file-or-directory> <output-directory> <tools-directory>");
            return 2;
        }

        string input = Path.GetFullPath(args[1]);
        string output = Path.GetFullPath(args[2]);
        string tools = Path.GetFullPath(args[3]);
        string toolDirectory = Path.Combine(tools, "HLSLDecompiler");
        string config = Path.Combine(toolDirectory, "backends.json");
        Backend[] external = File.Exists(config)
            ? JsonSerializer.Deserialize<Backend[]>(await File.ReadAllTextAsync(config), JsonOptions)
                ?? throw new InvalidDataException("Expected a backends array.")
            : [new("cmd_Decompiler", "cmd_Decompiler.exe", ["-D", "{input}"])];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "XnaEffectDecompiler" };
        foreach (var backend in external)
        {
            if (string.IsNullOrWhiteSpace(backend.Name) || !names.Add(backend.Name) ||
                string.IsNullOrWhiteSpace(backend.Executable) || backend.Arguments == null ||
                !backend.Arguments.Any(a => a.Contains("{input}", StringComparison.Ordinal)) ||
                backend.Format is not ("dxbc" or "raw"))
                throw new InvalidDataException("Each backend needs a unique name, executable, {input} argument and dxbc or raw format.");
        }

        Backend[] backends = [new("XnaEffectDecompiler",
            Environment.ProcessPath ?? throw new InvalidOperationException("Cannot identify the decompiler host."),
            string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase)
                ? [typeof(ExternalHlslComparison).Assembly.Location, "{input}", "{output}", "--force"]
                : ["{input}", "{output}", "--force"], "fx20"), .. external];
        string run = Path.Combine(output, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        string[] files = Directory.Exists(input)
            ? Directory.EnumerateFiles(input, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Where(p => Path.GetExtension(p).ToLowerInvariant() is ".bin" or ".dxbc" or ".fxbin" or ".fxb" or ".cso")
              .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray()
            : [input];

        var assets = new List<object>();
        int candidatesFound = 0, recovered = 0;
        for (int assetIndex = 0; assetIndex < files.Length; assetIndex++)
        {
            string file = files[assetIndex];
            var results = new List<object>();
            if (new FileInfo(file).Length > 64 * 1024 * 1024)
            {
                assets.Add(new { input = file, status = "InputTooLarge" });
                continue;
            }
            byte[] data = await File.ReadAllBytesAsync(file);
            var candidates = FindDxbc(data).ToList();
            int dxbcCount = candidates.Count;
            if (data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data) == 0xFEFF0901)
                candidates.Add(new(0, data, "fx20"));
            if (candidates.All(c => c.Format != "fx20") && backends.Any(b => b.Format == "raw"))
                candidates.Add(new(0, data, "raw"));
            for (int i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                var attempts = new List<Attempt>();
                for (int j = 0; j < backends.Length; j++)
                {
                    var backend = backends[j];
                    if (backend.Format != candidate.Format && !(backend.Format == "raw" && candidate.Format == "fx20"))
                    {
                        attempts.Add(new(backend.Name, "UnsupportedInputFormat"));
                        continue;
                    }
                    string folder = Path.Combine(run, $"asset-{assetIndex + 1}", $"candidate-{i + 1}", $"backend-{j + 1}");
                    attempts.Add(await TryBackendAsync(backend, toolDirectory, folder, candidate, Path.GetExtension(file)));
                }
                var produced = attempts.Where(a => a.Status == "HlslProduced").ToArray();
                recovered += produced.Length;
                candidatesFound++;
                string comparison = produced.Length < 2 ? "FewerThanTwoOutputs" :
                    produced.Select(a => a.Sha256).Distinct().Count() == 1 ? "IdenticalText" : "DifferentText";
                results.Add(new { candidate.Offset, candidate.Format, bytes = candidate.Bytes.Length,
                    comparison, attempts });
            }
            assets.Add(new { input = file, sha256 = Convert.ToHexString(SHA256.HashData(data)),
                dxbcCount, status = candidates.Count == 0 ? "NoCompatibleCandidate" : "CandidatesFound", candidates = results });
        }
        string report = Path.Combine(run, "hlsl-comparison.json");
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(
            new { configuredBackends = backends, inputFiles = files.Length, candidatesFound, hlslOutputs = recovered, assets }, JsonOptions));
        Console.WriteLine($"[HLSL] {files.Length} files, {candidatesFound} candidates, {recovered} HLSL outputs. Report: {report}");
        return 0;
    }

    private static IEnumerable<Candidate> FindDxbc(byte[] data)
    {
        for (int offset = 0; offset <= data.Length - 36; offset++)
        {
            if (data[offset] != (byte)'D' || !data.AsSpan(offset, 4).SequenceEqual("DXBC"u8)) continue;
            var candidate = ReadDxbc(data, offset);
            if (candidate == null) continue;
            yield return candidate;
            offset += candidate.Bytes.Length - 1;
        }
    }

    private static Candidate? ReadDxbc(byte[] data, int offset)
    {
        var bytes = data.AsSpan(offset);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[24..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(bytes[28..]);
        if (size > bytes.Length || count == 0 || 32L + 4L * count > size) return null;
        bool hasShader = false;
        for (int i = 0; i < count; i++)
        {
            uint chunk = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(32 + i * 4)..]);
            if (chunk < 32L + count * 4L || chunk + 8L > size) return null;
            var header = bytes[(int)chunk..];
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            if (chunk + 8L + length > size) return null;
            hasShader |= length > 0 && (header[..4].SequenceEqual("SHDR"u8) || header[..4].SequenceEqual("SHEX"u8));
        }
        return hasShader ? new Candidate(offset, bytes[..(int)size].ToArray(), "dxbc") : null;
    }

    private static async Task<Attempt> TryBackendAsync(Backend backend, string toolDirectory,
        string folder, Candidate candidate, string extension)
    {
        string executable = Path.GetFullPath(backend.Executable, toolDirectory);
        if (!File.Exists(executable)) return new(backend.Name, "ExecutableMissing", Diagnostics: executable);
        Directory.CreateDirectory(folder);
        string input = Path.Combine(folder, "shader" + (candidate.Format == "dxbc" ? ".dxbc" : extension));
        string hlsl = Path.Combine(folder, candidate.Format == "fx20" ? "shader.fx" : "shader.hlsl");
        await File.WriteAllBytesAsync(input, candidate.Bytes);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in backend.Arguments)
            start.ArgumentList.Add(arg.Replace("{output}", hlsl, StringComparison.Ordinal)
                .Replace("{input}", input, StringComparison.Ordinal));

        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Process did not start.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
            string diagnostics = Path.Combine(folder, "process.log");
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                return new(backend.Name, "TimedOut");
            }
            string output = await stdout.WaitAsync(timeout.Token);
            await File.WriteAllTextAsync(diagnostics, output + "\n" + await stderr.WaitAsync(timeout.Token));
            if (process.ExitCode == 0 && backend.StdoutIsHlsl && !File.Exists(hlsl))
                await File.WriteAllTextAsync(hlsl, output);
            if (process.ExitCode != 0) return new(backend.Name, "Failed", process.ExitCode, Diagnostics: diagnostics);
            if (!File.Exists(hlsl)) return new(backend.Name, "NoHlslOutput", 0, Diagnostics: diagnostics);
            string source = await File.ReadAllTextAsync(hlsl);
            if (string.IsNullOrWhiteSpace(source)) return new(backend.Name, "EmptyHlslOutput", 0, Diagnostics: diagnostics);
            string normalized = source.ReplaceLineEndings("\n").Trim();
            string hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized)));
            return new(backend.Name, "HlslProduced", 0, hlsl, hash, diagnostics);
        }
        catch (OperationCanceledException) { return new(backend.Name, "TimedOut"); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new(backend.Name, "BackendError", Diagnostics: ex.Message);
        }
    }
}
