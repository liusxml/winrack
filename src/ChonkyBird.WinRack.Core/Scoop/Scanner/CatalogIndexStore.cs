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
    /// Reports corruption via <paramref name="wasCorrupted"/> without deleting the file, allowing the next rebuild to replace it atomically.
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

        if (cached is not null &&
            !forceRebuild &&
            !wasRebuiltFromCorruption &&
            BucketsMatchCache(liveBuckets, cached.Buckets))
        {
            return new ScoopCatalogSnapshot(
                cached.BuiltAtUtc,
                [.. liveBuckets],
                cached.Entries,
                cached.WasRebuiltFromCorruption);
        }

        var cachedBucketsByName = BuildCachedBucketLookup(cached);
        var entriesByBucket = GroupEntriesByBucket(cached);

        var updatedEntries = new List<ScoopCatalogEntry>();
        var bucketsForPersistence = new List<ScoopBucketInfo>(liveBuckets.Count);
        foreach (var bucket in liveBuckets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!forceRebuild &&
                cachedBucketsByName.TryGetValue(bucket.Name, out var cachedBucket) &&
                BucketsReferToSameDirectory(bucket, cachedBucket) &&
                string.Equals(cachedBucket.Fingerprint, bucket.Fingerprint, StringComparison.Ordinal) &&
                entriesByBucket.TryGetValue(bucket.Name, out var cachedBucketEntries))
            {
                updatedEntries.AddRange(cachedBucketEntries);
                bucketsForPersistence.Add(bucket);
                continue;
            }

            var (parsedEntries, hadTransientError) = ParseBucketManifests(bucket, cancellationToken);
            updatedEntries.AddRange(parsedEntries);

            // Re-verify bucket fingerprint after scanning so mid-scan edits are not cached under stale state.
            var postScanBucket = hadTransientError ? null : BucketFingerprintResolver.Resolve(bucket.RootDirectory);
            var fingerprintConfirmed = !hadTransientError &&
                                       postScanBucket is not null &&
                                       string.Equals(postScanBucket.Fingerprint, bucket.Fingerprint, StringComparison.Ordinal);
            bucketsForPersistence.Add(fingerprintConfirmed ? bucket : bucket with { Fingerprint = string.Empty });
        }

        var builtAt = _timeProvider.GetUtcNow();
        var liveSnapshot = new ScoopCatalogSnapshot(
            builtAt,
            [.. liveBuckets],
            updatedEntries,
            wasRebuiltFromCorruption);

        var snapshotToPersist = new ScoopCatalogSnapshot(
            builtAt,
            bucketsForPersistence,
            updatedEntries,
            WasRebuiltFromCorruption: false);

        if (LocalPathGuard.IsSafeLocalPath(_pathProvider.CatalogIndexFilePath) &&
            TryEncodeBinarySnapshot(snapshotToPersist, out var binaryPayload))
        {
            try
            {
                await _atomicFileWriter.WriteAllBytesAsync(_pathProvider.CatalogIndexFilePath, binaryPayload, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Best-effort index persistence; return valid in-memory snapshot when cache location is read-only.
            }
        }

        return liveSnapshot;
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

        var cachedMap = new Dictionary<string, ScoopBucketInfo>(cachedBuckets.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var bucket in cachedBuckets)
        {
            cachedMap[bucket.Name] = bucket;
        }

        foreach (var live in liveBuckets)
        {
            if (!cachedMap.TryGetValue(live.Name, out var cached) ||
                !BucketsReferToSameDirectory(live, cached) ||
                !string.Equals(cached.Fingerprint, live.Fingerprint, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool BucketsReferToSameDirectory(ScoopBucketInfo live, ScoopBucketInfo cached)
        => NormalizeComparisonPath(live.RootDirectory).Equals(NormalizeComparisonPath(cached.RootDirectory), StringComparison.OrdinalIgnoreCase) &&
           NormalizeComparisonPath(live.ManifestDirectory).Equals(NormalizeComparisonPath(cached.ManifestDirectory), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeComparisonPath(string path)
        => LocalPathGuard.TryNormalizeLocalPath(path, out var safe)
            ? safe.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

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

    private static Dictionary<string, ScoopBucketInfo> BuildCachedBucketLookup(ScoopCatalogSnapshot? cached)
    {
        var map = new Dictionary<string, ScoopBucketInfo>(StringComparer.OrdinalIgnoreCase);
        if (cached is null)
        {
            return map;
        }

        foreach (var bucket in cached.Buckets)
        {
            map[bucket.Name] = bucket;
        }

        return map;
    }

    private static (List<ScoopCatalogEntry> Entries, bool HadTransientError) ParseBucketManifests(
        ScoopBucketInfo bucket,
        CancellationToken cancellationToken)
    {
        var entries = new List<ScoopCatalogEntry>();
        if (!LocalPathGuard.IsSafeLocalPath(bucket.ManifestDirectory) || !Directory.Exists(bucket.ManifestDirectory))
        {
            return (entries, HadTransientError: false);
        }

        var hadTransientError = false;
        try
        {
            foreach (var manifestFile in Directory.EnumerateFiles(bucket.ManifestDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var (entry, transientFileError) = TryParseSingleManifestEntry(bucket.Name, manifestFile);
                if (transientFileError)
                {
                    hadTransientError = true;
                }

                if (entry is not null)
                {
                    entries.Add(entry);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (entries, HadTransientError: true);
        }

        return (entries, hadTransientError);
    }

    private static (ScoopCatalogEntry? Entry, bool HadTransientError) TryParseSingleManifestEntry(string bucketName, string manifestFile)
    {
        if (!LocalPathGuard.IsSafeLocalPath(manifestFile))
        {
            return (null, false);
        }

        try
        {
            if (!AtomicFileWriter.TryReadBoundedBytesShared(manifestFile, MaxManifestFileBytes, out var bytes))
            {
                return (null, false);
            }

            using var doc = JsonDocument.Parse(AtomicFileWriter.StripUtf8Bom(bytes), LenientJsonOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, false);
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

            return (new ScoopCatalogEntry(
                bucketName,
                packageName,
                version,
                description,
                homepage,
                license,
                archSummary,
                hasTopShortcuts || hasArchShortcuts), false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, true);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            return (null, false);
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

    private static bool TryEncodeBinarySnapshot(ScoopCatalogSnapshot snapshot, out byte[] payload)
    {
        payload = [];
        if (snapshot.Buckets.Count > MaxTableEntryCount || snapshot.Entries.Count > MaxTableEntryCount)
        {
            return false;
        }

        var pool = new List<string>();
        var poolMap = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var bucket in snapshot.Buckets)
        {
            InternString(pool, poolMap, bucket.Name);
            InternString(pool, poolMap, bucket.RootDirectory);
            InternString(pool, poolMap, bucket.ManifestDirectory);
            InternString(pool, poolMap, bucket.OriginUrl);
            InternString(pool, poolMap, bucket.Fingerprint);
        }

        foreach (var entry in snapshot.Entries)
        {
            InternString(pool, poolMap, entry.BucketName);
            InternString(pool, poolMap, entry.PackageName);
            InternString(pool, poolMap, entry.Version);
            InternString(pool, poolMap, entry.Description);
            InternString(pool, poolMap, entry.Homepage);
            InternString(pool, poolMap, entry.License);
            InternString(pool, poolMap, entry.Architecture);
        }

        if (pool.Count > MaxPoolEntryCount)
        {
            return false;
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
                var utf8ByteCount = Encoding.UTF8.GetByteCount(str);
                if (utf8ByteCount > MaxPoolStringBytes)
                {
                    return false;
                }

                var utf8 = Encoding.UTF8.GetBytes(str);
                writer.Write(utf8.Length);
                writer.Write(utf8);
                if (memory.Length > MaxIndexFileBytes - 4)
                {
                    return false;
                }
            }

            writer.Write(snapshot.Buckets.Count);
            foreach (var bucket in snapshot.Buckets)
            {
                writer.Write(InternString(pool, poolMap, bucket.Name));
                writer.Write(InternString(pool, poolMap, bucket.RootDirectory));
                writer.Write(InternString(pool, poolMap, bucket.ManifestDirectory));
                writer.Write(InternString(pool, poolMap, bucket.OriginUrl));
                writer.Write(InternString(pool, poolMap, bucket.Fingerprint));
                writer.Write(bucket.ManifestCount);
                writer.Write(bucket.LastModifiedUtc.UtcTicks);
                writer.Write(bucket.IsGitRepository);
            }

            writer.Write(snapshot.Entries.Count);
            foreach (var entry in snapshot.Entries)
            {
                writer.Write(InternString(pool, poolMap, entry.BucketName));
                writer.Write(InternString(pool, poolMap, entry.PackageName));
                writer.Write(InternString(pool, poolMap, entry.Version));
                writer.Write(InternString(pool, poolMap, entry.Description));
                writer.Write(InternString(pool, poolMap, entry.Homepage));
                writer.Write(InternString(pool, poolMap, entry.License));
                writer.Write(InternString(pool, poolMap, entry.Architecture));
                writer.Write(entry.HasShortcuts);
            }

            if (memory.Length > MaxIndexFileBytes - 4)
            {
                return false;
            }
        }

        var payloadWithoutCrc = memory.ToArray();
        var crc = ComputeCrc32(payloadWithoutCrc);
        var result = new byte[payloadWithoutCrc.Length + 4];
        payloadWithoutCrc.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(payloadWithoutCrc.Length, 4), crc);
        payload = result;
        return true;
    }

    private static int InternString(List<string> pool, Dictionary<string, int> poolMap, string? value)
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

        var decodedBuckets = new List<ScoopBucketInfo>(count);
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

            decodedBuckets.Add(new ScoopBucketInfo(
                name,
                rootDir,
                manifestDir,
                originUrl,
                fingerprint,
                manifestCount,
                new DateTimeOffset(lastModifiedTicks, TimeSpan.Zero),
                isGit));
        }

        buckets = decodedBuckets;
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

        var decodedEntries = new List<ScoopCatalogEntry>(count);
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
            decodedEntries.Add(new ScoopCatalogEntry(
                bucketName,
                packageName,
                version,
                description,
                homepage,
                license,
                architecture,
                hasShortcuts));
        }

        entries = decodedEntries;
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
