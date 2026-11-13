using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XboxEffectAnalysis;

/// <summary>Diagnostic extraction of bounded Xbox effect shader-related records.
/// No instruction decoding, HLSL conversion, or deployment is performed.</summary>
public static class XboxShaderRecordExtractor
{
    public sealed record Word(int Offset, uint BigEndianValue, string Hex);
    public sealed record OffsetReference(int FieldOffset, uint RelativeValue, int AbsoluteOffset,
        bool FitsRecord, string? Preview);
    public sealed record Record(string SourceFile, string Profile, int SignatureOffset,
        int RecordStart, int DeclaredLength, int RecordEnd, int ProfileStringOffset,
        int ProfileStringEnd, bool FitsFile, bool ProfileAtRecordEnd,
        string Status, IReadOnlyList<Word> HeaderWords,
        IReadOnlyList<OffsetReference> PossibleOffsets,
        string? ExtractedFile, string? Sha256);

    private static uint Be(byte[] bytes, int at) =>
        BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at, 4));

    public static IReadOnlyList<Record> Inspect(string sourceFile, string? exportDirectory = null)
    {
        var bytes = File.ReadAllBytes(sourceFile);
        var output = new List<Record>();
        if (exportDirectory != null) Directory.CreateDirectory(exportDirectory);
        // Only big-endian, aligned, 3.0 shader signatures. Do not scan the wrapper
        // as a little-endian shader: offset 14 is a known false positive.
        for (int at = 32; at + 4 <= bytes.Length; at += 4)
        {
            uint signature = Be(bytes, at);
            string? profile = signature switch
            {
                0xFFFF0300 => "ps_3_0",
                0xFFFE0300 => "vs_3_0",
                _ => null
            };
            if (profile is null || at < 8) continue;
            int start = at - 8;
            uint length = Be(bytes, start + 4);
            if (length < 12 || length > int.MaxValue) continue;
            long endLong = (long)start + length;
            bool fits = endLong <= bytes.Length;
            int end = fits ? (int)endLong : -1;
            int profileAt = fits ? IndexOfAscii(bytes, profile, at + 4, end) : -1;
            int profileEnd = profileAt >= 0 ? profileAt + profile.Length + 1 : -1;
            bool atEnd = profileEnd == end && profileAt >= 0 && bytes[profileEnd - 1] == 0;
            // Only export candidates with corroborating profile text at the record end.
            if (!fits || !atEnd) continue;
            var words = new List<Word>();
            for (int w = start; w + 4 <= Math.Min(end, at + 48); w += 4)
                words.Add(new Word(w, Be(bytes, w), Convert.ToHexString(bytes.AsSpan(w, 4))));
            var references = new List<OffsetReference>();
            // Offset origin is NOT established. Treat these as hypotheses only.
            for (int w = at + 4; w + 4 <= Math.Min(profileAt, at + 128); w += 4)
            {
                uint value = Be(bytes, w);
                if (value == 0 || value > int.MaxValue || (value & 3) != 0) continue;
                long absolute = (long)at + value;
                bool inside = absolute >= start && absolute < end;
                if (!inside) continue;
                int abs = (int)absolute;
                string preview = Convert.ToHexString(bytes.AsSpan(abs, Math.Min(16, end - abs)));
                references.Add(new OffsetReference(w, value, abs, true, preview));
            }
            string? exported = null;
            string? hash = null;
            if (exportDirectory != null)
            {
                string prefix = Path.GetFileNameWithoutExtension(sourceFile);
                prefix = prefix.Replace(".xbox-effect", "");
                exported = Path.Combine(exportDirectory, $"{prefix}.{profile}.{at:D6}.record.bin");
                byte[] record = bytes.AsSpan(start, (int)length).ToArray();
                File.WriteAllBytes(exported, record);
                hash = Convert.ToHexString(SHA256.HashData(record));
            }
            output.Add(new Record(sourceFile, profile, at, start, (int)length, end,
                profileAt, profileEnd, fits, atEnd,
                "Structured shader-related record; executable bytecode NOT validated",
                words, references, exported, hash));
        }
        return output;
    }

    private static int IndexOfAscii(byte[] data, string text, int from, int to)
    {
        byte[] needle = Encoding.ASCII.GetBytes(text);
        for (int i = from; i + needle.Length < to; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
                if (data[i + j] != needle[j]) { match = false; break; }
            if (match && data[i + needle.Length] == 0) return i;
        }
        return -1;
    }

    public static void WriteReport(IEnumerable<string> files, string reportFile, string? exportDirectory = null)
    {
        var records = files.SelectMany(file => Inspect(file, exportDirectory)).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportFile))!);
        File.WriteAllText(reportFile, JsonSerializer.Serialize(records,
            new JsonSerializerOptions { WriteIndented = true }));
    }
}
