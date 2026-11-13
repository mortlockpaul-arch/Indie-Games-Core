using MonoTorrent;
using System.IO;
using System.Text.Json;

namespace IndieGames.BuildManager.Services;

public sealed record TorrentProject
{
    public string PackageKind { get; init; } = "Source";
    public string PackageVersion { get; init; } = "";
    public string VersionDisplay => string.IsNullOrWhiteSpace(PackageVersion) ? "Not recorded" : PackageVersion;
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string FolderName { get; init; } = "";
    public string PackageName { get; init; } = "";
    public long PackageBytes { get; init; }
    public long UnpackedBytes { get; init; }
    public int FileCount { get; init; }
    public string Sha256 { get; init; } = "";
    public string ContentSha256 { get; init; } = "";
    public string InfoHash { get; init; } = "";
    public string TorrentBase64 { get; init; } = "";
    public string IconBase64 { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; }
    public string SizeDisplay => $"{PackageBytes / 1048576.0:N1} MB";
    public string SnapshotDisplay => InfoHash.Length >= 10 ? InfoHash[..10] : InfoHash;
    public string CreatedDisplay => CreatedUtc == default ? "Unknown" : CreatedUtc.ToLocalTime().ToString("dd MMM HH:mm");
}

public sealed class TorrentCatalogue
{
    public int Version { get; init; } = 1;
    public List<TorrentProject> Projects { get; init; } = [];
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    public const int MaximumCatalogueBytes = 32 * 1024 * 1024;

    public static async Task<TorrentCatalogue> LoadAsync(string location, CancellationToken token)
    {
        using var memory = new MemoryStream();
        if (Uri.TryCreate(location, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http"))
        {
            using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var response = await client.GetAsync(uri, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            await CopyBoundedAsync(stream, memory, token);
        }
        else
        {
            await using var stream = File.OpenRead(location);
            await CopyBoundedAsync(stream, memory, token);
        }
        return await ParseAsync(memory.ToArray(), token);
    }

    public static async Task<TorrentCatalogue> ParseAsync(byte[] bytes, CancellationToken token)
    {
        if (bytes.Length > MaximumCatalogueBytes) throw new InvalidDataException($"Catalogue exceeds {MaximumCatalogueBytes / (1024 * 1024)} MiB.");
        var catalogue = JsonSerializer.Deserialize<TorrentCatalogue>(bytes, JsonOptions) ?? throw new InvalidDataException("Empty catalogue.");
        if (catalogue.Version != 1 || catalogue.Projects == null || catalogue.Projects.Count > 1000)
            throw new InvalidDataException("Unsupported catalogue version or project count.");
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in catalogue.Projects)
        {
            token.ThrowIfCancellationRequested();
            await ValidateAsync(project);
            if (!hashes.Add(project.InfoHash)) throw new InvalidDataException("Duplicate torrent in catalogue.");
        }
        return catalogue;
    }

    private static async Task CopyBoundedAsync(Stream input, Stream output, CancellationToken token)
    {
        byte[] buffer = new byte[81920]; int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            if (output.Length + read > MaximumCatalogueBytes) throw new InvalidDataException($"Catalogue exceeds {MaximumCatalogueBytes / (1024 * 1024)} MiB.");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
    }

    public async Task SaveAsync(string path, CancellationToken token)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);
        if (json.Length > MaximumCatalogueBytes) throw new InvalidDataException($"Catalogue exceeds {MaximumCatalogueBytes / (1024 * 1024)} MiB.");
        string full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string temporary = full + ".tmp-" + Guid.NewGuid().ToString("N");
        try { await File.WriteAllBytesAsync(temporary, json, token); File.Move(temporary, full, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static string CreatePackageName(string name, string packageKind, string? packageVersion)
    {
        string title = CleanFileNamePart(name, 100);
        string deviceName = title.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (deviceName is "CON" or "PRN" or "AUX" or "NUL" ||
            (deviceName.Length == 4 && (deviceName.StartsWith("COM", StringComparison.Ordinal) ||
                deviceName.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(deviceName[3])))
            title = "_" + title;
        if (title.Length == 0) title = "Untitled";
        string kind = packageKind == "Game" ? "game" : "source";
        string version = CleanFileNamePart(packageVersion ?? "", 128);
        string versionLabel = version.Length == 0 ? "version unknown"
            : version.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? version : $"v{version}";
        return $"{title} ({kind}) {versionLabel}.zip";
    }

    private static string CleanFileNamePart(string value, int maxLength)
    {
        const string invalidCharacters = "<>:\"/\\|?*";
        string cleaned = new(value.Trim().Select(character =>
            char.IsControl(character) || invalidCharacters.Contains(character) ? '_' : character).ToArray());
        if (cleaned.Length > maxLength)
        {
            int length = char.IsHighSurrogate(cleaned[maxLength - 1]) ? maxLength - 1 : maxLength;
            cleaned = cleaned[..length];
        }
        return cleaned.TrimEnd(' ', '.');
    }

    public static async Task<Torrent> ValidateAsync(TorrentProject project)
    {
        if (project == null || project.PackageKind is not ("Source" or "Game") || !Guid.TryParseExact(project.Id, "N", out _) || string.IsNullOrWhiteSpace(project.Name) || project.Name.Length > 200)
            throw new InvalidDataException("Invalid project identity.");
        if (project.PackageVersion is null || project.PackageVersion.Length > 128 || project.PackageVersion.Any(char.IsControl))
            throw new InvalidDataException("Invalid package version.");
        ValidateIcon(project.IconBase64);
        if (!string.IsNullOrEmpty(project.ContentSha256) && (project.ContentSha256.Length != 64 || !project.ContentSha256.All(Uri.IsHexDigit)))
            throw new InvalidDataException("Invalid snapshot content hash.");
        ProjectBundle.ValidateSegment(project.FolderName);
        if (project.FolderName.StartsWith('.')) throw new InvalidDataException("Project folder cannot start with a dot.");
        string versionedPackageName = CreatePackageName(project.Name, project.PackageKind, project.PackageVersion);
        if ((project.PackageName != project.Id + ".zip" && project.PackageName != versionedPackageName) ||
            project.PackageBytes <= 0 || project.PackageBytes > 101L * 1024 * 1024 * 1024 || project.UnpackedBytes < 0 ||
            project.UnpackedBytes > 100L * 1024 * 1024 * 1024 || project.FileCount is < 1 or > 100000)
            throw new InvalidDataException("Invalid package name, size or file count.");
        if (string.IsNullOrEmpty(project.Sha256) || project.Sha256.Length != 64 || !project.Sha256.All(Uri.IsHexDigit) || string.IsNullOrEmpty(project.InfoHash) || project.InfoHash.Length != 40 || !project.InfoHash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid package hash.");
        if (string.IsNullOrEmpty(project.TorrentBase64) || project.TorrentBase64.Length > 4 * 1024 * 1024) throw new InvalidDataException("Torrent metadata is missing or too large.");
        var torrent = await Torrent.LoadAsync(Convert.FromBase64String(project.TorrentBase64));
        if (torrent.Name != project.PackageName || torrent.Files.Count != 1 || torrent.Files[0].Path != project.PackageName ||
            torrent.Size != project.PackageBytes || !string.Equals(torrent.InfoHashes.V1?.ToHex(), project.InfoHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Torrent metadata does not match the catalogue entry.");
        return torrent;
    }

    public static void ValidateIcon(string? icon)
    {
        if (string.IsNullOrEmpty(icon)) return; // Older catalogues have no artwork.
        if (icon.Length > 65536) throw new InvalidDataException("Catalogue icon is too large.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(icon); }
        catch (FormatException ex) { throw new InvalidDataException("Invalid catalogue icon.", ex); }
        byte[] signature = [137,80,78,71,13,10,26,10];
        if (bytes.Length < 33 || !bytes.AsSpan(0,8).SequenceEqual(signature) ||
            System.Text.Encoding.ASCII.GetString(bytes,12,4) != "IHDR")
            throw new InvalidDataException("Catalogue artwork must be a PNG image.");
        uint width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16,4));
        uint height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20,4));
        if (width is 0 or > 128 || height is 0 or > 128) throw new InvalidDataException("Catalogue artwork exceeds 128 pixels.");
    }
}
