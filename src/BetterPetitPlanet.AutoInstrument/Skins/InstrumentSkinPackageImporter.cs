using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BetterPetitPlanet.AutoInstrument.Skins;

public sealed record InstrumentSkinPackageImportResult(string Id, string DisplayName, bool HasCleanupFailure = false);

/// <summary>Safely stages, validates, and atomically installs a data-only skin package from a local ZIP file.</summary>
public sealed class InstrumentSkinPackageImporter
{
    private const string StagingDirectoryPrefix = ".instrument-skin-import-";
    private const long ArchiveMetadataAllowance = 16L * 1024 * 1024;
    private readonly InstrumentSkinRepository _repository;
    private readonly InstrumentSkinPackageValidator _validator;
    private readonly InstrumentSkinResourceLimits _limits;

    public InstrumentSkinPackageImporter(InstrumentSkinRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _validator = repository.PackageValidator;
        _limits = _validator.Limits;
    }

    public async Task<InstrumentSkinPackageImportResult> ImportAsync(string archivePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(archivePath)) throw new ArgumentException("AutoInstrument.Skin.ArchivePathRequired", nameof(archivePath));
        if (!Path.GetExtension(archivePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("AutoInstrument.Skin.ImportFailed");
        if (!File.Exists(archivePath)) throw new FileNotFoundException("AutoInstrument.Skin.PackageNotFound", archivePath);
        cancellationToken.ThrowIfCancellationRequested();

        string skinsDirectory = _repository.SkinsDirectory;
        InstrumentSkinPackageValidator.RejectReparsePoints(skinsDirectory);
        Directory.CreateDirectory(skinsDirectory);
        InstrumentSkinPackageValidator.RejectReparsePoints(skinsDirectory);
        string? stagingDirectory = null;
        bool installed = false;
        Exception? importFailure = null;
        try
        {
            using var archiveStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            long maximumArchiveBytes = _limits.MaxPackageBytes > long.MaxValue - ArchiveMetadataAllowance
                ? long.MaxValue
                : _limits.MaxPackageBytes + ArchiveMetadataAllowance;
            if (archiveStream.Length > maximumArchiveBytes)
                throw new InvalidOperationException("AutoInstrument.Skin.ImportFailed");
            ValidateArchiveMetadata(archiveStream, 2L * _limits.MaxFiles, cancellationToken);
            archiveStream.Position = 0;
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);
            List<ArchiveEntryPlan> entries = PlanEntries(archive, cancellationToken);
            var (packageRelativeRoot, isThemePlugin) = FindPackageRoot(entries);

            stagingDirectory = Path.Combine(skinsDirectory, StagingDirectoryPrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingDirectory);
            InstrumentSkinPackageValidator.RejectReparsePoints(stagingDirectory);
            string extractionDirectory = Path.Combine(stagingDirectory, ".unpacked");
            Directory.CreateDirectory(extractionDirectory);

            long totalBytes = 0;
            byte[] buffer = new byte[64 * 1024];
            foreach (ArchiveEntryPlan plan in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string destinationPath = GetDestinationPath(extractionDirectory, plan.RelativePath);
                if (plan.IsDirectory)
                {
                    Directory.CreateDirectory(destinationPath);
                    InstrumentSkinPackageValidator.RejectReparsePoints(destinationPath);
                    continue;
                }

                string? parent = Path.GetDirectoryName(destinationPath);
                if (parent == null) throw new InvalidOperationException("AutoInstrument.Skin.ImportFailed");
                Directory.CreateDirectory(parent);
                InstrumentSkinPackageValidator.RejectReparsePoints(parent);
                string validatorPath = InstrumentSkinPackageValidator.ResolvePath(extractionDirectory, plan.RelativePath);
                long perFileLimit = GetPerFileLimit(plan.RelativePath);
                long fileBytes = 0;
                using Stream source = plan.Entry.Open();
                await using var destination = new FileStream(validatorPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                while (true)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    if (read > perFileLimit - fileBytes)
                        throw new InvalidOperationException("AutoInstrument.Skin.ImportFailed");
                    if (read > _limits.MaxPackageBytes - totalBytes)
                        throw new InvalidOperationException("AutoInstrument.Skin.ImportFailed");
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    fileBytes += read;
                    totalBytes += read;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            string packageDirectory = packageRelativeRoot.Length == 0
                ? extractionDirectory
                : Path.Combine(extractionDirectory, packageRelativeRoot.Replace('/', Path.DirectorySeparatorChar));
            string id = ReadManifestId(packageDirectory, isThemePlugin);
            InstrumentSkinPackageValidator.ValidateId(id);
            if (packageRelativeRoot.Length == 0)
            {
                string idDirectory = Path.Combine(stagingDirectory, id);
                Directory.Move(packageDirectory, idDirectory);
                packageDirectory = idDirectory;
            }
            if (FindInstalledDirectory(skinsDirectory, id) != null)
                throw new InvalidOperationException("AutoInstrument.Skin.AlreadyInstalled");

            string installedId;
            string displayName;
            if (isThemePlugin)
            {
                ReferenceSkinDefinition theme = _validator.ValidateThemeDirectory(packageDirectory, id, cancellationToken);
                installedId = theme.Id;
                displayName = theme.DisplayName;
            }
            else
            {
                InstrumentSkinManifest manifest = _validator.ValidateDirectory(packageDirectory, id, cancellationToken);
                installedId = manifest.Id;
                displayName = manifest.DisplayName;
            }
            cancellationToken.ThrowIfCancellationRequested();
            string destinationDirectory = Path.Combine(skinsDirectory, installedId);
            if (FindInstalledDirectory(skinsDirectory, installedId) != null)
                throw new InvalidOperationException("AutoInstrument.Skin.AlreadyInstalled");

            try
            {
                Directory.Move(packageDirectory, destinationDirectory);
                installed = true;
            }
            catch (IOException ex) when (FindInstalledDirectory(skinsDirectory, installedId) != null)
            {
                throw new InvalidOperationException("AutoInstrument.Skin.AlreadyInstalled", ex);
            }

            var result = new InstrumentSkinPackageImportResult(installedId, displayName);
            try
            {
                Directory.Delete(stagingDirectory, recursive: true);
                stagingDirectory = null;
            }
            catch (Exception ex) when (installed)
            {
                Trace.TraceWarning("AutoInstrument.Skin.StagingCleanupFailed ErrorType={0}", ex.GetType().Name);
                stagingDirectory = null;
                return result with { HasCleanupFailure = true };
            }
            return result;
        }
        catch (OperationCanceledException ex)
        {
            importFailure = ex;
            throw;
        }
        catch (InvalidOperationException ex)
        {
            importFailure = ex;
            throw;
        }
        catch (InvalidDataException ex)
        {
            importFailure = new InvalidOperationException("AutoInstrument.Skin.ImportFailed", ex);
            throw importFailure;
        }
        catch (JsonException ex)
        {
            importFailure = new InvalidOperationException("AutoInstrument.Skin.ImportFailed", ex);
            throw importFailure;
        }
        catch (ArgumentException ex)
        {
            importFailure = new InvalidOperationException("AutoInstrument.Skin.ImportFailed", ex);
            throw importFailure;
        }
        catch (Exception ex)
        {
            importFailure = ex;
            throw;
        }
        finally
        {
            if (stagingDirectory != null && Directory.Exists(stagingDirectory))
            {
                try
                {
                    Directory.Delete(stagingDirectory, recursive: true);
                }
                catch (Exception cleanupError) when (importFailure != null)
                {
                    throw new InvalidOperationException("AutoInstrument.Skin.StagingCleanupFailed",
                        new AggregateException(importFailure, cleanupError));
                }
            }
        }
    }

    private List<ArchiveEntryPlan> PlanEntries(ZipArchive archive, CancellationToken cancellationToken)
    {
        long maximumEntries = 2L * _limits.MaxFiles;
        if (archive.Entries.Count > maximumEntries)
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveEntries");

        var plans = new List<ArchiveEntryPlan>(archive.Entries.Count);
        var explicitEntries = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int fileCount = 0;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RejectSpecialEntry(entry);
            (string relativePath, bool isDirectory) = NormalizeEntryPath(entry);
            if (!isDirectory && !IsAllowedDataFile(relativePath))
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveEntries");
            if (!explicitEntries.TryAdd(relativePath, isDirectory))
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveEntries");

            string[] segments = relativePath.Split('/');
            int directoryDepth = isDirectory ? segments.Length : segments.Length - 1;
            if (directoryDepth > _limits.MaxFiles)
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveEntries");

            for (int i = 1; i < segments.Length; i++)
            {
                string parent = string.Join("/", segments.Take(i));
                if (explicitEntries.TryGetValue(parent, out bool parentIsDirectory) && !parentIsDirectory)
                    throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveEntries");
                if (directories.Add(parent) && directories.Count > _limits.MaxFiles)
                    throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveEntries");
            }

            if (isDirectory)
            {
                if (directories.Add(relativePath) && directories.Count > _limits.MaxFiles)
                    throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveEntries");
            }
            else
            {
                fileCount++;
                if (fileCount > _limits.MaxFiles)
                    throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveEntries");
                if (explicitEntries.Keys.Any(path => path.Length > relativePath.Length &&
                    path.StartsWith(relativePath + "/", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveEntries");
            }

            plans.Add(new ArchiveEntryPlan(entry, relativePath, isDirectory));
        }

        if (fileCount == 0) throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveEntries");
        return plans;
    }

    private static void ValidateArchiveMetadata(FileStream archiveStream, long maximumEntries,
        CancellationToken cancellationToken)
    {
        const int EOCDLength = 22;
        const uint EOCDSignature = 0x06054b50;
        const uint ZIP64EOCDSignature = 0x06064b50;
        const uint ZIP64LocatorSignature = 0x07064b50;
        const ushort ZIP64UShortSentinel = ushort.MaxValue;
        const uint ZIP64UIntSentinel = uint.MaxValue;

        long fileLength = archiveStream.Length;
        int tailLength = (int)Math.Min(fileLength, EOCDLength + ushort.MaxValue);
        if (tailLength < EOCDLength) throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");
        byte[] tail = new byte[tailLength];
        archiveStream.Position = fileLength - tailLength;
        archiveStream.ReadExactly(tail);

        int EOCDOffsetInTail = -1;
        for (int offset = tail.Length - EOCDLength; offset >= 0; offset--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(offset)) != EOCDSignature)
                continue;

            int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(offset + 20));
            // ZipArchive selects the last signature before it examines the comment length.
            if (offset + EOCDLength + commentLength != tail.Length)
            {
                if (EOCDOffsetInTail < 0)
                    throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");
                continue;
            }
            if (EOCDOffsetInTail >= 0)
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveDirectory");
            EOCDOffsetInTail = offset;
        }
        if (EOCDOffsetInTail < 0) throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");

        long EOCDAbsoluteOffset = fileLength - tailLength + EOCDOffsetInTail;
        ReadOnlySpan<byte> EOCD = tail.AsSpan(EOCDOffsetInTail, EOCDLength);
        ushort diskNumber = BinaryPrimitives.ReadUInt16LittleEndian(EOCD[4..]);
        ushort centralDirectoryDisk = BinaryPrimitives.ReadUInt16LittleEndian(EOCD[6..]);
        ushort entriesOnDisk16 = BinaryPrimitives.ReadUInt16LittleEndian(EOCD[8..]);
        ushort totalEntries16 = BinaryPrimitives.ReadUInt16LittleEndian(EOCD[10..]);
        uint centralDirectorySize32 = BinaryPrimitives.ReadUInt32LittleEndian(EOCD[12..]);
        uint centralDirectoryOffset32 = BinaryPrimitives.ReadUInt32LittleEndian(EOCD[16..]);
        if (diskNumber != 0 || centralDirectoryDisk != 0)
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveDirectory");
        if (entriesOnDisk16 != totalEntries16)
            throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");

        ulong totalEntries;
        ulong centralDirectorySize;
        ulong centralDirectoryOffset;
        long centralDirectoryEnd;
        bool requiresZIP64 = totalEntries16 == ZIP64UShortSentinel ||
            centralDirectorySize32 == ZIP64UIntSentinel || centralDirectoryOffset32 == ZIP64UIntSentinel;
        long locatorOffset = EOCDAbsoluteOffset - 20;
        bool hasZIP64Locator = false;
        byte[] locator = new byte[20];
        if (locatorOffset >= 0)
        {
            archiveStream.Position = locatorOffset;
            archiveStream.ReadExactly(locator);
            hasZIP64Locator = BinaryPrimitives.ReadUInt32LittleEndian(locator) == ZIP64LocatorSignature;
        }

        if (requiresZIP64 && !hasZIP64Locator)
            throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");
        if (requiresZIP64)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(locator.AsSpan(4)) != 0 ||
                BinaryPrimitives.ReadUInt32LittleEndian(locator.AsSpan(16)) != 1)
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveDirectory");

            ulong ZIP64Offset = BinaryPrimitives.ReadUInt64LittleEndian(locator.AsSpan(8));
            if (ZIP64Offset > (ulong)locatorOffset || (ulong)locatorOffset - ZIP64Offset < 56UL)
                throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");
            byte[] ZIP64Record = new byte[56];
            archiveStream.Position = (long)ZIP64Offset;
            archiveStream.ReadExactly(ZIP64Record);
            if (BinaryPrimitives.ReadUInt32LittleEndian(ZIP64Record) != ZIP64EOCDSignature)
                throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");

            ulong recordSize = BinaryPrimitives.ReadUInt64LittleEndian(ZIP64Record.AsSpan(4));
            if (recordSize < 44 || recordSize > (ulong)ArchiveMetadataAllowance ||
                recordSize != (ulong)locatorOffset - ZIP64Offset - 12UL)
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveDirectory");

            uint ZIP64Disk = BinaryPrimitives.ReadUInt32LittleEndian(ZIP64Record.AsSpan(16));
            uint ZIP64CentralDirectoryDisk = BinaryPrimitives.ReadUInt32LittleEndian(ZIP64Record.AsSpan(20));
            ulong entriesOnDisk64 = BinaryPrimitives.ReadUInt64LittleEndian(ZIP64Record.AsSpan(24));
            totalEntries = BinaryPrimitives.ReadUInt64LittleEndian(ZIP64Record.AsSpan(32));
            centralDirectorySize = BinaryPrimitives.ReadUInt64LittleEndian(ZIP64Record.AsSpan(40));
            centralDirectoryOffset = BinaryPrimitives.ReadUInt64LittleEndian(ZIP64Record.AsSpan(48));
            if (ZIP64Disk != 0 || ZIP64CentralDirectoryDisk != 0 || entriesOnDisk64 != totalEntries)
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveDirectory");
            if ((totalEntries16 != ZIP64UShortSentinel && totalEntries16 != totalEntries) ||
                (centralDirectorySize32 != ZIP64UIntSentinel && centralDirectorySize32 != centralDirectorySize) ||
                (centralDirectoryOffset32 != ZIP64UIntSentinel && centralDirectoryOffset32 != centralDirectoryOffset))
                throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");
            centralDirectoryEnd = (long)ZIP64Offset;
        }
        else
        {
            totalEntries = totalEntries16;
            centralDirectorySize = centralDirectorySize32;
            centralDirectoryOffset = centralDirectoryOffset32;
            centralDirectoryEnd = EOCDAbsoluteOffset;
        }

        if (totalEntries > (ulong)maximumEntries)
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveDirectory");
        if (centralDirectorySize > (ulong)ArchiveMetadataAllowance)
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveDirectory");
        if (centralDirectorySize > (ulong)centralDirectoryEnd || centralDirectoryOffset > (ulong)centralDirectoryEnd ||
            centralDirectorySize > (ulong)centralDirectoryEnd - centralDirectoryOffset)
            throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");
        if (centralDirectoryOffset + centralDirectorySize != (ulong)centralDirectoryEnd)
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveDirectory");

        ValidateCentralDirectory(archiveStream, (long)centralDirectoryOffset, centralDirectoryEnd,
            totalEntries, maximumEntries, cancellationToken);
    }

    private static void ValidateCentralDirectory(FileStream archiveStream, long start, long end,
        ulong declaredEntries, long maximumEntries, CancellationToken cancellationToken)
    {
        const int fileHeaderLength = 46;
        const int digitalSignatureHeaderLength = 6;
        const uint fileHeaderSignature = 0x02014b50;
        const uint digitalSignature = 0x05054b50;
        Span<byte> header = stackalloc byte[fileHeaderLength];
        int actualEntries = 0;
        archiveStream.Position = start;
        while (archiveStream.Position < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long remaining = end - archiveStream.Position;
            if (remaining < digitalSignatureHeaderLength)
                throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");

            archiveStream.ReadExactly(header[..(int)Math.Min(remaining, fileHeaderLength)]);
            uint signature = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (signature == digitalSignature)
            {
                // A directory's optional digital signature must occupy the exact remainder.
                int signatureLength = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
                if (remaining != digitalSignatureHeaderLength + signatureLength)
                    throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");
                break;
            }
            if (signature != fileHeaderSignature || remaining < fileHeaderLength)
                throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");
            if (++actualEntries > maximumEntries)
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveDirectory");

            int variableLength = BinaryPrimitives.ReadUInt16LittleEndian(header[28..]) +
                BinaryPrimitives.ReadUInt16LittleEndian(header[30..]) +
                BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);
            if (variableLength > remaining - fileHeaderLength)
                throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");
            archiveStream.Position += variableLength;
        }

        if ((ulong)actualEntries != declaredEntries)
            throw new InvalidDataException("AutoInstrument.Skin.InvalidArchiveDirectory");
    }

    private static (string RelativePath, bool IsDirectory) NormalizeEntryPath(ZipArchiveEntry entry)
    {
        string fullName = entry.FullName;
        if (string.IsNullOrWhiteSpace(fullName) || Path.IsPathRooted(fullName) || fullName.StartsWith('/') ||
            fullName.StartsWith('\\') || fullName.Contains(':'))
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchivePath");

        string normalized = fullName.Replace('\\', '/');
        bool isDirectory = normalized.EndsWith('/') ||
            (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0;
        if (normalized.EndsWith("//", StringComparison.Ordinal))
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchivePath");
        if (normalized.EndsWith('/')) normalized = normalized[..^1];
        if (normalized.Length == 0)
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchivePath");

        string[] segments = normalized.Split('/');
        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == ".." || segment.Contains("..", StringComparison.Ordinal) ||
                segment.EndsWith('.') || segment.EndsWith(' ') || segment.Any(char.IsControl) ||
                segment.IndexOfAny([ '<', '>', '"', '|', '?', '*' ]) >= 0 ||
                Regex.IsMatch(segment.Split('.')[0], @"\A(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])\z", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchivePath");
        }

        return (string.Join("/", segments), isDirectory);
    }

    private static void RejectSpecialEntry(ZipArchiveEntry entry)
    {
        int attributes = entry.ExternalAttributes;
        int unixType = (attributes >> 16) & 0xF000;
        if ((attributes & (int)FileAttributes.ReparsePoint) != 0 || unixType == 0xA000)
            throw new InvalidOperationException("AutoInstrument.Skin.UnsupportedArchiveEntry");
        if (unixType != 0 && unixType is not (0x8000 or 0x4000))
            throw new InvalidOperationException("AutoInstrument.Skin.UnsupportedArchiveEntry");
    }

    private static bool IsAllowedDataFile(string path) => Path.GetExtension(path).ToLowerInvariant() is ".json" or ".png" or ".jpg" or ".jpeg";

    private long GetPerFileLimit(string path) => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)
        ? _limits.MaxManifestBytes
        : _limits.MaxImageBytes;

    private static string GetDestinationPath(string extractionDirectory, string relativePath)
    {
        string root = Path.GetFullPath(extractionDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string destination = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchivePath");
        return destination;
    }

    private static (string RelativeRoot, bool IsThemePlugin) FindPackageRoot(IReadOnlyList<ArchiveEntryPlan> entries)
    {
        if (entries.Any(entry => !entry.IsDirectory && entry.RelativePath.Equals("skin.json", StringComparison.OrdinalIgnoreCase)))
            return (string.Empty, false);
        if (entries.Any(entry => !entry.IsDirectory && entry.RelativePath.Equals("theme.json", StringComparison.OrdinalIgnoreCase)))
            return (string.Empty, true);

        string[] roots = entries.Select(entry => entry.RelativePath.Split('/')[0])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (roots.Length == 1)
        {
            if (entries.Any(entry => !entry.IsDirectory &&
                entry.RelativePath.Equals(roots[0] + "/skin.json", StringComparison.OrdinalIgnoreCase)))
                return (roots[0], false);
            if (entries.Any(entry => !entry.IsDirectory &&
                entry.RelativePath.Equals(roots[0] + "/theme.json", StringComparison.OrdinalIgnoreCase)))
                return (roots[0], true);
        }
        throw new InvalidOperationException("AutoInstrument.Skin.InvalidArchiveRoot");
    }

    private string ReadManifestId(string packageDirectory, bool isThemePlugin)
    {
        string manifestPath = Path.Combine(packageDirectory, isThemePlugin ? "theme.json" : "skin.json");
        using FileStream stream = InstrumentSkinPackageValidator.OpenRead(manifestPath);
        if (stream.Length > _limits.MaxManifestBytes)
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        using JsonDocument manifest = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 32 });
        if (manifest.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        foreach (JsonProperty prop in manifest.RootElement.EnumerateObject())
        {
            if (prop.Name.Equals("id", StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                return prop.Value.GetString()!;
        }
        throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
    }

    private static string? FindInstalledDirectory(string skinsDirectory, string id)
    {
        if (!Directory.Exists(skinsDirectory)) return null;
        return Directory.EnumerateDirectories(skinsDirectory)
            .FirstOrDefault(path => Path.GetFileName(path).Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record ArchiveEntryPlan(ZipArchiveEntry Entry, string RelativePath, bool IsDirectory);
}
