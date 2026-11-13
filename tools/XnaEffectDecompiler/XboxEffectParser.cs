using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XboxEffectAnalysis;

/// <summary>Read-only, bounded structural inspection of extracted Xbox 360 XNA effect payloads.
/// Does not translate shaders or produce FNA-compatible bytecode.</summary>
public static class XboxEffectParser
{
    private const uint OuterMagic = 0xBCF00BCF;
    private const uint InnerMagic = 0xFEFF0901;

    public sealed record Field(int Offset, uint Value);
    public sealed record StringCandidate(int Offset, string Text);
    public sealed record ShaderCandidate(
        int Offset, string Signature, string Profile, string Encoding,
        int? RecordStart, uint? RecordLengthField,
        int? DeclaredRecordEnd, bool DeclaredRecordFitsFile,
        bool RecordEndsAtProfileString,
        int? EndTokenOffset, bool ValidatedD3D9Bytecode,
        string ValidationStatus, string ContextBeforeHex, string ContextAfterHex);
    public sealed record ShaderProfile(int Offset, string Profile);
    public sealed record Inspection(
        string SourceFile, int Length, string Sha256,
        bool Valid, string? Error,
        uint OuterMagic, uint WrapperField4, uint WrapperField8, uint WrapperField12,
        uint InnerMagic, uint InnerField20, uint InnerField24, uint InnerField28,
        IReadOnlyList<Field> HeaderWords,
        IReadOnlyList<StringCandidate> Strings,
        string? BoundaryContextHex,
        IReadOnlyList<ShaderProfile> ShaderProfiles,
        IReadOnlyList<ShaderCandidate> ShaderCandidates);

    private static uint Be32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));

    public static Inspection Inspect(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        string hash = Convert.ToHexString(SHA256.HashData(data));
        uint Word(int offset) => data.Length >= offset + 4 ? Be32(data, offset) : 0;
        var words = new List<Field>();
        for (int offset = 0; offset + 4 <= Math.Min(data.Length, 64); offset += 4)
            words.Add(new Field(offset, Word(offset)));

        var strings = new List<StringCandidate>();
        // Heuristic only: printable ASCII runs may be names, metadata or coincidental bytes.
        for (int i = 0; i < data.Length;)
        {
            if (data[i] < 32 || data[i] > 126) { i++; continue; }
            int start = i;
            while (i < data.Length && data[i] >= 32 && data[i] <= 126) i++;
            if (i - start >= 3 && i - start <= 128)
                strings.Add(new StringCandidate(start, Encoding.ASCII.GetString(data, start, i - start)));
        }

        string? error = null;
        if (data.Length < 32) error = "Truncated header (minimum 32 bytes)";
        else if (Word(0) != OuterMagic) error = "Unrecognized outer magic";
        else if (Word(4) != 16) error = "Unexpected embedded header offset";
        else if (Word(16) != InnerMagic) error = "Unrecognized embedded effect magic";

        uint candidate = Word(20);
        string? boundary = null;
        if (candidate < data.Length)
        {
            int offset = checked((int)candidate);
            boundary = Convert.ToHexString(data.AsSpan(offset, Math.Min(48, data.Length - offset)));
        }
        var profiles = FindProfiles(data);
        var candidates = FindShaderCandidates(data);
        return new Inspection(path, data.Length, hash, error is null, error,
            Word(0), Word(4), Word(8), Word(12), Word(16), Word(20), Word(24), Word(28),
            words, strings, boundary, profiles, candidates);
    }

    // A profile string is a diagnostic clue, not an executable shader entry point.
    private static IReadOnlyList<ShaderProfile> FindProfiles(byte[] data)
    {
        var result = new List<ShaderProfile>();
        foreach (string profile in new[] { "ps_3_0", "vs_3_0", "ps_2_0", "vs_2_0" })
        {
            byte[] needle = Encoding.ASCII.GetBytes(profile);
            for (int i = 0; i <= data.Length - needle.Length; i++)
                if (data.AsSpan(i, needle.Length).SequenceEqual(needle))
                    result.Add(new ShaderProfile(i, profile));
        }
        return result.OrderBy(x => x.Offset).ToArray();
    }

    // Diagnostic signature scan. The Xbox effect container uses big-endian
    // fields; the presence of a shader-model token does not establish that
    // subsequent bytes are standard PC D3D9 shader instructions.
    private static IReadOnlyList<ShaderCandidate> FindShaderCandidates(byte[] data)
    {
        var result = new List<ShaderCandidate>();
        for (int i = 0; i <= data.Length - 4; i++)
        {
            uint be = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i, 4));
            uint le = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i, 4));
            bool beMatch = IsShaderVersion(be);
            bool leMatch = IsShaderVersion(le);
            if (!beMatch && !leMatch) continue;

            // Avoid duplicate candidates for palindromic or ambiguous signatures.
            bool bigEndian = beMatch;
            uint version = bigEndian ? be : le;
            string profile = ((version >> 16) == 0xFFFF ? "ps_" : "vs_") +
                ((version >> 8) & 0xFF) + "_" + (version & 0xFF);

            // These fields are hypotheses based on observed Xbox records,
            // not a validated record-layout specification.
            int? start = i >= 8 ? i - 8 : null;
            uint? length = i >= 4 ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i - 4, 4)) : null;
            int? recordEnd = null;
            bool fits = false;
            if (start.HasValue && length.HasValue && length.Value <= int.MaxValue)
            {
                long end = (long)start.Value + length.Value;
                if (end <= int.MaxValue)
                {
                    recordEnd = (int)end;
                    fits = end > i + 4 && end <= data.Length;
                }
            }

            // In the supplied seven samples the candidate record ends exactly
            // after the matching profile string (e.g. ps_3_0 + NUL).
            // This supports a record-boundary hypothesis, not bytecode validity.
            bool endsAtProfile = fits && recordEnd.HasValue &&
                recordEnd.Value >= profile.Length + 1 &&
                Encoding.ASCII.GetString(data, recordEnd.Value - profile.Length - 1, profile.Length) == profile &&
                data[recordEnd.Value - 1] == 0;

            // A standalone D3D9 shader needs a structurally valid instruction
            // stream and an END token. We do not yet have an Xbox instruction
            // decoder, so report potential END words without claiming validity.
            int? endToken = null;
            int limit = fits && recordEnd.HasValue ? recordEnd.Value : Math.Min(data.Length, i + 4096);
            for (int j = i + 4; j + 4 <= limit; j += 4)
            {
                uint token = bigEndian
                    ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(j, 4))
                    : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(j, 4));
                if (token == 0x0000FFFF)
                {
                    endToken = j;
                    break;
                }
            }
            int before = Math.Max(0, i - 24);
            int after = Math.Min(data.Length, i + 48);
            result.Add(new ShaderCandidate(
                i, $"0x{version:X8}", profile,
                bigEndian ? "BigEndian" : "LittleEndian",
                start, length, recordEnd, fits, endsAtProfile, endToken, false,
                endToken.HasValue
                    ? "Candidate END token found; instruction stream unverified"
                    : "No aligned END token found in candidate search window; instruction stream unverified",
                Convert.ToHexString(data.AsSpan(before, i - before)),
                Convert.ToHexString(data.AsSpan(i, after - i))));
        }
        return result;
    }

    private static bool IsShaderVersion(uint token)
    {
        uint stage = token >> 16;
        uint major = (token >> 8) & 0xFF;
        uint minor = token & 0xFF;
        return (stage == 0xFFFE || stage == 0xFFFF) &&
               major >= 1 && major <= 3 && minor <= 1;
    }


    // Conservative section map: identified shader metadata records and every
    // intervening region. Unknown regions are NOT assumed to be GPU bytecode.
    public sealed record BinarySection(
        int Start, int End, int Length, string Kind, string Evidence,
        double ZeroFraction, double PrintableAsciiFraction, double ShannonEntropy,
        string FirstBytesHex, string? ShaderProfile);

    public sealed record SectionMap(
        string SourceFile, int Length, string Sha256,
        IReadOnlyList<BinarySection> Sections, int IdentifiedRecordCount,
        int UnclassifiedBytes, string Warning);

    public static SectionMap InspectSections(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        var inspected = Inspect(path);
        var intervals = new List<(int Start, int End, string Profile)>();
        foreach (var candidate in inspected.ShaderCandidates)
        {
            if (candidate.Encoding != "BigEndian" ||
                !candidate.DeclaredRecordFitsFile || !candidate.RecordEndsAtProfileString ||
                !candidate.RecordStart.HasValue || !candidate.DeclaredRecordEnd.HasValue)
                continue;
            int start = candidate.RecordStart.Value;
            int end = candidate.DeclaredRecordEnd.Value;
            if (start < 0 || end <= start || end > data.Length) continue;
            intervals.Add((start, end, candidate.Profile));
        }
        intervals.Sort((a, b) => a.Start.CompareTo(b.Start));
        var sections = new List<BinarySection>();
        int cursor = 0;
        int unclassified = 0;
        int recordCount = 0;
        foreach (var interval in intervals)
        {
            // Overlaps would make classification ambiguous. Leave them unclassified.
            if (interval.Start < cursor) continue;
            if (interval.Start > cursor)
            {
                sections.Add(DescribeSection(data, cursor, interval.Start,
                    "Unclassified", "Outside identified shader metadata records", null));
                unclassified += interval.Start - cursor;
            }
            sections.Add(DescribeSection(data, interval.Start, interval.End,
                "ShaderMetadataRecord",
                "Big-endian profile signature, bounded length and matching terminal profile string; instructions unverified",
                interval.Profile));
            recordCount++;
            cursor = interval.End;
        }
        if (cursor < data.Length)
        {
            sections.Add(DescribeSection(data, cursor, data.Length,
                "Unclassified", "Outside identified shader metadata records", null));
            unclassified += data.Length - cursor;
        }
        return new SectionMap(path, data.Length, inspected.Sha256, sections,
            recordCount, unclassified,
            "Section boundaries are diagnostic only. No Xbox GPU instructions or FNA-compatible shader have been validated.");
    }

    private static BinarySection DescribeSection(byte[] data, int start, int end,
        string kind, string evidence, string? profile)
    {
        int length = end - start;
        if (length == 0)
            return new BinarySection(start, end, 0, kind, evidence, 0, 0, 0, "", profile);
        int zeros = 0, printable = 0;
        var counts = new int[256];
        for (int i = start; i < end; i++)
        {
            byte b = data[i];
            counts[b]++;
            if (b == 0) zeros++;
            if (b >= 32 && b <= 126) printable++;
        }
        double entropy = 0;
        foreach (int count in counts)
        {
            if (count == 0) continue;
            double probability = (double)count / length;
            entropy -= probability * Math.Log2(probability);
        }
        return new BinarySection(start, end, length, kind, evidence,
            Math.Round((double)zeros / length, 4),
            Math.Round((double)printable / length, 4),
            Math.Round(entropy, 4),
            Convert.ToHexString(data.AsSpan(start, Math.Min(length, 32))), profile);
    }

    public static void WriteSectionMapReport(IEnumerable<string> files, string reportPath)
    {
        var results = files.Select(InspectSections).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(results,
            new JsonSerializerOptions { WriteIndented = true }));
    }

    public static void WriteJsonReport(IEnumerable<string> files, string reportPath)
    {
        var fileList = files.ToArray();
        var results = fileList.Select(Inspect).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(results,
            new JsonSerializerOptions { WriteIndented = true }));
        string sectionReport = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(reportPath))!, "section-map.json");
        WriteSectionMapReport(fileList, sectionReport);
    }
}
