using System.Buffers.Binary;
using System.IO.Compression;

namespace BetterPetitPlanet.Integrations.Update;

internal static class ZIPPackage
{
    private const int MaxEntries = 20_000;
    private const long MaxUncompressedBytes = 4L * 1024 * 1024 * 1024;
    private const long MaxFileBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxDirectoryBytes = 16 * 1024 * 1024;
    private const uint EOCDSignature = 0x06054b50;
    private const uint DirectorySignature = 0x02014b50;

    public static async Task StageAsync(string file, PackageAsset asset, AppPathResolver stage,
        Func<string, string?> selectTarget, CancellationToken ct)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        int count = ValidateCentralDirectory(input);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        if (archive.Entries.Count != count)
            throw new InvalidDataException("Update.InvalidZIP");

        string prefix = string.IsNullOrEmpty(asset.TargetSubPath)
            ? "" : UpdateFilePaths.NormalizeRelative(asset.TargetSubPath.TrimEnd('/', '\\')) + "/";
        var targets = new List<(ZipArchiveEntry Entry, string Destination)>();
        var indexes = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var explicitEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long length = 0;

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            bool directory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            string relative = prefix + UpdateFilePaths.NormalizeRelative(
                directory ? entry.FullName[..^1] : entry.FullName);
            ValidateEntry(entry, directory);
            length += entry.Length;
            if (length > MaxUncompressedBytes || !explicitEntries.Add(relative))
                throw new InvalidDataException("Update.InvalidZIP");

            RegisterPath(indexes, relative, directory);
            if (!directory && selectTarget(relative) is { } target)
                targets.Add((entry, stage.AppPath(target)));
        }
        foreach (var (entry, destination) in targets)
        {
            ct.ThrowIfCancellationRequested();
            UpdateFilePaths.EnsureNoReparsePoints(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await ExtractAsync(entry, destination, ct).ConfigureAwait(false);
        }
    }

    private static void RegisterPath(Dictionary<string, bool> indexes, string path, bool directory)
    {
        while (true)
        {
            if (!indexes.TryAdd(path, directory) && indexes[path] != directory)
                throw new InvalidDataException("Update.InvalidZIP");
            int separator = path.LastIndexOf('/');
            if (separator < 0)
                return;
            path = path[..separator];
            directory = true;
        }
    }

    private static void ValidateEntry(ZipArchiveEntry entry, bool directory)
    {
        int unixKind = (entry.ExternalAttributes >> 16) & 0xf000;
        if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
            (unixKind != 0 && unixKind != (directory ? 0x4000 : 0x8000)) ||
            entry.Length < 0 || entry.Length > MaxFileBytes || (directory && entry.Length != 0))
            throw new InvalidDataException("Update.InvalidZIP");
    }

    private static async Task ExtractAsync(ZipArchiveEntry entry, string destination, CancellationToken ct)
    {
        await using var source = entry.Open();
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long bytes = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            bytes += count;
            if (bytes > entry.Length)
                throw new InvalidDataException("Update.InvalidZIP");
            await target.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
        }
        if (bytes != entry.Length)
            throw new InvalidDataException("Update.InvalidZIP");
        target.Flush(flushToDisk: true);
    }

    private static int ValidateCentralDirectory(FileStream file)
    {
        const int recordLength = 22;
        const int signatureLength = sizeof(uint);
        if (file.Length < recordLength || file.Length > PackageDownloader.MaxZIPBytes)
            throw new InvalidDataException("Update.InvalidZIP");
        var tail = new byte[(int)Math.Min(file.Length, recordLength + ushort.MaxValue)];
        file.Position = file.Length - tail.Length;
        file.ReadExactly(tail);
        int EOCDIndex = -1;
        for (int i = tail.Length - signatureLength; i >= 0; i--)
        {
            var candidate = tail.AsSpan(i);
            if (BinaryPrimitives.ReadUInt32LittleEndian(candidate) != EOCDSignature)
                continue;

            bool endsAtEOF = candidate.Length >= recordLength &&
                recordLength + BinaryPrimitives.ReadUInt16LittleEndian(candidate[20..]) == candidate.Length;
            // ZipArchive chooses the last signature it finds without checking the comment boundary.
            if (EOCDIndex < 0)
            {
                if (!endsAtEOF)
                    throw new InvalidDataException("Update.InvalidZIP");
                EOCDIndex = i;
            }
            else if (endsAtEOF)
            {
                throw new InvalidDataException("Update.InvalidZIP");
            }
        }
        if (EOCDIndex < 0)
            throw new InvalidDataException("Update.InvalidZIP");

        var record = tail.AsSpan(EOCDIndex);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
        long size = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
        long offset = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
        long end = file.Length - record.Length;
        // These bounds also exclude the ZIP64 sentinels that change ZipArchive's directory selection.
        if (BinaryPrimitives.ReadUInt32LittleEndian(record[4..]) != 0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(record[8..]) != count ||
            count is 0 or > MaxEntries || size > MaxDirectoryBytes || offset + size != end)
            throw new InvalidDataException("Update.InvalidZIP");

        file.Position = offset;
        Span<byte> header = stackalloc byte[46];
        for (int entry = 0; entry < count; entry++)
        {
            if (end - file.Position < header.Length)
                throw new InvalidDataException("Update.InvalidZIP");
            file.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != DirectorySignature ||
                BinaryPrimitives.ReadUInt16LittleEndian(header[34..]) != 0)
                throw new InvalidDataException("Update.InvalidZIP");
            file.Position += BinaryPrimitives.ReadUInt16LittleEndian(header[28..]) +
                BinaryPrimitives.ReadUInt16LittleEndian(header[30..]) +
                BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);
        }
        if (file.Position != end)
            throw new InvalidDataException("Update.InvalidZIP");
        file.Position = 0;
        return count;
    }
}
