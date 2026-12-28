using NImpeller;
using WowUI.Rendering.Abstractions;

namespace WowUI.Rendering.Impeller;

/// <summary>
/// Raster-thread-owned O(1) LRU GPU texture cache uploading premultiplied RGBA8888 <see cref="DecodedImage"/> payloads
/// into native <see cref="ImpellerTexture"/> instances under a configurable byte budget.
/// Mirrors the exact same LRU eviction and byte-accounting behavior in headless mode (when <see cref="ImpellerContext"/> is null).
/// </summary>
internal sealed class ImpellerTextureCache(long maxBytes = ImpellerTextureCache.DefaultMaxBytes) : IDisposable
{
    public const long DefaultMaxBytes = 64L * 1024 * 1024; // 64 MiB

    private sealed class Entry
    {
        public ImageKey Key;
        public long ContentId;
        public uint Version;
        public int Width;
        public int Height;
        public long ByteSize;
        public ImpellerTexture? Texture;
        public Entry? Prev;
        public Entry? Next;
    }

    private readonly Dictionary<ImageKey, Entry> _map = new();
    private Entry? _head; // Most recently used
    private Entry? _tail; // Least recently used

    public int Count => _map.Count;
    public long CurrentBytes { get; private set; }
    public long MaxBytes { get; private set; } = Math.Max(0L, maxBytes);
    public long Hits { get; private set; }
    public long Misses { get; private set; }
    public long Evictions { get; private set; }
    public long Uploads { get; private set; }

    /// <summary>Updates the byte budget and immediately evicts least-recently-used textures until within budget.</summary>
    public void SetMaxBytes(long maxBytes)
    {
        MaxBytes = Math.Max(0L, maxBytes);
        EvictToFit(0L);
    }

    /// <summary>
    /// Looks up a cached texture for <paramref name="key"/> + <paramref name="version"/>, or uploads <paramref name="image"/>
    /// into <paramref name="context"/> (when non-null), evicting LRU entries as needed to stay within <see cref="MaxBytes"/>.
    /// If the image itself exceeds <see cref="MaxBytes"/>, returns a transient texture with <paramref name="isTransient"/> set
    /// so the caller disposes it immediately after recording the draw command.
    /// </summary>
    public ImpellerTexture? GetOrUpload(
        ImpellerContext? context,
        ImageKey key,
        uint version,
        DecodedImage image,
        out bool isTransient,
        ImageSourceRegistry? cpuRegistry = null)
    {
        isTransient = false;

        if (!key.IsNone && _map.TryGetValue(key, out var existing))
        {
            if (existing.ContentId == image.ContentId
                && existing.Version == version
                && existing.Width == image.Width
                && existing.Height == image.Height
                && (context is null || existing.Texture is not null))
            {
                Hits++;
                MoveToHead(existing);
                if (context is not null
                    && existing.Texture is not null
                    && cpuRegistry is { EvictCpuPixelsAfterGpuUpload: true })
                {
                    cpuRegistry.EvictIfUnchanged(key, image.ContentId);
                }
                return existing.Texture;
            }

            // Content replaced (including Unregister->Re-register or Clear->Register under the same key)
            // or transitioned from headless to native GPU: drop stale entry before re-uploading.
            RemoveEntry(existing, countAsEviction: false);
        }

        Misses++;
        var byteSize = image.ByteSize;

        // If a single texture exceeds the configured cache budget, upload an uncached transient texture
        // WITHOUT wiping existing healthy LRU entries (or evict if budget is explicitly 0).
        if (MaxBytes == 0L || byteSize > MaxBytes)
        {
            if (MaxBytes == 0L)
            {
                EvictToFit(0L);
            }
            if (context is null)
            {
                return null;
            }

            var transient = UploadNativeTexture(context, image);
            if (transient is not null)
            {
                Uploads++;
                isTransient = true;
            }
            return transient;
        }

        if (!key.IsNone)
        {
            EvictToFit(byteSize);
        }

        ImpellerTexture? nativeTex = null;
        if (context is not null)
        {
            nativeTex = UploadNativeTexture(context, image);
            if (nativeTex is null)
            {
                return null;
            }
        }

        Uploads++;
        var entry = new Entry
        {
            Key = key,
            ContentId = image.ContentId,
            Version = version,
            Width = image.Width,
            Height = image.Height,
            ByteSize = byteSize,
            Texture = nativeTex
        };

        if (!key.IsNone)
        {
            _map[key] = entry;
            InsertAtHead(entry);
            CurrentBytes += byteSize;
            if (nativeTex is not null && cpuRegistry is { EvictCpuPixelsAfterGpuUpload: true })
            {
                cpuRegistry.EvictIfUnchanged(key, image.ContentId);
            }
        }
        else if (nativeTex is not null)
        {
            isTransient = true;
        }

        return nativeTex;
    }

    /// <summary>
    /// Looks up an already-uploaded GPU texture by <paramref name="key"/> without requiring CPU pixel payload
    /// (used when a key was evicted from the CPU <see cref="ImageSourceRegistry"/> while still resident on GPU).
    /// </summary>
    public bool TryGetResident(ImageKey key, out ImpellerTexture? texture, out int width, out int height)
    {
        if (!key.IsNone
            && _map.TryGetValue(key, out var existing)
            && existing.Texture is not null
            && existing.Width > 0
            && existing.Height > 0)
        {
            Hits++;
            MoveToHead(existing);
            texture = existing.Texture;
            width = existing.Width;
            height = existing.Height;
            return true;
        }

        texture = null;
        width = 0;
        height = 0;
        return false;
    }

    /// <summary>Returns true if <paramref name="key"/> currently resides in the texture cache without touching LRU order.</summary>
    public bool ContainsKey(ImageKey key) => !key.IsNone && _map.ContainsKey(key);

    /// <summary>Explicitly removes a single key from the cache and disposes its native texture.</summary>
    public bool Remove(ImageKey key)
    {
        if (key.IsNone || !_map.TryGetValue(key, out var entry)) return false;
        RemoveEntry(entry, countAsEviction: false);
        return true;
    }

    /// <summary>Disposes all native <see cref="ImpellerTexture"/> handles and resets occupancy (must run before disposing <see cref="ImpellerContext"/>).</summary>
    public void Clear()
    {
        var cur = _head;
        while (cur is not null)
        {
            cur.Texture?.Dispose();
            cur.Texture = null;
            var next = cur.Next;
            cur.Prev = null;
            cur.Next = null;
            cur = next;
        }

        _map.Clear();
        _head = null;
        _tail = null;
        CurrentBytes = 0L;
    }

    public void Dispose() => Clear();

    private void EvictToFit(long incomingBytes)
    {
        while (_tail is not null && (CurrentBytes + incomingBytes > MaxBytes))
        {
            RemoveEntry(_tail, countAsEviction: true);
        }
    }

    private void RemoveEntry(Entry entry, bool countAsEviction)
    {
        Unlink(entry);
        _map.Remove(entry.Key);
        CurrentBytes = Math.Max(0L, CurrentBytes - entry.ByteSize);
        entry.Texture?.Dispose();
        entry.Texture = null;
        if (countAsEviction)
        {
            Evictions++;
        }
    }

    private void InsertAtHead(Entry entry)
    {
        entry.Prev = null;
        entry.Next = _head;
        if (_head is not null)
        {
            _head.Prev = entry;
        }
        else
        {
            _tail = entry;
        }
        _head = entry;
    }

    private void MoveToHead(Entry entry)
    {
        if (ReferenceEquals(_head, entry)) return;
        Unlink(entry);
        InsertAtHead(entry);
    }

    private void Unlink(Entry entry)
    {
        if (entry.Prev is not null)
        {
            entry.Prev.Next = entry.Next;
        }
        else if (ReferenceEquals(_head, entry))
        {
            _head = entry.Next;
        }

        if (entry.Next is not null)
        {
            entry.Next.Prev = entry.Prev;
        }
        else if (ReferenceEquals(_tail, entry))
        {
            _tail = entry.Prev;
        }

        entry.Prev = null;
        entry.Next = null;
    }

    private static ImpellerTexture? UploadNativeTexture(ImpellerContext context, DecodedImage image)
    {
        var premul = image.IsPremultiplied ? image : image.ToPremultiplied();
        var descriptor = new ImpellerTextureDescriptor
        {
            Pixel_format = ImpellerPixelFormat.kImpellerPixelFormatRGBA8888,
            Size = new ImpellerISize(premul.Width, premul.Height),
            Mip_count = 1u
        };

        // Impeller copies RGBA8888 bytes synchronously when on_release is null, so disposing ImpellerUnmanagedMemory
        // immediately after TextureCreateWithContentsNew prevents native memory leaks with zero use-after-free.
        using var unmanaged = new ImpellerUnmanagedMemory(premul.PixelSpan);
        return context.TextureCreateWithContentsNew(descriptor, unmanaged);
    }
}
