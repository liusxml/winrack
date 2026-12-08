using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;

namespace ChonkyBird.WinRack.Core.Scoop.Scanner;

/// <summary>
/// Persists and incrementally refreshes the compact little-endian binary <c>WRC1</c> catalog index
/// (<c>cache/scoop-catalog.idx</c>) with IEEE 802.3 CRC32 verification and corruption self-healing.
/// </summary>
public sealed class CatalogIndexStore
{
    private const ushort FormatVersion = 1;
    private const int MaxIndexFileBytes = 64 * 1024 * 1024;
    private const int MaxManifestFileBytes = 4 * 1024 * 1024;
    private const int MaxPoolStringBytes = 1024 * 1024;
    private const int MaxPoolEntryCount = 1_000_000;
    private const int MaxTableEntryCount = 500_000;
    private const int MinimumHeaderAndFooterBytes = 4 + 2 + 8 + 4 + 4 + 4 + 4;

    private static ReadOnlySpan<byte> MagicBytes => "WRC1"u8;
    private static readonly uint[] Crc32Table = BuildCrc32Table();
    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly IWinRackPathProvider _pathProvider;
    private readonly AtomicFileWriter _atomicFileWriter;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new <see cref="CatalogIndexStore"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack data root path provider.</param>
    /// <param name="atomicFileWriter">Optional atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    public CatalogIndexStore(
        IWinRackPathProvider pathProvider,
        AtomicFileWriter? atomicFileWriter = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);

        _pathProvider = pathProvider;
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Loads and CRC32-verifies the existing <c>WRC1</c> catalog index from disk without holding file locks.
    /// Automatically deletes the index file if corruption or format mismatch is detected.
    /// </summary>
    /// <param name="snapshot">When returning <see langword="true"/>, receives the decoded catalog snapshot.</param>
    /// <param name="wasCorrupted">Receives <see langword="true"/> when an existing index file failed validation.</param>
    /// <returns><see langword="true"/> if a valid index was loaded; otherwise <see langword="false"/>.</returns>
    public bool TryLoad(out ScoopCatalogSnapshot? snapshot, out bool wasCorrupted)
    {
        snapshot = null;
        wasCorrupted = false;

        var indexPath = _pathProvider.CatalogIndexFilePath;
        if (!LocalPathGuard.IsSafeLocalPath(indexPath) || !File.Exists(indexPath))
        {
            return false;
        }

        byte[] bytes;
        try
        {
            if (!AtomicFileWriter.TryReadBoundedBytesShared(indexPath, MaxIndexFileBytes, out bytes))
            {
                wasCorrupted = true;
                DeleteCorruptIndexBestEffort(indexPath);
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }

        if (!TryDecodeBinarySnapshot(bytes, out var decoded))
        {
            wasCorrupted = true;
            DeleteCorruptIndexBestEffort(indexPath);
            return false;
        }

        snapshot = decoded;
        return true;
    }

    /// <summary>
    /// Incrementally updates or rebuilds the <c>WRC1</c> catalog index for <paramref name="liveBuckets"/>.
    /// Unchanged buckets reuse cached entries; changed or new buckets are re-parsed and persisted atomically.
    /// </summary>
    /// <param name="liveBuckets">Live local buckets discovered on disk.</param>
    /// <param name="forceRebuild">When <see langword="true"/>, bypasses cached buckets and re-indexes everything.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The current <see cref="ScoopCatalogSnapshot"/>.</returns>
    public async Task<ScoopCatalogSnapshot> BuildOrRefreshAsync(
        IReadOnlyList<ScoopBucketInfo> liveBuckets,
        bool forceRebuild = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(liveBuckets);
        cancellationToken.ThrowIfCancellationRequested();

        ScoopCatalogSnapshot? cached = null;
        var wasRebuiltFromCorruption = false;

        if (!forceRebuild)
        {
            TryLoad(out cached, out wasRebuiltFromCorruption);
        }

        if (cached is not null && !forceRebuild && BucketsMatchCache(liveBuckets, cached.Buckets))
        {
            return cached;
        }

        var entriesByBucket = GroupEntriesByBucket(cached);
        var cachedFingerprints = BuildFingerprintLookup(cached);

        var updatedEntries = new List<ScoopCatalogEntry>();
        foreach (var bucket in liveBuckets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!forceRebuild &&
                cachedFingerprints.TryGetValue(bucket.Name, out var cachedFingerprint) &&
                string.Equals(cachedFingerprint, bucket.Fingerprint, StringComparison.Ordinal) &&
                entriesByBucket.TryGetValue(bucket.Name, out var cachedBucketEntries))
            {
                updatedEntries.AddRange(cachedBucketEntries);
                continue;
            }

            updatedEntries.AddRange(ParseBucketManifests(bucket, cancellationToken));
        }

        var snapshot = new ScoopCatalogSnapshot(
            _timeProvider.GetUtcNow(),
            [.. liveBuckets],
            updatedEntries,
            wasRebuiltFromCorruption);

        var binaryPayload = EncodeBinarySnapshot(snapshot);
        await _atomicFileWriter.WriteAllBytesAsync(_pathProvider.CatalogIndexFilePath, binaryPayload, cancellationToken)
            .ConfigureAwait(false);

        return snapshot;
    }

    /// <summary>
    /// Builds an in-memory case-insensitive lookup map keyed by <c>&lt;bucket&gt;/&lt;package&gt;</c>.
    /// </summary>
    /// <param name="snapshot">Catalog snapshot to index.</param>
    /// <returns>A <see cref="FrozenDictionary{TKey, TValue}"/> mapping canonical package keys to entries.</returns>
    public static FrozenDictionary<string, ScoopCatalogEntry> BuildLookupMap(ScoopCatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var map = new Dictionary<string, ScoopCatalogEntry>(snapshot.Entries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in snapshot.Entries)
        {
            map[$"{entry.BucketName}/{entry.PackageName}"] = entry;
        }

        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Searches <paramref name="snapshot"/> in-memory with relevance ranking (<c>exact -> prefix -> substring -> description</c>).
    /// </summary>
    /// <param name="snapshot">Catalog snapshot to search.</param>
    /// <param name="query">Search keyword; empty/whitespace returns top entries up to <paramref name="limit"/>.</param>
    /// <param name="bucketFilter">Optional bucket name filter.</param>
    /// <param name="limit">Maximum number of results to return.</param>
    /// <returns>Ordered matching <see cref="ScoopCatalogEntry"/> items.</returns>
    public static IReadOnlyList<ScoopCatalogEntry> Search(
        ScoopCatalogSnapshot snapshot,
        string? query,
        string? bucketFilter = null,
        int limit = 50)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        var hasBucketFilter = !string.IsNullOrWhiteSpace(bucketFilter);
        var trimmedQuery = query?.Trim();
        var hasQuery = !string.IsNullOrEmpty(trimmedQuery);

        if (!hasQuery)
        {
            var unfiltered = new List<ScoopCatalogEntry>(Math.Min(limit, snapshot.Entries.Count));
            foreach (var entry in snapshot.Entries)
            {
                if (hasBucketFilter && !string.Equals(entry.BucketName, bucketFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                unfiltered.Add(entry);
                if (unfiltered.Count >= limit)
                {
                    break;
                }
            }

            return unfiltered;
        }

        var exactMatches = new List<ScoopCatalogEntry>();
        var prefixMatches = new List<ScoopCatalogEntry>();
        var nameMatches = new List<ScoopCatalogEntry>();
        var descriptionMatches = new List<ScoopCatalogEntry>();

        foreach (var entry in snapshot.Entries)
        {
            if (hasBucketFilter && !string.Equals(entry.BucketName, bucketFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(entry.PackageName, trimmedQuery, StringComparison.OrdinalIgnoreCase))
            {
                exactMatches.Add(entry);
            }
            else if (entry.PackageName.StartsWith(trimmedQuery!, StringComparison.OrdinalIgnoreCase))
            {
                prefixMatches.Add(entry);
            }
            else if (entry.PackageName.Contains(trimmedQuery!, StringComparison.OrdinalIgnoreCase))
            {
                nameMatches.Add(entry);
            }
            else if (entry.Description.Contains(trimmedQuery!, StringComparison.OrdinalIgnoreCase) ||
                     entry.BucketName.Contains(trimmedQuery!, StringComparison.OrdinalIgnoreCase))
            {
                descriptionMatches.Add(entry);
            }
        }

        var results = new List<ScoopCatalogEntry>(Math.Min(limit, exactMatches.Count + prefixMatches.Count + nameMatches.Count + descriptionMatches.Count));
        AppendUpToLimit(results, exactMatches, limit);
        AppendUpToLimit(results, prefixMatches, limit);
        AppendUpToLimit(results, nameMatches, limit);
        AppendUpToLimit(results, descriptionMatches, limit);
        return results;
    }

    private static void AppendUpToLimit(List<ScoopCatalogEntry> destination, List<ScoopCatalogEntry> source, int limit)
    {
        foreach (var item in source)
        {
            if (destination.Count >= limit)
            {
                return;
            }

            destination.Add(item);
        }
    }

    private static bool BucketsMatchCache(IReadOnlyList<ScoopBucketInfo> liveBuckets, IReadOnlyList<ScoopBucketInfo> cachedBuckets)
    {
        if (liveBuckets.Count != cachedBuckets.Count)
        {
            return false;
        }

        var cachedMap = new Dictionary<string, string>(cachedBuckets.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var bucket in cachedBuckets)
        {
            cachedMap[bucket.Name] = bucket.Fingerprint;
        }

        foreach (var live in liveBuckets)
        {
            if (!cachedMap.TryGetValue(live.Name, out var fp) ||
                !string.Equals(fp, live.Fingerprint, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, List<ScoopCatalogEntry>> GroupEntriesByBucket(ScoopCatalogSnapshot? cached)
    {
        var map = new Dictionary<string, List<ScoopCatalogEntry>>(StringComparer.OrdinalIgnoreCase);
        if (cached is null)
        {
            return map;
        }

        foreach (var entry in cached.Entries)
        {
            if (!map.TryGetValue(entry.BucketName, out var list))
            {
                list = [];
                map[entry.BucketName] = list;
            }

            list.Add(entry);
        }

        return map;
    }

    private static Dictionary<string, string> BuildFingerprintLookup(ScoopCatalogSnapshot? cached)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (cached is null)
        {
            return map;
        }

        foreach (var bucket in cached.Buckets)
        {
            map[bucket.Name] = bucket.Fingerprint;
        }

        return map;
    }

    private static List<ScoopCatalogEntry> ParseBucketManifests(ScoopBucketInfo bucket, CancellationToken cancellationToken)
    {
        var entries = new List<ScoopCatalogEntry>();
        if (!LocalPathGuard.IsSafeLocalPath(bucket.ManifestDirectory) || !Directory.Exists(bucket.ManifestDirectory))
        {
            return entries;
        }

        try
        {
            foreach (var manifestFile in Directory.EnumerateFiles(bucket.ManifestDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var entry = TryParseSingleManifestEntry(bucket.Name, manifestFile);
                if (entry is not null)
                {
                    entries.Add(entry);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return entries;
        }

        return entries;
    }

    private static ScoopCatalogEntry? TryParseSingleManifestEntry(string bucketName, string manifestFile)
    {
        if (!LocalPathGuard.IsSafeLocalPath(manifestFile))
        {
            return null;
        }

        try
        {
            if (!AtomicFileWriter.TryReadBoundedBytesShared(manifestFile, MaxManifestFileBytes, out var bytes))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(bytes, LenientJsonOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var root = doc.RootElement;
            var packageName = Path.GetFileNameWithoutExtension(manifestFile);
            var version = ReadOptionalString(root, "version");
            var description = ReadOptionalString(root, "description");
            var homepage = ReadOptionalString(root, "homepage");
            var license = ReadLicenseSummary(root);
            var (archSummary, hasArchShortcuts) = ReadArchitectureSummary(root);
            var hasTopShortcuts = root.TryGetProperty("shortcuts", out var shortcutsProp) &&
                                  shortcutsProp.ValueKind == JsonValueKind.Array &&
                                  shortcutsProp.GetArrayLength() > 0;

            return new ScoopCatalogEntry(
                bucketName,
                packageName,
                version,
                description,
                homepage,
                license,
                archSummary,
                hasTopShortcuts || hasArchShortcuts);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            return null;
        }
    }

    private static string ReadOptionalString(JsonElement root, string name)
        => root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;

    private static string ReadLicenseSummary(JsonElement root)
    {
        if (!root.TryGetProperty("license", out var prop))
        {
            return string.Empty;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString() ?? string.Empty;
        }

        if (prop.ValueKind == JsonValueKind.Object)
        {
            return ReadOptionalString(prop, "identifier");
        }

        return string.Empty;
    }

    private static (string Summary, bool HasShortcuts) ReadArchitectureSummary(JsonElement root)
    {
        if (!root.TryGetProperty("architecture", out var archProp) || archProp.ValueKind != JsonValueKind.Object)
        {
            return (string.Empty, false);
        }

        var keys = new List<string>();
        var hasShortcuts = false;

        foreach (var prop in archProp.EnumerateObject())
        {
            keys.Add(prop.Name);
            if (prop.Value.ValueKind == JsonValueKind.Object &&
                prop.Value.TryGetProperty("shortcuts", out var s) &&
                s.ValueKind == JsonValueKind.Array &&
                s.GetArrayLength() > 0)
            {
                hasShortcuts = true;
            }
        }

        return (keys.Count == 0 ? string.Empty : string.Join(", ", keys), hasShortcuts);
    }

    private static byte[] EncodeBinarySnapshot(ScoopCatalogSnapshot snapshot)
    {
        var pool = new List<string>();
        var poolMap = new Dictionary<string, int>(StringComparer.Ordinal);

        int Intern(string? value)
        {
            if (value is null)
            {
                return -1;
            }

            if (poolMap.TryGetValue(value, out var existingIndex))
            {
                return existingIndex;
            }

            var index = pool.Count;
            pool.Add(value);
            poolMap[value] = index;
            return index;
        }

        foreach (var bucket in snapshot.Buckets)
        {
            Intern(bucket.Name);
            Intern(bucket.RootDirectory);
            Intern(bucket.ManifestDirectory);
            Intern(bucket.OriginUrl);
            Intern(bucket.Fingerprint);
        }

        foreach (var entry in snapshot.Entries)
        {
            Intern(entry.BucketName);
            Intern(entry.PackageName);
            Intern(entry.Version);
            Intern(entry.Description);
            Intern(entry.Homepage);
            Intern(entry.License);
            Intern(entry.Architecture);
        }

        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(MagicBytes);
            writer.Write(FormatVersion);
            writer.Write(snapshot.BuiltAtUtc.UtcTicks);

            writer.Write(pool.Count);
            foreach (var str in pool)
            {
                var utf8 = Encoding.UTF8.GetBytes(str);
                writer.Write(utf8.Length);
                writer.Write(utf8);
            }

            writer.Write(snapshot.Buckets.Count);
            foreach (var bucket in snapshot.Buckets)
            {
                writer.Write(Intern(bucket.Name));
                writer.Write(Intern(bucket.RootDirectory));
                writer.Write(Intern(bucket.ManifestDirectory));
                writer.Write(Intern(bucket.OriginUrl));
                writer.Write(Intern(bucket.Fingerprint));
                writer.Write(bucket.ManifestCount);
                writer.Write(bucket.LastModifiedUtc.UtcTicks);
                writer.Write(bucket.IsGitRepository);
            }

            writer.Write(snapshot.Entries.Count);
            foreach (var entry in snapshot.Entries)
            {
                writer.Write(Intern(entry.BucketName));
                writer.Write(Intern(entry.PackageName));
                writer.Write(Intern(entry.Version));
                writer.Write(Intern(entry.Description));
                writer.Write(Intern(entry.Homepage));
                writer.Write(Intern(entry.License));
                writer.Write(Intern(entry.Architecture));
                writer.Write(entry.HasShortcuts);
            }
        }

        var payloadWithoutCrc = memory.ToArray();
        var crc = ComputeCrc32(payloadWithoutCrc);
        var result = new byte[payloadWithoutCrc.Length + 4];
        payloadWithoutCrc.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(payloadWithoutCrc.Length, 4), crc);
        return result;
    }

    private static bool TryDecodeBinarySnapshot(byte[] bytes, out ScoopCatalogSnapshot? snapshot)
    {
        snapshot = null;
        if (bytes.Length < MinimumHeaderAndFooterBytes)
        {
            return false;
        }

        if (!bytes.AsSpan(0, 4).SequenceEqual(MagicBytes))
        {
            return false;
        }

        var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4, 4));
        var payloadSpan = bytes.AsSpan(0, bytes.Length - 4);
        if (ComputeCrc32(payloadSpan) != expectedCrc)
        {
            return false;
        }

        try
        {
            using var memory = new MemoryStream(bytes, 0, bytes.Length - 4, writable: false);
            using var reader = new BinaryReader(memory, Encoding.UTF8);

            memory.Position += 4; // Magic already verified.
            var version = reader.ReadUInt16();
            if (version != FormatVersion)
            {
                return false;
            }

            var builtAtTicks = reader.ReadInt64();
            if (builtAtTicks < DateTimeOffset.MinValue.UtcTicks || builtAtTicks > DateTimeOffset.MaxValue.UtcTicks)
            {
                return false;
            }

            var poolCount = reader.ReadInt32();
            if (poolCount < 0 || poolCount > MaxPoolEntryCount)
            {
                return false;
            }

            var pool = new List<string>(poolCount);
            for (var i = 0; i < poolCount; i++)
            {
                var byteLen = reader.ReadInt32();
                if (byteLen < 0 || byteLen > MaxPoolStringBytes || byteLen > memory.Length - memory.Position)
                {
                    return false;
                }

                var strBytes = reader.ReadBytes(byteLen);
                pool.Add(Encoding.UTF8.GetString(strBytes));
            }

            if (!TryReadBucketsTable(reader, pool, out var buckets))
            {
                return false;
            }

            if (!TryReadEntriesTable(reader, pool, out var entries))
            {
                return false;
            }

            snapshot = new ScoopCatalogSnapshot(
                new DateTimeOffset(builtAtTicks, TimeSpan.Zero),
                buckets,
                entries,
                WasRebuiltFromCorruption: false);
            return true;
        }
        catch (Exception ex) when (ex is EndOfStreamException or ArgumentException or DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryReadBucketsTable(
        BinaryReader reader,
        List<string> pool,
        out List<ScoopBucketInfo> buckets)
    {
        buckets = [];
        var count = reader.ReadInt32();
        if (count < 0 || count > MaxTableEntryCount)
        {
            return false;
        }

        buckets = new List<ScoopBucketInfo>(count);
        for (var i = 0; i < count; i++)
        {
            if (!TryGetNonNullString(pool, reader.ReadInt32(), out var name) ||
                !TryGetNonNullString(pool, reader.ReadInt32(), out var rootDir) ||
                !TryGetNonNullString(pool, reader.ReadInt32(), out var manifestDir) ||
                !TryGetNullableString(pool, reader.ReadInt32(), out var originUrl) ||
                !TryGetNonNullString(pool, reader.ReadInt32(), out var fingerprint))
            {
                return false;
            }

            var manifestCount = reader.ReadInt32();
            var lastModifiedTicks = reader.ReadInt64();
            var isGit = reader.ReadBoolean();
            if (lastModifiedTicks < DateTimeOffset.MinValue.UtcTicks ||
                lastModifiedTicks > DateTimeOffset.MaxValue.UtcTicks)
            {
                return false;
            }

            buckets.Add(new ScoopBucketInfo(
                name,
                rootDir,
                manifestDir,
                originUrl,
                fingerprint,
                manifestCount,
                new DateTimeOffset(lastModifiedTicks, TimeSpan.Zero),
                isGit));
        }

        return true;
    }

    private static bool TryReadEntriesTable(
        BinaryReader reader,
        List<string> pool,
        out List<ScoopCatalogEntry> entries)
    {
        entries = [];
        var count = reader.ReadInt32();
        if (count < 0 || count > MaxTableEntryCount)
        {
            return false;
        }

        entries = new List<ScoopCatalogEntry>(count);
        for (var i = 0; i < count; i++)
        {
            if (!TryGetNonNullString(pool, reader.ReadInt32(), out var bucketName) ||
                !TryGetNonNullString(pool, reader.ReadInt32(), out var packageName) ||
                !TryGetNonNullString(pool, reader.ReadInt32(), out var version) ||
                !TryGetNonNullString(pool, reader.ReadInt32(), out var description) ||
                !TryGetNonNullString(pool, reader.ReadInt32(), out var homepage) ||
                !TryGetNonNullString(pool, reader.ReadInt32(), out var license) ||
                !TryGetNonNullString(pool, reader.ReadInt32(), out var architecture))
            {
                return false;
            }

            var hasShortcuts = reader.ReadBoolean();
            entries.Add(new ScoopCatalogEntry(
                bucketName,
                packageName,
                version,
                description,
                homepage,
                license,
                architecture,
                hasShortcuts));
        }

        return true;
    }

    private static bool TryGetNonNullString(List<string> pool, int index, out string value)
    {
        if (index >= 0 && index < pool.Count)
        {
            value = pool[index];
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetNullableString(List<string> pool, int index, out string? value)
    {
        if (index == -1)
        {
            value = null;
            return true;
        }

        if (index >= 0 && index < pool.Count)
        {
            value = pool[index];
            return true;
        }

        value = null;
        return false;
    }

    private static void DeleteCorruptIndexBestEffort(string indexPath)
    {
        try
        {
            if (File.Exists(indexPath))
            {
                File.Delete(indexPath);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of corrupt index file before rebuild.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of corrupt index file before rebuild.
        }
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var c = i;
            for (var bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }
}
