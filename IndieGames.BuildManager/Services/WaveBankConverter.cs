using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace IndieGames.BuildManager.Services;

public static class WaveBankConverter
{
    public sealed record Result(string Asset, string Status, string Detail);
    private sealed record Entry(uint Flags, uint Duration, uint Format, uint LoopStart, uint LoopLength);

    public static async Task<IReadOnlyList<Result>> ConvertAsync(string contentDirectory, string decoderExe,
        Action<string> log, CancellationToken token, bool install = true)
    {
        if (!File.Exists(decoderExe)) throw new FileNotFoundException("vgmstream decoder not found.", decoderExe);
        string content = Path.TrimEndingDirectorySeparator(Path.GetFullPath(contentDirectory));
        string staging = Path.Combine(Path.GetDirectoryName(content)!, "wavebank-conversion", Guid.NewGuid().ToString("N"));
        var results = new List<Result>();
        foreach (string source in Directory.EnumerateFiles(content, "*.xwb", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(content, source);
            try
            {
                string output = Path.Combine(staging, relative);
                bool converted = await ConvertOneAsync(source, output, decoderExe, log, token);
                if (!converted) { results.Add(new(relative, "Skipped", "Already little-endian PCM")); log($"SKIP wave bank: {relative} (already PCM)"); continue; }
                token.ThrowIfCancellationRequested();
                ValidatePcmBank(output, CountEntries(source));
                if (await FilesEqualAsync(source, output, token))
                    throw new InvalidDataException("Converted XWB is identical to source; refusing to install.");
                if (install)
                {
                    string backup = source + ".before-pcm-conversion.bak";
                    if (!File.Exists(backup)) File.Copy(source, backup);
                    string temporary = source + ".pcm-conversion-" + Guid.NewGuid().ToString("N");
                    try { File.Copy(output, temporary); File.Move(temporary, source, overwrite: true); }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
                results.Add(new(relative, install ? "Converted" : "Staged", output));
                log($"{(install ? "Converted" : "Staged")} wave bank: {relative}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { results.Add(new(relative, "Failed", error.Message)); log($"Wave bank conversion failed: {relative}: {error.Message}"); }
        }
        Directory.CreateDirectory(staging);
        string report = Path.Combine(staging, "report.json");
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }), token);
        log($"Wave bank report: {report}");
        return results;
    }


    // Recover an XACT bank using WAV files from a previous vgmstream conversion.
    // Preview/stage by default. Installation is explicit and preserves the original.
    public static async Task<IReadOnlyList<Result>> RecoverFromDecodedAsync(
        string contentDirectory, Action<string> log, CancellationToken token, bool install = false)
    {
        string content = Path.TrimEndingDirectorySeparator(Path.GetFullPath(contentDirectory));
        string game = Path.GetDirectoryName(content)!;
        string conversions = Path.Combine(game, "wavebank-conversion");
        var results = new List<Result>();
        if (!Directory.Exists(conversions))
        {
            log("[AUDIO] No wavebank-conversion directory; run Convert Wave Banks first.");
            return [new Result("wavebank-conversion", "Failed", "Decoded WAV directory not found")];
        }
        var decodedDirectories = Directory.EnumerateDirectories(conversions, "*.xwb.decoded", SearchOption.AllDirectories)
            .Where(d => File.Exists(Path.Combine(d, "00001.wav")))
            .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d)).ToArray();
        string staging = Path.Combine(conversions, "pcm-recovery-" + Guid.NewGuid().ToString("N"));
        foreach (string bank in Directory.EnumerateFiles(content, "*.xwb", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(content, bank);
            string originalBackup = bank + ".before-pcm-conversion.bak";
            string original = File.Exists(originalBackup) ? originalBackup : bank;
            var candidates = decodedDirectories.Where(d => string.Equals(
                Path.GetFileName(d), Path.GetFileName(bank) + ".decoded", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (candidates.Length == 0)
            {
                log($"[AUDIO] SKIP {relative}: no matching decoded WAV directory.");
                results.Add(new(relative, "Skipped", "No matching *.xwb.decoded directory"));
                continue;
            }
            try
            {
                string decoded = candidates[0];
                string output = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                log($"[AUDIO] Rebuilding {relative} from {decoded}; source: {original}");
                bool rebuilt = await ConvertOneAsync(original, output, "", log, token, decoded);
                if (!rebuilt) throw new InvalidDataException("No PCM rebuild was performed.");
                // A successful decoder call alone is not proof of a rebuilt PCM bank.
                // Reject identical output and verify every entry's mini-format and data bounds.
                ValidatePcmBank(output, entriesExpected: CountEntries(original));
                if (await FilesEqualAsync(original, output, token))
                    throw new InvalidDataException("PCM recovery produced a byte-identical copy of the source XWB. Installation blocked. Check whether the bank was already PCM and whether the failing XMA2 audio comes from an XNB instead.");
                if (install)
                {
                    if (!File.Exists(originalBackup)) File.Copy(bank, originalBackup);
                    string temp = bank + ".recovery-" + Guid.NewGuid().ToString("N");
                    try { File.Copy(output, temp); File.Move(temp, bank, overwrite: true); }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                }
                results.Add(new(relative, install ? "Installed" : "Staged", output));
                log($"[AUDIO] {(install ? "Installed" : "Staged")} PCM wave bank: {output}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                results.Add(new(relative, "Failed", ex.Message));
                log($"[AUDIO] FAILED {relative}: {ex.Message}");
            }
        }
        Directory.CreateDirectory(staging);
        string report = Path.Combine(staging, "report.json");
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(results,
            new JsonSerializerOptions { WriteIndented = true }), token);
        log("[AUDIO] PCM recovery report: " + report);
        return results;
    }

    private static async Task<bool> ConvertOneAsync(string source, string output, string decoder,
        Action<string> log, CancellationToken token, string? decodedWavDirectory = null)
    {
        uint version, headerVersion, flags, count, alignment, nameSize;
        byte[] bankName, names, buildTime;
        var entries = new List<Entry>();
        using (var file = File.OpenRead(source))
        using (var reader = new BinaryReader(file))
        {
            string signature = Encoding.ASCII.GetString(reader.ReadBytes(4));
            bool bigEndian = signature == "DNBW";
            if (!bigEndian && signature != "WBND") throw new InvalidDataException("Not an XWB wave bank.");
            uint Read(long offset)
            {
                if (offset < 0 || offset > file.Length - 4) throw new InvalidDataException("Truncated wave bank.");
                file.Position = offset;
                byte[] bytes = reader.ReadBytes(4);
                return bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            }
            version = Read(4);
            if (version <= 41 || version > 46) throw new NotSupportedException($"Wave bank version {version} is not supported (expected 42–46).");
            headerVersion = Read(8);
            uint bankOffset = Read(12), bankLength = Read(16), metadataOffset = Read(20), metadataLength = Read(24);
            uint namesOffset = Read(36), namesLength = Read(40);
            void Region(uint offset, uint length)
            {
                if ((ulong)offset + length > (ulong)file.Length) throw new InvalidDataException("Wave bank segment exceeds file length.");
            }
            Region(bankOffset, bankLength); Region(metadataOffset, metadataLength); Region(namesOffset, namesLength);
            if (bankLength < 96) throw new InvalidDataException("Truncated bank metadata.");
            flags = Read(bankOffset); count = Read(bankOffset + 4);
            if (count == 0 || count > 100000) throw new InvalidDataException("Invalid wave count.");
            uint stride = Read(bankOffset + 72);
            nameSize = Read(bankOffset + 76); alignment = Read(bankOffset + 80);
            if ((flags & 0x20000) != 0) throw new NotSupportedException("Compact wave banks are not supported; original preserved.");
            if (stride != 24 || (ulong)count * stride > metadataLength) throw new InvalidDataException("Unsupported or truncated entry metadata.");
            if (alignment < 4) alignment = 4;
            if (alignment > 65536 || (alignment & (alignment - 1)) != 0) throw new InvalidDataException("Invalid wave bank alignment.");
            file.Position = bankOffset + 8; bankName = reader.ReadBytes(64);
            file.Position = bankOffset + 88; buildTime = reader.ReadBytes(8);
            if (bigEndian) Array.Reverse(buildTime);
            if ((flags & 0x10000) != 0 && (nameSize == 0 || (ulong)count * nameSize > namesLength)) throw new InvalidDataException("Invalid entry name table.");
            file.Position = namesOffset; names = reader.ReadBytes(checked((int)namesLength));
            for (int i = 0; i < count; i++)
            {
                long offset = metadataOffset + i * 24L;
                uint flagsAndDuration = Read(offset);
                entries.Add(new(flagsAndDuration & 15, flagsAndDuration >> 4,
                    Read(offset + 4), Read(offset + 16), Read(offset + 20)));
            }
            if (decodedWavDirectory == null && !bigEndian && entries.All(e => (e.Format & 3) == 0)) return false;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string work = decodedWavDirectory ?? output + ".decoded";
        if (decodedWavDirectory == null) Directory.CreateDirectory(work);
        string audioPath = Path.Combine(work, "pcm.bin");
        using var audio = new FileStream(audioPath, FileMode.Create, FileAccess.ReadWrite);
        using var metadata = new MemoryStream();
        using var entryWriter = new BinaryWriter(metadata, Encoding.UTF8, leaveOpen: true);
        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            string wave = Path.Combine(work, $"{i + 1:D5}.wav");
            if (decodedWavDirectory == null)
                await DecodeAsync(decoder, source, wave, i + 1, token);
            else if (!File.Exists(wave))
                throw new FileNotFoundException($"Decoded WAV {i + 1}/{entries.Count} is missing.", wave);
            using var input = File.OpenRead(wave);
            using var reader = new BinaryReader(input);
            if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF") throw new InvalidDataException("Decoder did not produce a RIFF wave.");
            reader.ReadUInt32();
            if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE") throw new InvalidDataException("Decoder did not produce WAVE audio.");
            (uint Start, uint EndInclusive)? decodedLoop = null;
            byte[]? format = null;
            long dataPosition = 0; uint dataLength = 0;
            while (input.Position + 8 <= input.Length)
            {
                string id = Encoding.ASCII.GetString(reader.ReadBytes(4));
                uint size = reader.ReadUInt32(); long next = input.Position + size + (size & 1);
                if (next > input.Length) throw new InvalidDataException("Truncated decoded WAV chunk.");
                if (id == "fmt ") { if (size > 65536) throw new InvalidDataException("Invalid WAV format block."); format = reader.ReadBytes((int)size); }
                if (id == "smpl" && size >= 60)
                {
                    long chunkStart = input.Position;
                    input.Position = chunkStart + 28;
                    uint loopCount = reader.ReadUInt32();
                    input.Position = chunkStart + 40;
                    uint loopType = reader.ReadUInt32();
                    uint start = reader.ReadUInt32();
                    uint endInclusive = reader.ReadUInt32();
                    if (loopCount == 1 && loopType == 0 && start <= endInclusive)
                        decodedLoop = (start, endInclusive);
                }
                if (id == "data") { dataPosition = input.Position; dataLength = size; }
                input.Position = next;
            }
            if (format == null || format.Length < 16 || dataPosition == 0 || dataLength == 0 ||
                BitConverter.ToUInt16(format, 0) != 1 || BitConverter.ToUInt16(format, 14) != 16)
                throw new InvalidDataException("Decoder must produce nonempty 16-bit PCM audio.");
            uint channels = BitConverter.ToUInt16(format, 2), rate = BitConverter.ToUInt32(format, 4), block = BitConverter.ToUInt16(format, 12);
            if (channels is < 1 or > 7 || rate is < 1 or > 262143 || block != channels * 2 || dataLength % block != 0)
                throw new InvalidDataException("PCM format cannot be represented in an XWB entry.");
            uint samples = dataLength / block;
            Entry entry = entries[i];
            const uint maxDuration = 0x0FFFFFFF;
            if (samples > maxDuration)
                throw new InvalidDataException(
                    $"Decoded wave {i + 1}/{count} has {samples} PCM frames, exceeding the XWB limit of {maxDuration}. " +
                    $"Source duration: {entry.Duration} frames. Decoded WAV: {wave}");

            uint loopStart = entry.LoopStart;
            uint loopLength = entry.LoopLength;
            // XMA decoder trimming can move the loop relative to the original XWB.
            // RIFF smpl stores an inclusive end, while XWB stores a frame count.
            if ((entry.Format & 3) == 1 && loopLength != 0 && decodedLoop is { } loop &&
                loop.EndInclusive < samples)
            {
                uint decodedLength = loop.EndInclusive - loop.Start + 1;
                if (loopStart != loop.Start || loopLength != decodedLength)
                    log($"{Path.GetFileName(source)}: wave {i + 1}/{count} PCM loop " +
                        $"start/length {loopStart}/{loopLength} -> {loop.Start}/{decodedLength}");
                loopStart = loop.Start;
                loopLength = decodedLength;
            }

            ulong loopEnd = (ulong)loopStart + loopLength;
            if (loopEnd > samples)
                throw new InvalidDataException(
                    $"Decoded wave {i + 1}/{count} has loop end {loopEnd} beyond its {samples} PCM frames. " +
                    $"Source duration: {entry.Duration} frames, loop start: {entry.LoopStart}, loop length: {entry.LoopLength}, " +
                    $"source codec tag: {entry.Format & 3}, source rate: {(entry.Format >> 5) & 0x3FFFF} Hz. " +
                    $"Decoded audio: {rate} Hz, {channels} channel(s), {dataLength} PCM bytes. Decoded WAV: {wave}");
            Pad(audio, alignment);
            uint offset = checked((uint)audio.Length);
            input.Position = dataPosition;
            byte[] buffer = new byte[81920]; long remaining = dataLength;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), token);
                if (read == 0) throw new EndOfStreamException();
                await audio.WriteAsync(buffer.AsMemory(0, read), token); remaining -= read;
            }
            entryWriter.Write(entry.Flags | (samples << 4));
            entryWriter.Write((channels << 2) | (rate << 5) | (block << 23) | 0x80000000u);
            entryWriter.Write(offset); entryWriter.Write(dataLength);
            entryWriter.Write(loopStart); entryWriter.Write(loopLength);
            log($"{Path.GetFileName(source)}: decoded wave {i + 1}/{count}");
        }
        entryWriter.Flush();
        uint metadataOffsetOut = 148, namesOffsetOut = checked(metadataOffsetOut + (uint)metadata.Length);
        uint dataOffset = checked((uint)(((ulong)namesOffsetOut + (uint)names.Length + alignment - 1) / alignment * alignment));
        uint audioLength = checked((uint)audio.Length);
        using (var file = File.Create(output))
        using (var writer = new BinaryWriter(file))
        {
            writer.Write(Encoding.ASCII.GetBytes("WBND")); writer.Write(version); writer.Write(headerVersion);
            foreach (var segment in new[] { (52u, 96u), (metadataOffsetOut, (uint)metadata.Length), (0u, 0u),
                (names.Length == 0 ? 0u : namesOffsetOut, (uint)names.Length), (dataOffset, audioLength) })
            { writer.Write(segment.Item1); writer.Write(segment.Item2); }
            // Preserve streaming type and entry names; PCM needs no codec seek tables.
            writer.Write(flags & ~0xA0000u); writer.Write(count); writer.Write(bankName);
            writer.Write(24u); writer.Write(nameSize); writer.Write(alignment); writer.Write(0u); writer.Write(buildTime);
            writer.Write(metadata.ToArray()); writer.Write(names); writer.Flush(); Pad(file, alignment);
            if (file.Position != dataOffset) throw new InvalidDataException("Incorrect wave-data offset.");
            audio.Position = 0; await audio.CopyToAsync(file, token);
            if (file.Length != (long)dataOffset + audioLength) throw new InvalidDataException("Incorrect converted bank length.");
        }
        return true;
    }


    private static int CountEntries(string path)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        string signature = Encoding.ASCII.GetString(reader.ReadBytes(4));
        bool big = signature == "DNBW";
        if (!big && signature != "WBND") throw new InvalidDataException("Invalid XWB signature.");
        uint Read(long offset)
        {
            if (offset < 0 || offset > file.Length - 4) throw new InvalidDataException("Truncated XWB.");
            file.Position = offset;
            var b = reader.ReadBytes(4);
            return big ? BinaryPrimitives.ReadUInt32BigEndian(b) : BinaryPrimitives.ReadUInt32LittleEndian(b);
        }
        uint bankOffset = Read(12);
        uint count = Read(checked((long)bankOffset + 4));
        if (count is 0 or > 100000) throw new InvalidDataException("Invalid XWB entry count.");
        return checked((int)count);
    }

    private static void ValidatePcmBank(string path, int entriesExpected)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (file.Length < 148 || Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WBND")
            throw new InvalidDataException("Invalid little-endian XWB header.");
        uint Read(long offset)
        {
            if (offset < 0 || offset > file.Length - 4) throw new InvalidDataException("Truncated XWB.");
            file.Position = offset;
            return reader.ReadUInt32();
        }
        uint bankOffset = Read(12), bankLength = Read(16);
        uint entryOffset = Read(20), entryLength = Read(24);
        uint waveOffset = Read(44), waveLength = Read(48);
        if ((ulong)bankOffset + bankLength > (ulong)file.Length || bankLength < 96 ||
            (ulong)entryOffset + entryLength > (ulong)file.Length ||
            (ulong)waveOffset + waveLength > (ulong)file.Length)
            throw new InvalidDataException("Invalid XWB segment bounds.");
        uint count = Read(checked((long)bankOffset + 4));
        uint stride = Read(checked((long)bankOffset + 72));
        if (count != entriesExpected || stride != 24 || (ulong)count * stride > entryLength)
            throw new InvalidDataException("XWB entry count or metadata size mismatch.");
        for (int i = 0; i < entriesExpected; i++)
        {
            long pos = checked((long)entryOffset + i * 24L);
            uint format = Read(pos + 4);
            uint offset = Read(pos + 8), length = Read(pos + 12);
            uint channels = (format >> 2) & 7, rate = (format >> 5) & 0x3FFFF;
            uint block = (format >> 23) & 0xFF;
            uint bits = (format >> 31) & 1;
            if ((format & 3) != 0 || bits != 1 || channels is < 1 or > 7 ||
                rate == 0 || block != channels * 2 || length == 0 || length % block != 0 ||
                (ulong)offset + length > waveLength)
                throw new InvalidDataException($"Entry {i + 1} is not valid 16-bit PCM or exceeds wave data bounds.");
        }
    }

    private static async Task<bool> FilesEqualAsync(string a, string b, CancellationToken token)
    {
        var first = new FileInfo(a);
        var second = new FileInfo(b);
        if (first.Length != second.Length) return false;
        using var left = File.OpenRead(a);
        using var right = File.OpenRead(b);
        byte[] x = new byte[81920], y = new byte[81920];
        while (true)
        {
            int n = await left.ReadAsync(x, token);
            if (n == 0) return true;
            int read = 0;
            while (read < n)
            {
                int m = await right.ReadAsync(y.AsMemory(read, n - read), token);
                if (m == 0) return false;
                read += m;
            }
            if (!x.AsSpan(0, n).SequenceEqual(y.AsSpan(0, n))) return false;
        }
    }

    private static void Pad(Stream stream, uint alignment)
    {
        while (stream.Position % alignment != 0) stream.WriteByte(0);
    }

    private static async Task DecodeAsync(string decoder, string source, string output, int index, CancellationToken token)
    {
        var start = new ProcessStartInfo(decoder) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-L", "-s", index.ToString(), "-o", output, source }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start vgmstream.");
        using var registration = token.Register(() => { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(token);
        string error = await stderr; await stdout;
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0 || !File.Exists(output)) throw new InvalidOperationException($"vgmstream failed on wave {index}: {error}");
    }
}
