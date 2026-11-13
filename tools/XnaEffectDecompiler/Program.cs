using HlslDecompiler.DirectXShaderModel;
using HlslDecompiler.Hlsl;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XboxEffectAnalysis;

// Read-only Xbox effect structure report. Never modifies source payloads.
if (args.Length > 0 && args[0] == "--compare-hlsl")
{
    try { return await ExternalHlslComparison.RunAsync(args); }
    catch (System.Exception ex)
    {
        System.Console.Error.WriteLine("[HLSL] " + ex.GetBaseException().Message);
        return 2;
    }
}

if (args.Length >= 3 && args[0].Equals("--parse-xbox", StringComparison.OrdinalIgnoreCase))
{
    try
    {
        string input = Path.GetFullPath(args[1]);
        string report = Path.GetFullPath(args[2]);
        if (!File.Exists(input) && !Directory.Exists(input))
            throw new FileNotFoundException("Xbox effect input not found", input);
        var files = File.Exists(input)
            ? new[] { input }
            : Directory.EnumerateFiles(input, "*.xbox-effect.bin", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        if (!files.Any()) throw new InvalidDataException("No .xbox-effect.bin files found");
        if (files.Any(p => Path.GetFullPath(p).Equals(report, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Report path must differ from input");
        XboxEffectParser.WriteJsonReport(files, report);
        // Export shader-related records alongside the structural report, never into the source folder.
        string reportDirectory = Path.GetDirectoryName(report)!;
        string recordDirectory = Path.Combine(reportDirectory, "shader-records");
        string recordReport = Path.Combine(reportDirectory, "shader-records.json");
        XboxShaderRecordExtractor.WriteReport(files, recordReport, recordDirectory);
        Console.WriteLine($"[XBOX] Parsed {files.Length} effect payload(s); structural report: {report}");
        Console.WriteLine($"[XBOX] Shader record report: {recordReport}");
        Console.WriteLine($"[XBOX] Extracted record directory: {recordDirectory}");
        Console.WriteLine("[XBOX] Diagnostic metadata only; no HLSL or FNA-compatible effect generated.");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("[XBOX] Parse failed: " + ex.Message);
        return 1;
    }
}

if (args.Length > 0 && args[0].Equals("--inspect-xbox", StringComparison.OrdinalIgnoreCase))
    return XboxEffectInspector.Run(args);

// Xbox-native effect inspection: extracts original effect payloads for offline analysis.
// This is NOT HLSL decompilation or a playable FNA effect conversion.
if (args.Length >= 3 && args[0].Equals("--extract-xbox-batch", StringComparison.OrdinalIgnoreCase))
{
    string manifestPath = Path.GetFullPath(args[1]);
    string outputRoot = Path.GetFullPath(args[2]);
    bool force = args.Contains("--force", StringComparer.OrdinalIgnoreCase);
    using var manifestDoc = JsonDocument.Parse(File.ReadAllText(manifestPath));
    if (manifestDoc.RootElement.ValueKind != JsonValueKind.Array)
        throw new InvalidDataException("Expected shader scan manifest array");
    Directory.CreateDirectory(outputRoot);
    int extracted = 0, reused = 0, failed = 0;
    var records = new List<object>();
    foreach (var entry in manifestDoc.RootElement.EnumerateArray())
    {
        if (entry.GetProperty("kind").GetString() != "UnsupportedXboxEffect") continue;
        string source = Path.GetFullPath(entry.GetProperty("file").GetString() ?? "");
        // Use a stable content-addressed name: no traversal from manifest paths into output.
        string name = Path.GetFileNameWithoutExtension(source);
        try
        {
            byte[] xnb = File.ReadAllBytes(source);
            if (xnb.Length < 10 || Encoding.ASCII.GetString(xnb, 0, 3) != "XNB" ||
                BitConverter.ToInt32(xnb, 6) != xnb.Length)
                throw new InvalidDataException("Invalid XNB header or length");
            byte[] payload;
            if ((xnb[5] & 0x80) != 0)
            {
                if (xnb.Length < 14) throw new InvalidDataException("Truncated LZX header");
                int size = BitConverter.ToInt32(xnb, 10);
                if (size < 0 || size > 256 * 1024 * 1024) throw new InvalidDataException("Invalid decoded size");
                using var packed = new MemoryStream(xnb, 14, xnb.Length - 14);
                using var decoded = new MemoryStream();
                var type = typeof(Microsoft.Xna.Framework.Color).Assembly.GetType("Microsoft.Xna.Framework.Content.LzxDecoder")
                    ?? throw new InvalidOperationException("LZX decoder unavailable");
                var decoder = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, new object[] { 16 }, null)!;
                var method = type.GetMethod("Decompress", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
                while (packed.Position < packed.Length && decoded.Length < size)
                {
                    int hi = packed.ReadByte(), lo = packed.ReadByte(), frame = 32768, block = (hi << 8) | lo;
                    if (hi == 255) { frame = (lo << 8) | packed.ReadByte(); block = (packed.ReadByte() << 8) | packed.ReadByte(); }
                    if (block <= 0 || frame <= 0 || packed.Position + block > packed.Length)
                        throw new InvalidDataException("Invalid LZX frame");
                    long end = packed.Position + block;
                    var result = method.Invoke(decoder, new object[] { packed, block, decoded, frame });
                    if (result is int code && code != 0) throw new InvalidDataException("LZX decoder failed");
                    packed.Position = end;
                }
                payload = decoded.ToArray();
                if (payload.Length != size) throw new InvalidDataException("Decoded size mismatch");
            }
            else if ((xnb[5] & 0x40) != 0)
                throw new NotSupportedException("LZ4 XNB not supported");
            else payload = xnb[10..];
            using var reader = new BinaryReader(new MemoryStream(payload));
            int count = reader.Read7BitEncodedInt();
            if (count < 1 || count > 64) throw new InvalidDataException("Invalid reader count");
            var readers = new List<string>();
            for (int i = 0; i < count; i++) { readers.Add(reader.ReadString()); reader.ReadInt32(); }
            int shared = reader.Read7BitEncodedInt();
            int index = reader.Read7BitEncodedInt();
            if (index < 1 || index > count || shared != 0 ||
                readers[index - 1].Split(',')[0].Trim() != "Microsoft.Xna.Framework.Content.EffectReader")
                throw new InvalidDataException("Not a standalone EffectReader asset");
            int length = reader.ReadInt32();
            if (length < 4 || length > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("Invalid effect payload length");
            byte[] effect = reader.ReadBytes(length);
            uint magic = BitConverter.ToUInt32(effect, 0);
            if (magic == EffectReader.Fx20) throw new InvalidDataException("Windows FX 2.0, not Xbox-native");
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(effect));
            string basename = hash + ".xbox-effect.bin";
            string destination = Path.Combine(outputRoot, basename);
            bool exists = File.Exists(destination) &&
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(destination))) == hash;
            if (exists && !force) reused++;
            else { File.WriteAllBytes(destination, effect); extracted++; }
            records.Add(new { sourceXnb = source, name, payloadFile = basename, sha256 = hash,
                bytes = length, magic = $"0x{magic:X8}", platform = (char)xnb[3],
                state = "XboxNativeInspectionOnly", fnaCompatible = false });
        }
        catch (Exception ex)
        {
            failed++;
            records.Add(new { sourceXnb = source, name, state = "ExtractionFailed", error = ex.GetBaseException().Message });
        }
    }
    string report = Path.Combine(outputRoot, "xbox-effects-report.json");
    File.WriteAllText(report, JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"[XBOX] Native effect inspection: {extracted} extracted, {reused} cached, {failed} failed. Report: {report}");
    Console.WriteLine("[XBOX] Payloads are original Xbox data, NOT FNA-ready FXB files or reconstructed HLSL.");
    return failed == 0 ? 0 : 1;
}

// Batch classification: one process for all XNBs, no HLSL reconstruction.
if (args.Length >= 3 && args[0].Equals("--scan", StringComparison.OrdinalIgnoreCase))
{
    string scanRoot = Path.GetFullPath(args[1]);
    string reportPath = Path.GetFullPath(args[2]);
    bool recursive = args.Contains("--recurse", StringComparer.OrdinalIgnoreCase);
    bool verbose = args.Contains("--verbose", StringComparer.OrdinalIgnoreCase);
    if (!Directory.Exists(scanRoot) && !File.Exists(scanRoot))
    {
        Console.Error.WriteLine("Scan input does not exist: " + scanRoot);
        return 2;
    }
    var files = File.Exists(scanRoot)
        ? new[] { scanRoot }
        : Directory.EnumerateFiles(scanRoot, "*.xnb", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);
    var entries = new List<object>();
    int total = 0, effects = 0, unsupported = 0, errors = 0;
    foreach (string path in files)
    {
        total++;
        string kind = "NonEffect", readerName = "", format = "", error = "";
        try
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 10 || Encoding.ASCII.GetString(data, 0, 3) != "XNB")
                throw new InvalidDataException("Invalid XNB header");
            if (BitConverter.ToInt32(data, 6) != data.Length)
                throw new InvalidDataException("XNB size mismatch");
            byte[] payload;
            if ((data[5] & 0x80) != 0)
            {
                if (data.Length < 14) throw new InvalidDataException("Truncated LZX header");
                int size = BitConverter.ToInt32(data, 10);
                if (size < 0 || size > 256 * 1024 * 1024) throw new InvalidDataException("Invalid decoded size");
                using var packed = new MemoryStream(data, 14, data.Length - 14);
                using var decoded = new MemoryStream();
                var type = typeof(Microsoft.Xna.Framework.Color).Assembly.GetType("Microsoft.Xna.Framework.Content.LzxDecoder")
                    ?? throw new InvalidOperationException("LZX decoder unavailable");
                var decoder = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, new object[] { 16 }, null)!;
                var method = type.GetMethod("Decompress", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
                while (packed.Position < packed.Length && decoded.Length < size)
                {
                    int hi = packed.ReadByte(), lo = packed.ReadByte(), frame = 32768, block = (hi << 8) | lo;
                    if (hi == 255)
                    {
                        frame = (lo << 8) | packed.ReadByte();
                        block = (packed.ReadByte() << 8) | packed.ReadByte();
                    }
                    if (block <= 0 || frame <= 0 || packed.Position + block > packed.Length)
                        throw new InvalidDataException("Invalid LZX block");
                    long end = packed.Position + block;
                    var result = method.Invoke(decoder, new object[] { packed, block, decoded, frame });
                    if (result is int code && code != 0) throw new InvalidDataException("LZX decode failed");
                    packed.Position = end;
                }
                payload = decoded.ToArray();
                if (payload.Length != size) throw new InvalidDataException("LZX decoded length mismatch");
            }
            else if ((data[5] & 0x40) != 0)
                throw new NotSupportedException("LZ4-compressed XNB not supported by this scanner");
            else payload = data[10..];
            using var r = new BinaryReader(new MemoryStream(payload));
            int count = r.Read7BitEncodedInt();
            if (count < 1 || count > 64) throw new InvalidDataException("Invalid reader count");
            var readers = new List<string>();
            for (int i = 0; i < count; i++) { readers.Add(r.ReadString()); r.ReadInt32(); }
            int shared = r.Read7BitEncodedInt();
            int index = r.Read7BitEncodedInt();
            if (index < 1 || index > count) throw new InvalidDataException("Invalid root reader index");
            readerName = readers[index - 1].Split(',')[0].Trim();
            if (readerName == "Microsoft.Xna.Framework.Content.EffectReader")
            {
                effects++;
                kind = "Effect";
                if (shared != 0) { kind = "UnsupportedSharedResources"; unsupported++; }
                else
                {
                    int length = r.ReadInt32();
                    if (length < 0 || length > r.BaseStream.Length - r.BaseStream.Position)
                        throw new InvalidDataException("Invalid effect length");
                    var bytes = r.ReadBytes(Math.Min(length, 32));
                    uint magic = bytes.Length >= 4 ? BitConverter.ToUInt32(bytes, 0) : 0;
                    format = magic == EffectReader.Fx20 ? "WindowsFX20" : $"XboxOrUnknown:0x{magic:X8}";
                    if (magic != EffectReader.Fx20) { kind = "UnsupportedXboxEffect"; unsupported++; }
                }
            }
        }
        catch (Exception ex)
        {
            kind = "Error"; error = ex.GetBaseException().Message; errors++;
        }
        entries.Add(new { file = path, fingerprint = File.GetLastWriteTimeUtc(path).Ticks.ToString() + ":" + new FileInfo(path).Length,
            kind, reader = readerName, format, error });
        if (verbose && kind != "NonEffect") Console.WriteLine($"[{kind}] {path}" + (error.Length > 0 ? ": " + error : ""));
        if (total % 500 == 0) Console.WriteLine($"Scanned {total} XNBs, effects {effects}, unsupported {unsupported}, errors {errors}");
    }
    Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
    File.WriteAllText(reportPath, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"Shader scan complete: {total} XNBs, {effects} effects, {unsupported} unsupported, {errors} errors");
    Console.WriteLine("Manifest: " + reportPath);
    return errors > 0 ? 1 : 0;
}

if (args.Length < 2)
{
    Console.Error.WriteLine("XnaEffectDecompiler <input.xnb|input.effect.bin> <output.fx> [--preserve-centroid] [--force]");
    return 2;
}

try
{
    string input = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[1]);
    if (input.Equals(output, StringComparison.OrdinalIgnoreCase))
        throw new IOException("Input and output must differ.");
    byte[] data = File.ReadAllBytes(input);
    if (data.Length < 10 && Path.GetExtension(input).Equals(".xnb", StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Truncated XNB header");
    if (data.Length >= 10 && Encoding.ASCII.GetString(data, 0, 3) == "XNB")
    {
        if (data.Length < 14 && (data[5] & 0x80) != 0)
            throw new InvalidDataException("Truncated compressed XNB header");
        if (BitConverter.ToInt32(data, 6) != data.Length)
            throw new InvalidDataException("XNB length mismatch");
        byte[] payload;
        if ((data[5] & 0x80) != 0)
        {
            int size = BitConverter.ToInt32(data, 10);
            if (size < 0 || size > 256 * 1024 * 1024)
                throw new InvalidDataException("Invalid decoded size");
            using var packed = new MemoryStream(data, 14, data.Length - 14);
            using var decoded = new MemoryStream();
            var type = typeof(Microsoft.Xna.Framework.Color).Assembly.GetType("Microsoft.Xna.Framework.Content.LzxDecoder")!;
            var decoder = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { 16 }, null)!;
            var method = type.GetMethod("Decompress", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            while (packed.Position < packed.Length && decoded.Length < size)
            {
                int hi = packed.ReadByte(), lo = packed.ReadByte(), frame = 32768, block = (hi << 8) | lo;
                if (hi == 255)
                {
                    frame = (lo << 8) | packed.ReadByte();
                    block = (packed.ReadByte() << 8) | packed.ReadByte();
                }

                if (block <= 0 || frame <= 0)
                    break;
                long end = packed.Position + block;
                if (end > packed.Length)
                    throw new InvalidDataException("Invalid LZX block");
                var result = method.Invoke(decoder, new object[] { packed, block, decoded, frame });
                if (result is int code && code != 0)
                    throw new InvalidDataException("LZX decode failed");
                packed.Position = end;
            }

            payload = decoded.ToArray();
            if (payload.Length != size)
                throw new InvalidDataException("Decoded length mismatch");
        }
        else
            payload = data[10..];
        using var r = new BinaryReader(new MemoryStream(payload));
        int count = r.Read7BitEncodedInt();
        if (count < 1 || count > 64)
            throw new InvalidDataException("Invalid reader count");
        var readers = new List<string>();
        for (int i = 0; i < count; i++)
        {
            readers.Add(r.ReadString());
            r.ReadInt32();
        }

        int sharedCount = r.Read7BitEncodedInt();
        int index = r.Read7BitEncodedInt();
        if (index < 1 || index > count)
            throw new InvalidDataException("Invalid root content reader index");

        string readerName = readers[index - 1].Split(',')[0].Trim();
        if (!readerName.Equals("Microsoft.Xna.Framework.Content.EffectReader", StringComparison.Ordinal))
        {
            Console.WriteLine($"SKIP: non-effect XNB ({readerName}): {input}");
            return 0;
        }
        if (sharedCount != 0)
        {
            Console.WriteLine($"SKIP: effect XNB uses {sharedCount} shared resource(s), unsupported: {input}");
            return 0;
        }
        int length = r.ReadInt32();
        if (length < 0 || length > payload.Length - r.BaseStream.Position)
            throw new InvalidDataException("Invalid effect length");
        data = r.ReadBytes(length);
    }

    if (File.Exists(output) && !args.Contains("--force"))
        throw new IOException("Output exists; use --force to replace it.");
    // Upstream EffectReader expects the native FX 2.0 bytecode header (0xFEFF0901).
    // Some legacy XNA extractors emit a big-endian FX 2.0 tag, which is not
    // equivalent to the native effect format. Do not fabricate an FX header.
    if (data.Length < 4 || BitConverter.ToUInt32(data, 0) != EffectReader.Fx20)
        throw new InvalidDataException("Expected a Windows FX 2.0 effect (0xFEFF0901). Xbox 360 native effect data requires a separate conversion path; no synthetic header was applied.");
    using var stream = new MemoryStream(data);
    using var reader = new EffectReader(stream);
    var effect = reader.ReadD3D9Effect();
    using var text = new StringWriter();
    new D3D9EffectWriter(effect, false, false).Write(text);
    string original = text.ToString();
    bool adapt = original.Contains("centroid ") && !args.Contains("--preserve-centroid");
    string hlsl = adapt ? "// FNA SDL_GPU compatibility: centroid replaced by standard interpolation.\n" + Regex.Replace(original, @"\bcentroid\s+", "") : original;
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    if (adapt)
        File.WriteAllText(Path.ChangeExtension(output, "original.fx"), original);
    File.WriteAllText(output, hlsl);
    File.WriteAllText(Path.ChangeExtension(output, "metadata.json"), JsonSerializer.Serialize(new { input, upstream = "AndresTraks/HlslDecompiler (tracked repository)", centroidAdapted = adapt, parameters = effect.Parameters.Select(p => new { p.Name, type = p.Type.ToString(), typeClass = p.Class.ToString(), p.Rows, p.Columns, p.Elements }), techniques = effect.Techniques.Select(t => new { t.Name, passes = t.Passes.Select(p => p.Name) }) }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine("Recovered " + output + (adapt ? " (standard interpolation; original saved)" : ""));
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e.ToString());
    return 1;
}
