using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class XboxEffectInspector
{
    private const int MaxPayloadBytes = 32 * 1024 * 1024;
    private static readonly byte[] XboxMagic = { 0xBC, 0xF0, 0x0B, 0xCF };
    private static readonly byte[] FxMagic = { 0x01, 0x09, 0xFF, 0xFE };
    private static readonly Regex ProfilePattern = new(@"^(?:vs|ps)_[1-9]_[0-9a-z]+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex IdentifierPattern = new(@"^[A-Za-z_][A-Za-z0-9_.$]{1,127}$", RegexOptions.Compiled);

    internal static int Run(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: --inspect-xbox <payload.bin|directory|archive.zip> <output-directory> [--manifest xbox-effects-report.json]");
            return 2;
        }
        string input = Path.GetFullPath(args[1]);
        string output = Path.GetFullPath(args[2]);
        string? manifest = null;
        for (int i = 3; i < args.Length; i++)
        {
            if (args[i].Equals("--manifest", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                manifest = Path.GetFullPath(args[++i]);
            else { Console.Error.WriteLine("Unknown option: " + args[i]); return 2; }
        }
        Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase);
        if (manifest != null)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.TryGetProperty("payloadFile", out var f) && e.TryGetProperty("sourceXnb", out var s))
                    names[f.GetString() ?? ""] = s.GetString() ?? "";
            }
        }
        Directory.CreateDirectory(output);
        var results = new List<object>();
        int inspected = 0, rejected = 0;
        void Inspect(string name, byte[] bytes)
        {
            string basename = Path.GetFileName(name);
            string sha = Convert.ToHexString(SHA256.HashData(bytes));
            var strings = ExtractStrings(bytes);
            var profiles = strings.Where(x => ProfilePattern.IsMatch(x.Value)).Select(x => new { x.Offset, x.Value }).ToArray();
            var identifiers = strings.Where(x => IdentifierPattern.IsMatch(x.Value) && !ProfilePattern.IsMatch(x.Value))
                .Select(x => new { x.Offset, x.Value }).ToArray();
            var signatures = FindSignatures(bytes, FxMagic).Select(x => new { offset = x, signature = "01 09 FF FE", note = "Byte sequence only; not proof of Windows compatibility" })
                .Concat(FindSignatures(bytes, new byte[] { 0xFE, 0xFF, 0x09, 0x01 }).Select(x => new { offset = x, signature = "FE FF 09 01", note = "Xbox embedded signature; not proof of Windows compatibility" })).OrderBy(x => x.offset).ToArray();
            var structure = AnalyzeStructure(bytes, strings);
            bool valid = bytes.Length >= 4 && bytes.AsSpan(0, 4).SequenceEqual(XboxMagic);
            string state = valid ? "XboxNativeInspectionOnly" : "UnknownOrInvalidXboxEffect";
            names.TryGetValue(basename, out var source);
            results.Add(new { file = basename, sourceXnb = source, bytes = bytes.Length, sha256 = sha,
                magic = bytes.Length >= 4 ? $"0x{BitConverter.ToUInt32(bytes, 0):X8}" : "truncated",
                state, fnaCompatible = false, embeddedSignatures = signatures,
                shaderProfiles = profiles, structure, identifierCandidates = identifiers,
                readableStrings = strings.Select(x => new { x.Offset, x.Value }).ToArray(),
                warning = "Header values and length-prefixed strings are structural observations, NOT verified parameter types or pass tables. No HLSL was reconstructed." });
            if (valid) inspected++; else rejected++;
            Console.WriteLine($"[{state}] {basename}: {bytes.Length} bytes, {profiles.Length} profile string(s), {identifiers.Length} identifier candidate(s)");
        }
        if (File.Exists(input) && Path.GetExtension(input).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var archive = ZipFile.OpenRead(input);
            foreach (var entry in archive.Entries.Where(x => x.Name.EndsWith(".xbox-effect.bin", StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.FullName, StringComparer.Ordinal))
            {
                if (entry.Length > MaxPayloadBytes || entry.Length < 4) { rejected++; Console.Error.WriteLine("Invalid entry size: " + entry.FullName); continue; }
                using var stream = entry.Open();
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                if (memory.Length != entry.Length) { rejected++; continue; }
                Inspect(entry.Name, memory.ToArray());
            }
        }
        else if (Directory.Exists(input))
        {
            foreach (var path in Directory.EnumerateFiles(input, "*.xbox-effect.bin", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
            {
                var info = new FileInfo(path);
                if (info.Length > MaxPayloadBytes || info.Length < 4) { rejected++; continue; }
                Inspect(path, File.ReadAllBytes(path));
            }
        }
        else if (File.Exists(input))
        {
            var info = new FileInfo(input);
            if (info.Length > MaxPayloadBytes || info.Length < 4) { Console.Error.WriteLine("Invalid payload size"); return 2; }
            Inspect(input, File.ReadAllBytes(input));
        }
        else { Console.Error.WriteLine("Input not found: " + input); return 2; }
        var jsonPath = Path.Combine(output, "xbox-effect-metadata.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        var summaryPath = Path.Combine(output, "xbox-effect-summary.txt");
        File.WriteAllText(summaryPath, $"Xbox effect inspection (not conversion)\nInspected: {inspected}\nRejected: {rejected}\nMetadata: {jsonPath}\nStructural observations are provisional; parameter types and passes are not yet verified.\nNo shaders were modified or deployed.\n");
        Console.WriteLine($"Inspection complete: {inspected} Xbox payload(s), {rejected} rejected. Report: {jsonPath}");
        return rejected == 0 && inspected > 0 ? 0 : 1;
    }

    // Non-destructive structural probe. Values are explicitly offset-labelled observations;
    // do not interpret arbitrary integers as typed effect records or deploy them.
    private static object AnalyzeStructure(byte[] bytes, List<(int Offset, string Value)> strings)
    {
        uint? U32(int offset) => offset >= 0 && offset <= bytes.Length - 4
            ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4)) : null;
        var header = new {
            xboxMagicOffset = 0,
            xboxMagic = U32(0),
            embeddedEffectMarkerOffset = bytes.Length >= 20 && bytes.AsSpan(16, 4).SequenceEqual(new byte[] { 0xFE, 0xFF, 0x09, 0x01 }) ? (int?)16 : null,
            headerDwords = Enumerable.Range(0, Math.Min(16, bytes.Length / 4)).Select(i => new { offset = i * 4, value = U32(i * 4) }).ToArray()
        };
        // The Xbox format contains length-prefixed ASCII fields. Recognize only a
        // byte-length prefix immediately before a zero-terminated string. This is
        // evidence of a named field, not evidence of its type or owning record.
        var lengthPrefixedNames = strings.Where(x => x.Offset > 0 && x.Value.Length >= 3 &&
                x.Value.Length <= 127 && bytes[x.Offset - 1] == x.Value.Length &&
                x.Offset + x.Value.Length < bytes.Length && bytes[x.Offset + x.Value.Length] == 0 &&
                IdentifierPattern.IsMatch(x.Value))
            .Select(x => new { lengthOffset = x.Offset - 1, stringOffset = x.Offset,
                name = x.Value, length = x.Value.Length }).ToArray();
        var shaderStages = strings.Where(x => ProfilePattern.IsMatch(x.Value))
            .Select(x => new { profileOffset = x.Offset, profile = x.Value,
                precedingDword = U32(x.Offset - 4), followingDword = U32(x.Offset + x.Value.Length + 1) }).ToArray();
        return new { header, lengthPrefixedNames, shaderStages,
            interpretation = "Provisional structural observations; no verified typed parameter/technique/pass records" };
    }

    private static List<(int Offset, string Value)> ExtractStrings(byte[] bytes)
    {
        var results = new List<(int, string)>();
        for (int i = 0; i < bytes.Length;)
        {
            if (bytes[i] < 32 || bytes[i] > 126) { i++; continue; }
            int start = i;
            while (i < bytes.Length && bytes[i] >= 32 && bytes[i] <= 126) i++;
            int length = i - start;
            if (length >= 3 && length <= 256)
                results.Add((start, Encoding.ASCII.GetString(bytes, start, length)));
        }
        return results;
    }
    private static IEnumerable<int> FindSignatures(byte[] bytes, byte[] signature)
    {
        for (int i = 0; i <= bytes.Length - signature.Length; i++)
            if (bytes.AsSpan(i, signature.Length).SequenceEqual(signature)) yield return i;
    }
}
