using WowUI.Rendering.Abstractions;

namespace WowUI.Rendering.Gpu;

/// <summary>Cache key identifying a rasterized 8-bit coverage mask for a <see cref="WowUI.Style.VectorPath"/> at a specific physical pixel size and stroke configuration.</summary>
internal readonly record struct GpuVectorMaskKey(
    uint PathId,
    int PhysWidth,
    int PhysHeight,
    int MarginPx,
    int StrokeQuarterPx,
    byte FillRule,
    byte StrokeCap,
    byte StrokeJoin,
    byte IsStroke,
    int ViewBoxHash);

/// <summary>Normalized UV span of a 1D multi-stop gradient ramp packed inside the RGBA8 shelf atlas.</summary>
internal readonly record struct GpuGradientRampRegion(
    float U0,
    float U1,
    float V);

/// <summary>
/// Ultra-compact dynamic multi-shelf texture atlas managing an <c>R8</c> coverage plane (glyphs + vector masks)
/// and an <c>RGBA8</c> premultiplied color plane (color emoji + 1D multi-stop gradient ramps).
/// <para>
/// Lazily allocates buffers on first insertion (<c>1024x1024</c> = 1.0 MiB for R8, <c>512x256</c> = 512 KiB for RGBA8)
/// and grows only at frame boundaries (<see cref="BeginFrame"/>) up to <c>2048x2048</c> (R8) / <c>1024x1024</c> (RGBA8)
/// while rescaling cached UVs, guaranteeing UVs never shift mid-frame.
/// </para>
/// </summary>
internal sealed class GpuShelfAtlas : IGpuGlyphAtlasSink
{
    public const int InitialR8Width = 1024;
    public const int InitialR8Height = 1024;
    public const int MaxR8Width = 2048;
    public const int MaxR8Height = 2048;

    public const int InitialRgbaWidth = 512;
    public const int InitialRgbaHeight = 256;
    public const int MaxRgbaWidth = 1024;
    public const int MaxRgbaHeight = 1024;

    /// <summary>Maximum physical dimension for caching a compact vector path mask (markers, icons, hubs) inside the shared R8 shelf atlas.</summary>
    public const int MaxVectorMaskDimension = 160;

    /// <summary>Maximum area in physical pixels (<c>16 KiB</c> in 1-byte R8) for packing a single vector mask into the shared R8 shelf atlas.</summary>
    public const int MaxVectorMaskAreaPixels = 16 * 1024;

    /// <summary>Returns <see langword="true"/> when a tight-cropped vector mask fits compactly inside the shared R8 shelf atlas.</summary>
    public static bool CanPackVectorMaskInAtlas(int width, int height)
        => width > 0
            && height > 0
            && width <= MaxVectorMaskDimension
            && height <= MaxVectorMaskDimension
            && (long)width * height <= MaxVectorMaskAreaPixels;

    /// <summary>Number of interpolated color texels per 1D gradient ramp (+2 border texels = 256 px total width, fitting 2 ramps per 512 px row).</summary>
    private const int GradientRampSampleCount = 254;
    private const int GutterPixels = 1;
    private const int MaxShelfHeightSlack = 12;
    // VectorPath instances are immutable and dynamic canvases commonly replace them every frame, so isolate
    // vector masks onto dedicated shelves with both an entry cap and a height partition to keep glyph rows pure.
    private const int MaxVectorMaskAtlasHeightPercent = 60;
    private const int MaxVectorMaskEntries = 256;

    private struct ShelfRow
    {
        public int Y;
        public int Height;
        public int CursorX;
        public bool IsVectorShelf;
    }

    private readonly Dictionary<ulong, GpuAtlasRegion> _r8Glyphs = [with(256)];
    private readonly Dictionary<ulong, GpuAtlasRegion> _rgbaGlyphs = [with(32)];
    private readonly Dictionary<GpuVectorMaskKey, GpuAtlasRegion> _vectorMasks = [with(64)];
    private readonly Dictionary<ulong, GpuGradientRampRegion> _gradientRamps = [with(32)];

    private byte[] _r8Pixels = [];
    private ShelfRow[] _r8Shelves = new ShelfRow[64];
    private int _r8ShelfCount;
    private int _r8NextShelfY;
    private bool _r8HasDirty;
    private int _r8DirtyMinX;
    private int _r8DirtyMinY;
    private int _r8DirtyMaxX;
    private int _r8DirtyMaxY;
    private bool _r8OverflowedInFrame;

    private byte[] _rgbaPixels = [];
    private ShelfRow[] _rgbaShelves = new ShelfRow[32];
    private int _rgbaShelfCount;
    private int _rgbaNextShelfY;
    private bool _rgbaHasDirty;
    private int _rgbaDirtyMinX;
    private int _rgbaDirtyMinY;
    private int _rgbaDirtyMaxX;
    private int _rgbaDirtyMaxY;
    private bool _rgbaOverflowedInFrame;

    public int R8Width { get; private set; }
    public int R8Height { get; private set; }
    public uint R8Version { get; private set; }
    public uint R8LayoutEpoch { get; private set; } = 1u;
    public bool HasR8Data => _r8Pixels.Length > 0 && _r8NextShelfY > 0;
    public bool HasR8Dirty => _r8HasDirty && _r8DirtyMaxX > _r8DirtyMinX && _r8DirtyMaxY > _r8DirtyMinY;
    public ReadOnlySpan<byte> R8Pixels => _r8Pixels;
    public int R8DirtyX => _r8HasDirty ? _r8DirtyMinX : 0;
    public int R8DirtyY => _r8HasDirty ? _r8DirtyMinY : 0;
    public int R8DirtyW => _r8HasDirty ? (_r8DirtyMaxX - _r8DirtyMinX) : 0;
    public int R8DirtyH => _r8HasDirty ? (_r8DirtyMaxY - _r8DirtyMinY) : 0;

    public int RgbaWidth { get; private set; }
    public int RgbaHeight { get; private set; }
    public uint RgbaVersion { get; private set; }
    public uint RgbaLayoutEpoch { get; private set; } = 1u;
    public bool HasRgbaData => _rgbaPixels.Length > 0 && _rgbaNextShelfY > 0;
    public bool HasRgbaDirty => _rgbaHasDirty && _rgbaDirtyMaxX > _rgbaDirtyMinX && _rgbaDirtyMaxY > _rgbaDirtyMinY;
    public ReadOnlySpan<byte> RgbaPixels => _rgbaPixels;
    public int RgbaDirtyX => _rgbaHasDirty ? _rgbaDirtyMinX : 0;
    public int RgbaDirtyY => _rgbaHasDirty ? _rgbaDirtyMinY : 0;
    public int RgbaDirtyW => _rgbaHasDirty ? (_rgbaDirtyMaxX - _rgbaDirtyMinX) : 0;
    public int RgbaDirtyH => _rgbaHasDirty ? (_rgbaDirtyMaxY - _rgbaDirtyMinY) : 0;

    public int CachedGlyphCount => _r8Glyphs.Count + _rgbaGlyphs.Count;
    public int CachedVectorMaskCount => _vectorMasks.Count;
    public int CachedGradientRampCount => _gradientRamps.Count;
    public long AllocatedBytes => _r8Pixels.LongLength + _rgbaPixels.LongLength;

    /// <summary>
    /// Performs frame-boundary maintenance before recording a new frame's batches.
    /// Grows or resets saturated planes between frames so UVs within an active frame never shift.
    /// </summary>
    public void BeginFrame()
    {
        if (_r8Pixels.Length > 0 && (_r8OverflowedInFrame || _r8NextShelfY > (R8Height * 88) / 100))
        {
            if (R8Width < MaxR8Width || R8Height < MaxR8Height)
            {
                _ = TryGrowR8PlaneNextStep();
            }
            else if (_r8OverflowedInFrame)
            {
                ResetR8PlaneKeepBuffer();
            }
            _r8OverflowedInFrame = false;
        }

        if (_rgbaPixels.Length > 0 && (_rgbaOverflowedInFrame || _rgbaNextShelfY > RgbaHeight * 88 / 100))
        {
            if (RgbaWidth < MaxRgbaWidth || RgbaHeight < MaxRgbaHeight)
            {
                _ = TryGrowRgbaPlaneNextStep();
            }
            else if (_rgbaOverflowedInFrame)
            {
                ResetRgbaPlaneKeepBuffer();
            }
            _rgbaOverflowedInFrame = false;
        }
    }

    public void ClearR8Dirty()
    {
        _r8HasDirty = false;
        _r8DirtyMinX = 0;
        _r8DirtyMinY = 0;
        _r8DirtyMaxX = 0;
        _r8DirtyMaxY = 0;
    }

    public void ClearRgbaDirty()
    {
        _rgbaHasDirty = false;
        _rgbaDirtyMinX = 0;
        _rgbaDirtyMinY = 0;
        _rgbaDirtyMaxX = 0;
        _rgbaDirtyMaxY = 0;
    }

    /// <summary>Marks all currently populated atlas rows dirty so a newly attached GPU device receives full contents.</summary>
    public void MarkAllDirtyForDeviceSync()
    {
        if (HasR8Data)
        {
            _r8HasDirty = true;
            _r8DirtyMinX = 0;
            _r8DirtyMinY = 0;
            _r8DirtyMaxX = R8Width;
            _r8DirtyMaxY = Math.Min(R8Height, _r8NextShelfY);
            R8Version++;
        }

        if (HasRgbaData)
        {
            _rgbaHasDirty = true;
            _rgbaDirtyMinX = 0;
            _rgbaDirtyMinY = 0;
            _rgbaDirtyMaxX = RgbaWidth;
            _rgbaDirtyMaxY = Math.Min(RgbaHeight, _rgbaNextShelfY);
            RgbaVersion++;
        }
    }

    /// <summary>Clears cached glyphs, vector masks, and gradient ramps, optionally releasing backing byte arrays.</summary>
    public void Clear(bool releaseBuffers = true)
    {
        _r8Glyphs.Clear();
        _rgbaGlyphs.Clear();
        _vectorMasks.Clear();
        _gradientRamps.Clear();

        _r8ShelfCount = 0;
        _r8NextShelfY = 0;
        _r8OverflowedInFrame = false;
        R8LayoutEpoch++;
        ClearR8Dirty();

        _rgbaShelfCount = 0;
        _rgbaNextShelfY = 0;
        _rgbaOverflowedInFrame = false;
        RgbaLayoutEpoch++;
        ClearRgbaDirty();

        if (releaseBuffers)
        {
            _r8Pixels = [];
            R8Width = 0;
            R8Height = 0;

            _rgbaPixels = [];
            RgbaWidth = 0;
            RgbaHeight = 0;
        }
        else
        {
            if (_r8Pixels.Length > 0)
            {
                Array.Clear(_r8Pixels);
                R8Version++;
            }
            if (_rgbaPixels.Length > 0)
            {
                Array.Clear(_rgbaPixels);
                RgbaVersion++;
            }
        }
    }

    public bool TryGetGlyph(ulong glyphCacheKey, out GpuAtlasRegion region)
    {
        return _r8Glyphs.TryGetValue(glyphCacheKey, out region) || _rgbaGlyphs.TryGetValue(glyphCacheKey, out region);
    }

    public bool TryInsertAlphaGlyph(ulong glyphCacheKey, int width, int height, ReadOnlySpan<byte> alphaPixels, out GpuAtlasRegion region)
    {
        if (_r8Glyphs.TryGetValue(glyphCacheKey, out region))
        {
            return true;
        }

        if (width <= 0 || height <= 0)
        {
            region = new GpuAtlasRegion(0f, 0f, 0f, 0f, 0, 0, IsColorRgba: false);
            _r8Glyphs[glyphCacheKey] = region;
            return true;
        }

        if (alphaPixels.Length < width * height)
        {
            region = default;
            return false;
        }

        if (!TryPackR8(width, height, alphaPixels, out region))
        {
            return false;
        }

        _r8Glyphs[glyphCacheKey] = region;
        return true;
    }

    public bool TryInsertColorGlyph(ulong glyphCacheKey, int width, int height, ReadOnlySpan<byte> premulRgbaPixels, out GpuAtlasRegion region)
    {
        if (_rgbaGlyphs.TryGetValue(glyphCacheKey, out region))
        {
            return true;
        }

        if (width <= 0 || height <= 0)
        {
            region = new GpuAtlasRegion(0f, 0f, 0f, 0f, 0, 0, IsColorRgba: true);
            _rgbaGlyphs[glyphCacheKey] = region;
            return true;
        }

        if (premulRgbaPixels.Length < width * height * 4)
        {
            region = default;
            return false;
        }

        if (!TryPackRgba(width, height, premulRgbaPixels, out region))
        {
            return false;
        }

        _rgbaGlyphs[glyphCacheKey] = region;
        return true;
    }

    public bool TryGetVectorMask(in GpuVectorMaskKey key, out GpuAtlasRegion region)
        => _vectorMasks.TryGetValue(key, out region);

    public bool TryInsertVectorMask(in GpuVectorMaskKey key, int width, int height, ReadOnlySpan<byte> alphaPixels, out GpuAtlasRegion region)
    {
        if (_vectorMasks.TryGetValue(key, out region))
        {
            return true;
        }

        if (width <= 0 || height <= 0 || alphaPixels.Length < width * height || _vectorMasks.Count >= MaxVectorMaskEntries)
        {
            region = default;
            return false;
        }

        EnsureR8Initialized();
        if (!TryPackR8(
                width,
                height,
                alphaPixels,
                out region,
                maxAllocationY: (R8Height * MaxVectorMaskAtlasHeightPercent) / 100,
                markOverflowOnFailure: false,
                isVectorAllocation: true))
        {
            return false;
        }

        _vectorMasks[key] = region;
        return true;
    }

    /// <summary>
    /// Evaluates or retrieves a cached 1D premultiplied RGBA8 gradient ramp row (<c>256 x 3</c> texels with clamped borders)
    /// for multi-stop or tiled <see cref="GradientBrush"/> commands.
    /// </summary>
    public bool TryGetOrInsertGradientRamp(GradientBrush brush, out GpuGradientRampRegion ramp)
    {
        var stops = brush.StopsSpan;
        var hash = ComputeStopsHash(stops);
        if (_gradientRamps.TryGetValue(hash, out ramp))
        {
            return true;
        }

        EnsureRgbaInitialized();

        const int allocW = GradientRampSampleCount + 2; // 256 px total (2 ramps per 512 px row)
        const int allocH = 3;                           // 3 identical rows eliminate vertical bilinear bleed

        int allocX;
        int allocY;
        while (!TryAllocateShelfRect(ref _rgbaShelves, ref _rgbaShelfCount, ref _rgbaNextShelfY, RgbaWidth, RgbaHeight, allocW, allocH, out allocX, out allocY))
        {
            if (TryGrowRgbaPlaneNextStep())
            {
                continue;
            }

            _rgbaOverflowedInFrame = true;
            ramp = default;
            return false;
        }

        Span<byte> rowBytes = stackalloc byte[allocW * 4];
        for (var s = 0; s < GradientRampSampleCount; s++)
        {
            var t = s / (float)(GradientRampSampleCount - 1);
            EvaluatePremultipliedGradientAt(stops, t, out var pr, out var pg, out var pb, out var pa);
            var dstOffset = (s + 1) * 4;
            rowBytes[dstOffset] = pr;
            rowBytes[dstOffset + 1] = pg;
            rowBytes[dstOffset + 2] = pb;
            rowBytes[dstOffset + 3] = pa;
        }

        // Duplicate endpoint texels into the 1px horizontal gutters so t=0 and t=1 clamp cleanly under linear filtering.
        rowBytes.Slice(4, 4).CopyTo(rowBytes[..4]);
        rowBytes.Slice(GradientRampSampleCount * 4, 4).CopyTo(rowBytes.Slice((GradientRampSampleCount + 1) * 4, 4));

        var atlasStride = RgbaWidth * 4;
        for (var ry = 0; ry < allocH; ry++)
        {
            var dstRowStart = ((allocY + ry) * atlasStride) + (allocX * 4);
            rowBytes.CopyTo(_rgbaPixels.AsSpan(dstRowStart, allocW * 4));
        }

        MarkRgbaDirty(allocX, allocY, allocW, allocH);

        ramp = new GpuGradientRampRegion(
            U0: (allocX + 1.5f) / RgbaWidth,
            U1: (allocX + GradientRampSampleCount + 0.5f) / RgbaWidth,
            V: (allocY + 1.5f) / RgbaHeight);
        _gradientRamps[hash] = ramp;
        return true;
    }

    private bool TryPackR8(
        int width,
        int height,
        ReadOnlySpan<byte> alphaPixels,
        out GpuAtlasRegion region,
        int maxAllocationY = int.MaxValue,
        bool markOverflowOnFailure = true,
        bool isVectorAllocation = false)
    {
        EnsureR8Initialized();

        var paddedW = width + (GutterPixels * 2);
        var paddedH = height + (GutterPixels * 2);
        while (paddedW > R8Width || paddedH > R8Height)
        {
            if (markOverflowOnFailure && TryGrowR8PlaneNextStep())
            {
                continue;
            }
            region = default;
            return false;
        }

        int allocX;
        int allocY;
        while (!TryAllocateShelfRect(
                ref _r8Shelves,
                ref _r8ShelfCount,
                ref _r8NextShelfY,
                R8Width,
                R8Height,
                paddedW,
                paddedH,
                out allocX,
                out allocY,
                maxAllocationY,
                isVectorAllocation))
        {
            if (markOverflowOnFailure && TryGrowR8PlaneNextStep())
            {
                continue;
            }

            if (markOverflowOnFailure)
            {
                _r8OverflowedInFrame = true;
            }
            region = default;
            return false;
        }

        // Clear the full padded block (including 1px transparent gutter) then copy inner bitmap rows.
        for (var y = 0; y < paddedH; y++)
        {
            _r8Pixels.AsSpan(((allocY + y) * R8Width) + allocX, paddedW).Clear();
        }

        var innerX = allocX + GutterPixels;
        var innerY = allocY + GutterPixels;
        for (var y = 0; y < height; y++)
        {
            alphaPixels.Slice(y * width, width).CopyTo(_r8Pixels.AsSpan(((innerY + y) * R8Width) + innerX, width));
        }

        MarkR8Dirty(allocX, allocY, paddedW, paddedH);

        var invW = 1f / R8Width;
        var invH = 1f / R8Height;
        region = new GpuAtlasRegion(
            U0: innerX * invW,
            V0: innerY * invH,
            U1: (innerX + width) * invW,
            V1: (innerY + height) * invH,
            PixelWidth: width,
            PixelHeight: height,
            IsColorRgba: false);
        return true;
    }

    private bool TryPackRgba(int width, int height, ReadOnlySpan<byte> premulRgbaPixels, out GpuAtlasRegion region)
    {
        EnsureRgbaInitialized();

        var paddedW = width + (GutterPixels * 2);
        var paddedH = height + (GutterPixels * 2);
        while (paddedW > RgbaWidth || paddedH > RgbaHeight)
        {
            if (TryGrowRgbaPlaneNextStep())
            {
                continue;
            }
            region = default;
            return false;
        }

        int allocX;
        int allocY;
        while (!TryAllocateShelfRect(ref _rgbaShelves, ref _rgbaShelfCount, ref _rgbaNextShelfY, RgbaWidth, RgbaHeight, paddedW, paddedH, out allocX, out allocY))
        {
            if (TryGrowRgbaPlaneNextStep())
            {
                continue;
            }

            _rgbaOverflowedInFrame = true;
            region = default;
            return false;
        }

        var atlasStride = RgbaWidth * 4;
        var paddedRowBytes = paddedW * 4;
        for (var y = 0; y < paddedH; y++)
        {
            _rgbaPixels.AsSpan(((allocY + y) * atlasStride) + (allocX * 4), paddedRowBytes).Clear();
        }

        var innerX = allocX + GutterPixels;
        var innerY = allocY + GutterPixels;
        var srcRowBytes = width * 4;
        for (var y = 0; y < height; y++)
        {
            premulRgbaPixels.Slice(y * srcRowBytes, srcRowBytes).CopyTo(_rgbaPixels.AsSpan(((innerY + y) * atlasStride) + (innerX * 4), srcRowBytes));
        }

        MarkRgbaDirty(allocX, allocY, paddedW, paddedH);

        var invW = 1f / RgbaWidth;
        var invH = 1f / RgbaHeight;
        region = new GpuAtlasRegion(
            U0: innerX * invW,
            V0: innerY * invH,
            U1: (innerX + width) * invW,
            V1: (innerY + height) * invH,
            PixelWidth: width,
            PixelHeight: height,
            IsColorRgba: true);
        return true;
    }

    private static bool TryAllocateShelfRect(
        ref ShelfRow[] shelves,
        ref int shelfCount,
        ref int nextShelfY,
        int atlasWidth,
        int atlasHeight,
        int paddedW,
        int paddedH,
        out int allocX,
        out int allocY,
        int maxAllocationY = int.MaxValue,
        bool isVectorAllocation = false)
    {
        var bestIdx = -1;
        var bestHeight = int.MaxValue;
        for (var i = 0; i < shelfCount; i++)
        {
            ref readonly var s = ref shelves[i];
            if (s.IsVectorShelf == isVectorAllocation
                && s.Height >= paddedH
                && s.Height <= paddedH + MaxShelfHeightSlack
                && s.Y + s.Height <= maxAllocationY
                && s.CursorX + paddedW <= atlasWidth
                && s.Height < bestHeight)
            {
                bestHeight = s.Height;
                bestIdx = i;
                if (s.Height == paddedH) break;
            }
        }

        if (bestIdx >= 0)
        {
            ref var chosen = ref shelves[bestIdx];
            allocX = chosen.CursorX;
            allocY = chosen.Y;
            chosen.CursorX += paddedW;
            return true;
        }

        if (nextShelfY + paddedH > atlasHeight
            || nextShelfY + paddedH > maxAllocationY
            || paddedW > atlasWidth)
        {
            allocX = 0;
            allocY = 0;
            return false;
        }

        if (shelfCount == shelves.Length)
        {
            Array.Resize(ref shelves, shelves.Length * 2);
        }

        allocX = 0;
        allocY = nextShelfY;
        shelves[shelfCount++] = new ShelfRow
        {
            Y = nextShelfY,
            Height = paddedH,
            CursorX = paddedW,
            IsVectorShelf = isVectorAllocation
        };
        nextShelfY += paddedH;
        return true;
    }

    private bool TryGrowR8PlaneNextStep()
    {
        if (R8Width >= MaxR8Width && R8Height >= MaxR8Height)
        {
            return false;
        }

        var nextW = R8Width < MaxR8Width ? R8Width * 2 : R8Width;
        var nextH = nextW == R8Width && R8Height < MaxR8Height ? R8Height * 2 : R8Height;
        if (nextW == R8Width && nextH == R8Height && R8Height < MaxR8Height)
        {
            nextH = R8Height * 2;
        }

        GrowR8Plane(nextW, nextH);
        return true;
    }

    private bool TryGrowRgbaPlaneNextStep()
    {
        if (RgbaWidth >= MaxRgbaWidth && RgbaHeight >= MaxRgbaHeight)
        {
            return false;
        }

        int nextW;
        int nextH;
        if (RgbaHeight < RgbaWidth && RgbaHeight < MaxRgbaHeight)
        {
            nextW = RgbaWidth;
            nextH = RgbaHeight * 2;
        }
        else if (RgbaWidth < MaxRgbaWidth)
        {
            nextW = RgbaWidth * 2;
            nextH = RgbaHeight;
        }
        else
        {
            nextW = RgbaWidth;
            nextH = Math.Min(MaxRgbaHeight, RgbaHeight * 2);
        }

        GrowRgbaPlane(nextW, nextH);
        return true;
    }

    private void EnsureR8Initialized()
    {
        if (_r8Pixels.Length > 0) return;
        R8Width = InitialR8Width;
        R8Height = InitialR8Height;
        _r8Pixels = new byte[InitialR8Width * InitialR8Height];
        _r8ShelfCount = 0;
        _r8NextShelfY = 0;
    }

    private void EnsureRgbaInitialized()
    {
        if (_rgbaPixels.Length > 0) return;
        RgbaWidth = InitialRgbaWidth;
        RgbaHeight = InitialRgbaHeight;
        _rgbaPixels = new byte[InitialRgbaWidth * InitialRgbaHeight * 4];
        _rgbaShelfCount = 0;
        _rgbaNextShelfY = 0;
    }

    private void GrowR8Plane(int newWidth, int newHeight)
    {
        if (newWidth <= R8Width && newHeight <= R8Height) return;

        var oldW = R8Width;
        var oldH = R8Height;
        var nextBuf = new byte[newWidth * newHeight];
        var copyRows = Math.Min(oldH, _r8NextShelfY);
        for (var y = 0; y < copyRows; y++)
        {
            _r8Pixels.AsSpan(y * oldW, oldW).CopyTo(nextBuf.AsSpan(y * newWidth, oldW));
        }

        _r8Pixels = nextBuf;
        R8Width = newWidth;
        R8Height = newHeight;
        R8LayoutEpoch++;

        var scaleU = oldW / (float)newWidth;
        var scaleV = oldH / (float)newHeight;
        RescaleRegions(_r8Glyphs, scaleU, scaleV);
        RescaleRegions(_vectorMasks, scaleU, scaleV);

        _r8HasDirty = true;
        _r8DirtyMinX = 0;
        _r8DirtyMinY = 0;
        _r8DirtyMaxX = newWidth;
        _r8DirtyMaxY = Math.Max(1, copyRows);
        R8Version++;
    }

    private void GrowRgbaPlane(int newWidth, int newHeight)
    {
        if (newWidth <= RgbaWidth && newHeight <= RgbaHeight) return;

        var oldW = RgbaWidth;
        var oldH = RgbaHeight;
        var nextBuf = new byte[newWidth * newHeight * 4];
        var copyRows = Math.Min(oldH, _rgbaNextShelfY);
        var oldStride = oldW * 4;
        var newStride = newWidth * 4;
        for (var y = 0; y < copyRows; y++)
        {
            _rgbaPixels.AsSpan(y * oldStride, oldStride).CopyTo(nextBuf.AsSpan(y * newStride, oldStride));
        }

        _rgbaPixels = nextBuf;
        RgbaWidth = newWidth;
        RgbaHeight = newHeight;
        RgbaLayoutEpoch++;

        var scaleU = oldW / (float)newWidth;
        var scaleV = oldH / (float)newHeight;
        RescaleRegions(_rgbaGlyphs, scaleU, scaleV);

        if (_gradientRamps.Count > 0)
        {
            var keys = new ulong[_gradientRamps.Count];
            _gradientRamps.Keys.CopyTo(keys, 0);
            for (var i = 0; i < keys.Length; i++)
            {
                var k = keys[i];
                var r = _gradientRamps[k];
                _gradientRamps[k] = new GpuGradientRampRegion(r.U0 * scaleU, r.U1 * scaleU, r.V * scaleV);
            }
        }

        _rgbaHasDirty = true;
        _rgbaDirtyMinX = 0;
        _rgbaDirtyMinY = 0;
        _rgbaDirtyMaxX = newWidth;
        _rgbaDirtyMaxY = Math.Max(1, copyRows);
        RgbaVersion++;
    }

    private void ResetR8PlaneKeepBuffer()
    {
        _r8Glyphs.Clear();
        _vectorMasks.Clear();
        _r8ShelfCount = 0;
        _r8NextShelfY = 0;
        R8LayoutEpoch++;
        Array.Clear(_r8Pixels);
        _r8HasDirty = true;
        _r8DirtyMinX = 0;
        _r8DirtyMinY = 0;
        _r8DirtyMaxX = R8Width;
        _r8DirtyMaxY = R8Height;
        R8Version++;
    }

    private void ResetRgbaPlaneKeepBuffer()
    {
        _rgbaGlyphs.Clear();
        _gradientRamps.Clear();
        _rgbaShelfCount = 0;
        _rgbaNextShelfY = 0;
        RgbaLayoutEpoch++;
        Array.Clear(_rgbaPixels);
        _rgbaHasDirty = true;
        _rgbaDirtyMinX = 0;
        _rgbaDirtyMinY = 0;
        _rgbaDirtyMaxX = RgbaWidth;
        _rgbaDirtyMaxY = RgbaHeight;
        RgbaVersion++;
    }

    private static void RescaleRegions<TKey>(Dictionary<TKey, GpuAtlasRegion> dict, float scaleU, float scaleV)
        where TKey : notnull
    {
        if (dict.Count == 0) return;
        var keys = new TKey[dict.Count];
        dict.Keys.CopyTo(keys, 0);
        for (var i = 0; i < keys.Length; i++)
        {
            var k = keys[i];
            var r = dict[k];
            dict[k] = r with
            {
                U0 = r.U0 * scaleU,
                V0 = r.V0 * scaleV,
                U1 = r.U1 * scaleU,
                V1 = r.V1 * scaleV
            };
        }
    }

    private void MarkR8Dirty(int x, int y, int w, int h)
    {
        var maxX = Math.Min(R8Width, x + w);
        var maxY = Math.Min(R8Height, y + h);
        var minX = Math.Max(0, x);
        var minY = Math.Max(0, y);

        if (!_r8HasDirty)
        {
            _r8HasDirty = true;
            _r8DirtyMinX = minX;
            _r8DirtyMinY = minY;
            _r8DirtyMaxX = maxX;
            _r8DirtyMaxY = maxY;
        }
        else
        {
            if (minX < _r8DirtyMinX) _r8DirtyMinX = minX;
            if (minY < _r8DirtyMinY) _r8DirtyMinY = minY;
            if (maxX > _r8DirtyMaxX) _r8DirtyMaxX = maxX;
            if (maxY > _r8DirtyMaxY) _r8DirtyMaxY = maxY;
        }
        R8Version++;
    }

    private void MarkRgbaDirty(int x, int y, int w, int h)
    {
        var maxX = Math.Min(RgbaWidth, x + w);
        var maxY = Math.Min(RgbaHeight, y + h);
        var minX = Math.Max(0, x);
        var minY = Math.Max(0, y);

        if (!_rgbaHasDirty)
        {
            _rgbaHasDirty = true;
            _rgbaDirtyMinX = minX;
            _rgbaDirtyMinY = minY;
            _rgbaDirtyMaxX = maxX;
            _rgbaDirtyMaxY = maxY;
        }
        else
        {
            if (minX < _rgbaDirtyMinX) _rgbaDirtyMinX = minX;
            if (minY < _rgbaDirtyMinY) _rgbaDirtyMinY = minY;
            if (maxX > _rgbaDirtyMaxX) _rgbaDirtyMaxX = maxX;
            if (maxY > _rgbaDirtyMaxY) _rgbaDirtyMaxY = maxY;
        }
        RgbaVersion++;
    }

    private static ulong ComputeStopsHash(ReadOnlySpan<GradientStop> stops)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        var hash = fnvOffset ^ (uint)stops.Length;
        hash *= fnvPrime;
        for (var i = 0; i < stops.Length; i++)
        {
            var offBits = BitConverter.SingleToUInt32Bits(stops[i].Offset);
            hash ^= offBits;
            hash *= fnvPrime;
            hash ^= stops[i].ColorRgba;
            hash *= fnvPrime;
        }
        return hash == 0UL ? 1UL : hash;
    }

    private static void EvaluatePremultipliedGradientAt(
        ReadOnlySpan<GradientStop> stops,
        float t,
        out byte premulR,
        out byte premulG,
        out byte premulB,
        out byte premulA)
    {
        if (stops.Length == 0)
        {
            premulR = premulG = premulB = premulA = 0;
            return;
        }

        if (t <= stops[0].Offset || stops.Length == 1)
        {
            UnpackToPremulBytes(stops[0].ColorRgba, out premulR, out premulG, out premulB, out premulA);
            return;
        }

        var lastIdx = stops.Length - 1;
        if (t >= stops[lastIdx].Offset)
        {
            UnpackToPremulBytes(stops[lastIdx].ColorRgba, out premulR, out premulG, out premulB, out premulA);
            return;
        }

        var segIdx = 0;
        for (var i = 0; i < lastIdx; i++)
        {
            if (t <= stops[i + 1].Offset)
            {
                segIdx = i;
                break;
            }
        }

        var s0 = stops[segIdx];
        var s1 = stops[segIdx + 1];
        var span = s1.Offset - s0.Offset;
        var frac = span > 1e-6f ? Math.Clamp((t - s0.Offset) / span, 0f, 1f) : 1f;

        UnpackToPremulFloats(s0.ColorRgba, out var r0, out var g0, out var b0, out var a0);
        UnpackToPremulFloats(s1.ColorRgba, out var r1, out var g1, out var b1, out var a1);

        premulR = (byte)Math.Clamp((int)(((r0 + ((r1 - r0) * frac)) * 255f) + 0.5f), 0, 255);
        premulG = (byte)Math.Clamp((int)(((g0 + ((g1 - g0) * frac)) * 255f) + 0.5f), 0, 255);
        premulB = (byte)Math.Clamp((int)(((b0 + ((b1 - b0) * frac)) * 255f) + 0.5f), 0, 255);
        premulA = (byte)Math.Clamp((int)(((a0 + ((a1 - a0) * frac)) * 255f) + 0.5f), 0, 255);
    }

    private static void UnpackToPremulBytes(uint argb, out byte pr, out byte pg, out byte pb, out byte pa)
    {
        var a = (argb >> 24) & 0xFFu;
        var r = (argb >> 16) & 0xFFu;
        var g = (argb >> 8) & 0xFFu;
        var b = argb & 0xFFu;
        pa = (byte)a;
        pr = (byte)(((r * a) + 127u) / 255u);
        pg = (byte)(((g * a) + 127u) / 255u);
        pb = (byte)(((b * a) + 127u) / 255u);
    }

    private static void UnpackToPremulFloats(uint argb, out float pr, out float pg, out float pb, out float pa)
    {
        const float inv255 = 1f / 255f;
        pa = ((argb >> 24) & 0xFFu) * inv255;
        pr = ((argb >> 16) & 0xFFu) * inv255 * pa;
        pg = ((argb >> 8) & 0xFFu) * inv255 * pa;
        pb = (argb & 0xFFu) * inv255 * pa;
    }
}
