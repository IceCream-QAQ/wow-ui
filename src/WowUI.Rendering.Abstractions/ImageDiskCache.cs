using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace WowUI.Rendering.Abstractions;

/// <summary>
/// Zero-reflection, thread-safe, Native-AOT-friendly persistent L2 disk cache for encoded remote HTTP/HTTPS image payloads
/// (PNG, JPEG, WebP, BMP, GIF, QOI). Stores raw encoded bytes under deterministic <c>&lt;sha256&gt;.img</c> filenames using
/// same-directory unique temporary files and atomic <see cref="File.Move(string, string, bool)"/> replacement, bounded by an
/// O(1) in-memory + on-disk LRU byte budget (default <c>128 MiB</c>).
/// </summary>
public sealed class ImageDiskCache
{
    /// <summary>Default persistent disk cache byte budget (128 MiB).</summary>
    public const long DefaultMaxBytes = 128L * 1024L * 1024L;

    private const string ImageExtension = ".img";
    private const string TempExtension = ".tmp";
    private static long s_tempSequence;

    private sealed class EntryNode
    {
        public string HashHex = string.Empty;
        public string FilePath = string.Empty;
        public long ByteLength;
        public long LastAccessUtcTicks;
        public EntryNode? Prev;
        public EntryNode? Next;
    }

    private readonly struct HydratedDiskEntry(string hashHex, string filePath, long byteLength, long lastWriteUtcTicks)
    {
        public readonly string HashHex = hashHex;
        public readonly string FilePath = filePath;
        public readonly long ByteLength = byteLength;
        public readonly long LastWriteUtcTicks = lastWriteUtcTicks;
    }

    private readonly struct HydratedDiskEntryComparer : IComparer<HydratedDiskEntry>
    {
        public int Compare(HydratedDiskEntry x, HydratedDiskEntry y)
        {
            var cmp = x.LastWriteUtcTicks.CompareTo(y.LastWriteUtcTicks);
            return cmp != 0 ? cmp : string.CompareOrdinal(x.HashHex, y.HashHex);
        }
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<string, EntryNode> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private EntryNode? _head; // Most recently used
    private EntryNode? _tail; // Least recently used
    private long _maxBytes;
    private long _totalCachedBytes;
    private long _evictCount;
    private long _lastMonotonicUtcTicks;

    /// <summary>
    /// Creates a persistent L2 image disk cache rooted at <paramref name="directoryPath"/> with the specified
    /// <paramref name="maxBytes"/> capacity budget. Hydrates any existing <c>*.img</c> entries on disk in LRU order.
    /// </summary>
    public ImageDiskCache(
        string directoryPath,
        long maxBytes = DefaultMaxBytes,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        DirectoryPath = Path.GetFullPath(directoryPath);
        _maxBytes = maxBytes;
        _timeProvider = timeProvider ?? TimeProvider.System;
        HydrateExistingDirectoryIfPresent();
    }

    /// <summary>Absolute directory path holding cached <c>&lt;sha256&gt;.img</c> files.</summary>
    public string DirectoryPath { get; }

    /// <summary>Maximum allowed disk cache occupancy in bytes before LRU eviction runs.</summary>
    public long MaxBytes
    {
        get { lock (_sync) { return _maxBytes; } }
    }

    /// <summary>Current total bytes across all cached <c>*.img</c> files tracked by this cache.</summary>
    public long TotalCachedBytes
    {
        get { lock (_sync) { return _totalCachedBytes; } }
    }

    /// <summary>Cumulative number of cached files evicted to enforce <see cref="MaxBytes"/>.</summary>
    public long EvictCount
    {
        get { lock (_sync) { return _evictCount; } }
    }

    /// <summary>Current number of cached image entries.</summary>
    public int Count
    {
        get { lock (_sync) { return _entries.Count; } }
    }

    /// <summary>Updates <see cref="MaxBytes"/> and immediately evicts least-recently-used files until occupancy fits.</summary>
    public void SetMaxBytes(long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        lock (_sync)
        {
            _maxBytes = maxBytes;
            EvictToFitLocked();
        }
    }

    /// <summary>Computes the 64-character lowercase SHA-256 hex digest for <paramref name="key"/> with zero reflection.</summary>
    public static string ComputeHashHex(ReadOnlySpan<char> key)
    {
        if (key.IsEmpty)
        {
            throw new ArgumentException("Cache key cannot be empty.", nameof(key));
        }

        Span<byte> hash = stackalloc byte[32];
        var maxUtf8Bytes = Encoding.UTF8.GetMaxByteCount(key.Length);
        if (maxUtf8Bytes <= 512)
        {
            Span<byte> utf8 = stackalloc byte[maxUtf8Bytes];
            var written = Encoding.UTF8.GetBytes(key, utf8);
            SHA256.HashData(utf8[..written], hash);
        }
        else
        {
            var rented = ArrayPool<byte>.Shared.Rent(maxUtf8Bytes);
            try
            {
                var written = Encoding.UTF8.GetBytes(key, rented);
                SHA256.HashData(rented.AsSpan(0, written), hash);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        return Convert.ToHexStringLower(hash);
    }

    /// <summary>Computes the deterministic <c>&lt;sha256&gt;.img</c> cache filename for <paramref name="key"/>.</summary>
    public static string ComputeFileName(ReadOnlySpan<char> key)
        => string.Concat(ComputeHashHex(key), ImageExtension);

    /// <summary>Returns the full <c>&lt;sha256&gt;.img</c> file path inside <see cref="DirectoryPath"/> for <paramref name="key"/>.</summary>
    public string GetCachedFilePath(string key)
    {
        var normalized = NormalizeKey(key);
        return Path.Combine(DirectoryPath, ComputeFileName(normalized));
    }

    /// <summary>Returns the full <c>&lt;sha256&gt;.img</c> file path inside <see cref="DirectoryPath"/> for <paramref name="uri"/>.</summary>
    public string GetCachedFilePath(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return Path.Combine(DirectoryPath, ComputeFileName(NormalizeUriKey(uri)));
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="key"/> is currently tracked and present on disk.</summary>
    public bool Contains(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var hashHex = ComputeHashHex(NormalizeKey(key));
        return ContainsHash(hashHex);
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="uri"/> is currently tracked and present on disk.</summary>
    public bool Contains(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var hashHex = ComputeHashHex(NormalizeUriKey(uri));
        return ContainsHash(hashHex);
    }

    /// <summary>
    /// Attempts to read cached encoded image bytes for <paramref name="key"/>, promoting the entry to most-recently-used.
    /// </summary>
    public bool TryRead(string key, [NotNullWhen(true)] out byte[]? encodedBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var hashHex = ComputeHashHex(NormalizeKey(key));
        return TryReadByHash(hashHex, out encodedBytes);
    }

    /// <summary>
    /// Attempts to read cached encoded image bytes for <paramref name="uri"/>, promoting the entry to most-recently-used.
    /// </summary>
    public bool TryRead(Uri uri, [NotNullWhen(true)] out byte[]? encodedBytes)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var hashHex = ComputeHashHex(NormalizeUriKey(uri));
        return TryReadByHash(hashHex, out encodedBytes);
    }

    /// <summary>
    /// Atomically writes <paramref name="encodedBytes"/> to <c>&lt;sha256&gt;.img</c> via a same-directory unique temporary
    /// file and <see cref="File.Move(string, string, bool)"/>, updates LRU recency, and trims older files exceeding <see cref="MaxBytes"/>.
    /// </summary>
    public void Write(string key, ReadOnlySpan<byte> encodedBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var hashHex = ComputeHashHex(NormalizeKey(key));
        WriteByHash(hashHex, encodedBytes);
    }

    /// <summary>
    /// Atomically writes <paramref name="encodedBytes"/> for <paramref name="uri"/> to <c>&lt;sha256&gt;.img</c> via a
    /// same-directory unique temporary file and <see cref="File.Move(string, string, bool)"/>, updates LRU recency,
    /// and trims older files exceeding <see cref="MaxBytes"/>.
    /// </summary>
    public void Write(Uri uri, ReadOnlySpan<byte> encodedBytes)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var hashHex = ComputeHashHex(NormalizeUriKey(uri));
        WriteByHash(hashHex, encodedBytes);
    }

    /// <summary>Removes a single entry for <paramref name="key"/> from both memory and disk if present.</summary>
    public bool Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        return RemoveByHash(ComputeHashHex(NormalizeKey(key)));
    }

    /// <summary>Removes a single entry for <paramref name="uri"/> from both memory and disk if present.</summary>
    public bool Remove(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return RemoveByHash(ComputeHashHex(NormalizeUriKey(uri)));
    }

    /// <summary>Deletes all cached <c>*.img</c> and temporary files in <see cref="DirectoryPath"/> and resets occupancy to zero.</summary>
    public void Clear()
    {
        lock (_sync)
        {
            var cur = _head;
            while (cur is not null)
            {
                var next = cur.Next;
                cur.Prev = null;
                cur.Next = null;
                TryDeleteFileQuietly(cur.FilePath);
                cur = next;
            }

            _entries.Clear();
            _head = null;
            _tail = null;
            _totalCachedBytes = 0L;

            if (Directory.Exists(DirectoryPath))
            {
                try
                {
                    var dir = new DirectoryInfo(DirectoryPath);
                    foreach (var file in dir.EnumerateFiles())
                    {
                        var ext = file.Extension;
                        if (string.Equals(ext, ImageExtension, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(ext, TempExtension, StringComparison.OrdinalIgnoreCase))
                        {
                            TryDeleteFileQuietly(file.FullName);
                        }
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private bool ContainsHash(string hashHex)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(hashHex, out var node))
            {
                return false;
            }

            if (File.Exists(node.FilePath))
            {
                return true;
            }

            RemoveNodeLocked(node, deleteFile: false);
            return false;
        }
    }

    private bool TryReadByHash(string hashHex, [NotNullWhen(true)] out byte[]? encodedBytes)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(hashHex, out var node))
            {
                var candidatePath = Path.Combine(DirectoryPath, string.Concat(hashHex, ImageExtension));
                if (!File.Exists(candidatePath))
                {
                    encodedBytes = null;
                    return false;
                }

                // File appeared externally or from another process sharing DirectoryPath.
                if (!TryReadFileBytes(candidatePath, out encodedBytes) || encodedBytes.Length == 0)
                {
                    encodedBytes = null;
                    return false;
                }

                if (encodedBytes.LongLength > _maxBytes)
                {
                    TryDeleteFileQuietly(candidatePath);
                    encodedBytes = null;
                    return false;
                }

                var hydratedTicks = NextMonotonicUtcTicksLocked();
                node = new EntryNode
                {
                    HashHex = hashHex,
                    FilePath = candidatePath,
                    ByteLength = encodedBytes.LongLength,
                    LastAccessUtcTicks = hydratedTicks
                };
                _entries[hashHex] = node;
                InsertAtHeadLocked(node);
                _totalCachedBytes += node.ByteLength;
                StampFileLastWriteTimeQuietly(candidatePath, hydratedTicks);
                EvictToFitLocked(protectedNode: node);
                return true;
            }

            if (!TryReadFileBytes(node.FilePath, out var data) || data.Length == 0)
            {
                RemoveNodeLocked(node, deleteFile: false);
                encodedBytes = null;
                return false;
            }

            if (data.LongLength != node.ByteLength)
            {
                _totalCachedBytes = Math.Max(0L, _totalCachedBytes - node.ByteLength) + data.LongLength;
                node.ByteLength = data.LongLength;
            }

            var accessTicks = NextMonotonicUtcTicksLocked();
            node.LastAccessUtcTicks = accessTicks;
            MoveToHeadLocked(node);
            StampFileLastWriteTimeQuietly(node.FilePath, accessTicks);
            encodedBytes = data;
            return true;
        }
    }

    private void WriteByHash(string hashHex, ReadOnlySpan<byte> encodedBytes)
    {
        if (encodedBytes.IsEmpty)
        {
            return;
        }

        lock (_sync)
        {
            if (encodedBytes.Length > _maxBytes)
            {
                // Single payload exceeds entire cache budget; skip caching rather than thrashing existing entries.
                return;
            }
        }

        Directory.CreateDirectory(DirectoryPath);

        var seq = Interlocked.Increment(ref s_tempSequence);
        var tempFileName = $"{hashHex}.{Environment.ProcessId:x8}.{seq:x8}{TempExtension}";
        var tempPath = Path.Combine(DirectoryPath, tempFileName);
        var finalPath = Path.Combine(DirectoryPath, string.Concat(hashHex, ImageExtension));
        var byteLength = (long)encodedBytes.Length;
        var moved = false;

        try
        {
            using (var fs = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: Math.Min(65536, Math.Max(4096, encodedBytes.Length)),
                FileOptions.None))
            {
                fs.Write(encodedBytes);
                fs.Flush();
            }

            lock (_sync)
            {
                if (byteLength > _maxBytes)
                {
                    return;
                }

                File.Move(tempPath, finalPath, overwrite: true);
                moved = true;

                var ticks = NextMonotonicUtcTicksLocked();
                StampFileLastWriteTimeQuietly(finalPath, ticks);

                if (_entries.TryGetValue(hashHex, out var existing))
                {
                    _totalCachedBytes = Math.Max(0L, _totalCachedBytes - existing.ByteLength) + byteLength;
                    existing.FilePath = finalPath;
                    existing.ByteLength = byteLength;
                    existing.LastAccessUtcTicks = ticks;
                    MoveToHeadLocked(existing);
                    EvictToFitLocked(protectedNode: existing);
                }
                else
                {
                    var node = new EntryNode
                    {
                        HashHex = hashHex,
                        FilePath = finalPath,
                        ByteLength = byteLength,
                        LastAccessUtcTicks = ticks
                    };
                    _entries[hashHex] = node;
                    InsertAtHeadLocked(node);
                    _totalCachedBytes += byteLength;
                    EvictToFitLocked(protectedNode: node);
                }
            }
        }
        finally
        {
            if (!moved)
            {
                TryDeleteFileQuietly(tempPath);
            }
        }
    }

    private bool RemoveByHash(string hashHex)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(hashHex, out var node))
            {
                return false;
            }

            RemoveNodeLocked(node, deleteFile: true);
            return true;
        }
    }

    private void HydrateExistingDirectoryIfPresent()
    {
        if (!Directory.Exists(DirectoryPath))
        {
            return;
        }

        List<HydratedDiskEntry>? discovered = null;
        try
        {
            var dir = new DirectoryInfo(DirectoryPath);
            foreach (var file in dir.EnumerateFiles())
            {
                var ext = file.Extension;
                if (string.Equals(ext, TempExtension, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFileQuietly(file.FullName);
                    continue;
                }

                if (!string.Equals(ext, ImageExtension, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var stem = Path.GetFileNameWithoutExtension(file.Name);
                if (stem.Length == 0 || file.Length <= 0L)
                {
                    TryDeleteFileQuietly(file.FullName);
                    continue;
                }

                discovered ??= new List<HydratedDiskEntry>(16);
                discovered.Add(new HydratedDiskEntry(
                    stem.ToLowerInvariant(),
                    file.FullName,
                    file.Length,
                    file.LastWriteTimeUtc.Ticks));
            }
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        if (discovered is null || discovered.Count == 0)
        {
            return;
        }

        discovered.Sort(default(HydratedDiskEntryComparer));

        lock (_sync)
        {
            for (var i = 0; i < discovered.Count; i++)
            {
                var item = discovered[i];
                if (_entries.ContainsKey(item.HashHex))
                {
                    continue;
                }

                if (item.LastWriteUtcTicks > _lastMonotonicUtcTicks)
                {
                    _lastMonotonicUtcTicks = item.LastWriteUtcTicks;
                }

                var node = new EntryNode
                {
                    HashHex = item.HashHex,
                    FilePath = item.FilePath,
                    ByteLength = item.ByteLength,
                    LastAccessUtcTicks = item.LastWriteUtcTicks
                };
                _entries[item.HashHex] = node;
                InsertAtHeadLocked(node);
                _totalCachedBytes += item.ByteLength;
            }

            EvictToFitLocked();
        }
    }

    private void EvictToFitLocked(EntryNode? protectedNode = null)
    {
        while (_totalCachedBytes > _maxBytes && _tail is not null)
        {
            var victim = _tail;
            if (ReferenceEquals(victim, protectedNode))
            {
                victim = victim.Prev;
                if (victim is null)
                {
                    break;
                }
            }

            RemoveNodeLocked(victim, deleteFile: true);
            _evictCount++;
        }
    }

    private void RemoveNodeLocked(EntryNode node, bool deleteFile)
    {
        UnlinkLocked(node);
        _entries.Remove(node.HashHex);
        _totalCachedBytes = Math.Max(0L, _totalCachedBytes - node.ByteLength);
        if (deleteFile)
        {
            TryDeleteFileQuietly(node.FilePath);
        }
    }

    private void InsertAtHeadLocked(EntryNode node)
    {
        node.Prev = null;
        node.Next = _head;
        if (_head is not null)
        {
            _head.Prev = node;
        }
        else
        {
            _tail = node;
        }
        _head = node;
    }

    private void MoveToHeadLocked(EntryNode node)
    {
        if (ReferenceEquals(_head, node))
        {
            return;
        }

        UnlinkLocked(node);
        InsertAtHeadLocked(node);
    }

    private void UnlinkLocked(EntryNode node)
    {
        if (node.Prev is not null)
        {
            node.Prev.Next = node.Next;
        }
        else if (ReferenceEquals(_head, node))
        {
            _head = node.Next;
        }

        if (node.Next is not null)
        {
            node.Next.Prev = node.Prev;
        }
        else if (ReferenceEquals(_tail, node))
        {
            _tail = node.Prev;
        }

        node.Prev = null;
        node.Next = null;
    }

    private long NextMonotonicUtcTicksLocked()
    {
        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        var next = nowTicks > _lastMonotonicUtcTicks ? nowTicks : _lastMonotonicUtcTicks + 1L;
        _lastMonotonicUtcTicks = next;
        return next;
    }

    private static string NormalizeKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var trimmed = key.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return uri.AbsoluteUri;
        }

        return trimmed;
    }

    private static string NormalizeUriKey(Uri uri)
        => uri.IsAbsoluteUri ? uri.AbsoluteUri : uri.OriginalString.Trim();

    private static bool TryReadFileBytes(string filePath, [NotNullWhen(true)] out byte[]? bytes)
    {
        try
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);

            var length = fs.Length;
            if (length <= 0L || length > Array.MaxLength)
            {
                bytes = null;
                return false;
            }

            var buffer = new byte[(int)length];
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = fs.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0)
                {
                    break;
                }
                offset += read;
            }

            if (offset != buffer.Length)
            {
                Array.Resize(ref buffer, offset);
            }

            bytes = buffer;
            return true;
        }
        catch (IOException)
        {
            bytes = null;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            bytes = null;
            return false;
        }
    }

    private static void StampFileLastWriteTimeQuietly(string filePath, long utcTicks)
    {
        try
        {
            File.SetLastWriteTimeUtc(filePath, new DateTime(utcTicks, DateTimeKind.Utc));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (ArgumentOutOfRangeException)
        {
        }
    }

    private static void TryDeleteFileQuietly(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
