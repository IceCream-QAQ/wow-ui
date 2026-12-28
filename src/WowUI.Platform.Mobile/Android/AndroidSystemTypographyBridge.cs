using System.Runtime.InteropServices;
using WowUI.Rendering.Abstractions;
#if ANDROID
using Android.Graphics;
using Android.Runtime;
#endif

namespace WowUI.Platform.Mobile.Android;

/// <summary>
/// Native Android OS typography bridge (<c>android.graphics.Paint</c> + <c>Canvas</c> + <c>Bitmap</c> + NDK <c>libjnigraphics.so</c>)
/// providing full system Minikin/HarfBuzz/FreeType text shaping, OEM variable font weights (e.g. <c>MiSansVF</c>, <c>HarmonyOS Sans</c>,
/// <c>NotoSansCJK</c>), Unicode symbols (<c>•</c>, <c>★</c>, <c>←</c>, <c>✓</c>), and <c>NotoColorEmoji</c> (<c>COLR v1</c> / <c>CBDT</c>)
/// rasterization into <c>WowUI.Rendering.Gpu</c>'s <c>R8</c> and premultiplied <c>RGBA8</c> shelf atlases with zero third-party dependencies.
/// </summary>
public sealed unsafe partial class AndroidSystemTypographyBridge : INativeSystemTypographyBridge, IDisposable
{
    /// <summary>Shared process-wide Android system typography bridge instance.</summary>
    public static AndroidSystemTypographyBridge Shared { get; } = new();

#if ANDROID
    private const int ScratchBitmapDimension = 256;
    private const int MaxTypefaceCacheEntries = 64;
    private const int AndroidBitmapFormatRgba8888 = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct AndroidBitmapInfo
    {
        public uint Width;
        public uint Height;
        public uint Stride;
        public int Format;
        public uint Flags;
    }

    [LibraryImport("libjnigraphics.so", EntryPoint = "AndroidBitmap_getInfo")]
    private static partial int AndroidBitmapGetInfo(nint jniEnv, nint jbitmap, AndroidBitmapInfo* info);

    [LibraryImport("libjnigraphics.so", EntryPoint = "AndroidBitmap_lockPixels")]
    private static partial int AndroidBitmapLockPixels(nint jniEnv, nint jbitmap, void** addrPtr);

    [LibraryImport("libjnigraphics.so", EntryPoint = "AndroidBitmap_unlockPixels")]
    private static partial int AndroidBitmapUnlockPixels(nint jniEnv, nint jbitmap);

    private readonly record struct TypefaceCacheKey(string FamilyToken, int WeightBucket, bool Italic);

    private readonly Lock _lock = new();
    private readonly Dictionary<TypefaceCacheKey, Typeface> _typefaceCache = [];
    private Paint? _paint;
    private Rect? _capBoundsRect;
    private Bitmap? _scratchBitmap;
    private Canvas? _scratchCanvas;
    private int[]? _fallbackPixels;
    private bool _disposed;

    /// <inheritdoc />
    public bool SupportsSystemTypography => OperatingSystem.IsAndroid() && !_disposed;

    /// <inheritdoc />
    public float MeasureSystemTextAdvance(string text, string fontFamily, float fontSizePx, int fontWeight, bool italic)
    {
        if (!OperatingSystem.IsAndroid() || _disposed || string.IsNullOrEmpty(text))
        {
            return string.IsNullOrEmpty(text) ? 0f : -1f;
        }

        var clampedSize = MathF.Max(1f, fontSizePx);
        lock (_lock)
        {
            if (_disposed || !EnsurePaintLocked(out var paint))
            {
                return -1f;
            }

            ConfigurePaintLocked(paint, fontFamily, clampedSize, fontWeight, italic);
            return paint.MeasureText(text);
        }
    }

    /// <inheritdoc />
    public bool TryGetSystemFontVerticalMetrics(
        string fontFamily,
        float fontSizePx,
        int fontWeight,
        bool italic,
        out float ascentPx,
        out float descentPx,
        out float lineGapPx)
    {
        ascentPx = 0f;
        descentPx = 0f;
        lineGapPx = 0f;
        if (!OperatingSystem.IsAndroid() || _disposed || fontSizePx <= 0f)
        {
            return false;
        }

        var clampedSize = MathF.Max(1f, fontSizePx);
        lock (_lock)
        {
            if (_disposed || !EnsurePaintLocked(out var paint))
            {
                return false;
            }

            ConfigurePaintLocked(paint, fontFamily, clampedSize, fontWeight, italic);
            using var fm = paint.GetFontMetrics();
            if (fm is null)
            {
                return false;
            }

            var asc = fm.Ascent < 0f ? -fm.Ascent : 0f;
            var desc = fm.Descent > 0f ? fm.Descent : 0f;
            var gap = fm.Leading > 0f ? fm.Leading : 0f;
            if (asc <= 0f)
            {
                return false;
            }

            // Anchor optical ascent against capital 'H' ink height when a font's hhea/WinAscent
            // includes tall stacked-diacritic headroom, while preserving full natural line height in lineGapPx.
            _capBoundsRect ??= new Rect();
            paint.GetTextBounds("H", 0, 1, _capBoundsRect);
            var capH = _capBoundsRect.Top < 0 ? -_capBoundsRect.Top : 0f;
            if (capH >= clampedSize * 0.50f && capH <= clampedSize * 0.90f && asc > capH + desc)
            {
                var opticalAsc = capH + desc;
                gap += asc - opticalAsc;
                asc = opticalAsc;
            }

            ascentPx = asc;
            descentPx = desc;
            lineGapPx = gap;
            return true;
        }
    }

    /// <inheritdoc />
    public bool TryRasterizeSystemGlyph(
        string clusterText,
        string fontFamily,
        float fontSizePhysPx,
        int fontWeight,
        bool italic,
        Span<byte> destinationBuffer,
        out WebGl2SystemGlyphMetrics metrics)
    {
        metrics = default;
        if (!OperatingSystem.IsAndroid()
            || _disposed
            || string.IsNullOrEmpty(clusterText)
            || fontSizePhysPx <= 0.5f
            || destinationBuffer.IsEmpty)
        {
            return false;
        }

        lock (_lock)
        {
            if (_disposed || !EnsureScratchCanvasLocked(out var paint, out var bitmap, out var canvas))
            {
                return false;
            }

            var effSize = MathF.Min(fontSizePhysPx, 160f);
            ConfigurePaintLocked(paint, fontFamily, effSize, fontWeight, italic);

            var advance = MathF.Max(0f, paint.MeasureText(clusterText));
            using var fm = paint.GetFontMetrics();
            var ascentAbs = fm is not null ? MathF.Max(effSize * 0.85f, -fm.Top) : effSize * 1.05f;
            var descentAbs = fm is not null ? MathF.Max(effSize * 0.30f, fm.Bottom) : effSize * 0.35f;

            var padX = Math.Clamp((int)MathF.Ceiling(effSize * 0.35f), 4, 32);
            var padY = Math.Clamp((int)MathF.Ceiling(effSize * 0.25f), 4, 24);
            var estGlyphW = (int)MathF.Ceiling(MathF.Max(advance, effSize * 1.35f));
            var boxW = Math.Clamp(estGlyphW + (padX * 2), 16, ScratchBitmapDimension);
            var baselineY = MathF.Min(ScratchBitmapDimension - padY - 2, padY + MathF.Ceiling(ascentAbs));
            var boxH = Math.Clamp((int)MathF.Ceiling(baselineY + descentAbs + padY), 16, ScratchBitmapDimension);
            var originX = (float)padX;

            canvas.Save();
            try
            {
                _ = canvas.ClipRect(0, 0, boxW, boxH);
                canvas.DrawColor(Color.Transparent, PorterDuff.Mode.Clear!);
                paint.Color = Color.White;
                canvas.DrawText(clusterText, originX, baselineY, paint);
            }
            finally
            {
                canvas.Restore();
            }

            var jniEnv = JNIEnv.Handle;
            var jbitmap = bitmap.Handle;
            AndroidBitmapInfo info = default;
            void* lockedPtr = null;

            if (jniEnv != 0
                && jbitmap != 0
                && AndroidBitmapGetInfo(jniEnv, jbitmap, &info) == 0
                && info.Format == AndroidBitmapFormatRgba8888
                && info.Stride >= (uint)(boxW * 4)
                && AndroidBitmapLockPixels(jniEnv, jbitmap, &lockedPtr) == 0
                && lockedPtr != null)
            {
                try
                {
                    return ExtractTightGlyphFromNativeRgbaLocked(
                        (byte*)lockedPtr,
                        (int)info.Stride,
                        boxW,
                        boxH,
                        originX,
                        baselineY,
                        advance,
                        destinationBuffer,
                        out metrics);
                }
                finally
                {
                    _ = AndroidBitmapUnlockPixels(jniEnv, jbitmap);
                }
            }

            return ExtractTightGlyphViaGetPixelsFallbackLocked(
                bitmap,
                boxW,
                boxH,
                originX,
                baselineY,
                advance,
                destinationBuffer,
                out metrics);
        }
    }

    private static bool ExtractTightGlyphFromNativeRgbaLocked(
        byte* basePtr,
        int strideBytes,
        int boxW,
        int boxH,
        float originX,
        float baselineY,
        float advance,
        Span<byte> destinationBuffer,
        out WebGl2SystemGlyphMetrics metrics)
    {
        var minX = boxW;
        var minY = boxH;
        var maxX = -1;
        var maxY = -1;
        var hasChroma = false;

        for (var y = 0; y < boxH; y++)
        {
            var row = basePtr + (y * strideBytes);
            for (var x = 0; x < boxW; x++)
            {
                var p = row + (x * 4);
                var a = p[3];
                if (a == 0)
                {
                    continue;
                }

                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;

                if (!hasChroma)
                {
                    int r = p[0];
                    int g = p[1];
                    int b = p[2];
                    if (Math.Abs(r - g) > 3 || Math.Abs(g - b) > 3 || Math.Abs(r - b) > 3 || r < a - 4)
                    {
                        hasChroma = true;
                    }
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            // Valid whitespace / zero-ink cluster
            metrics = new WebGl2SystemGlyphMetrics(0, 0, 0f, 0f, advance, IsColorRgba: false);
            return true;
        }

        var tightW = maxX - minX + 1;
        var tightH = maxY - minY + 1;
        var neededBytes = hasChroma ? tightW * tightH * 4 : tightW * tightH;
        if (destinationBuffer.Length < neededBytes)
        {
            metrics = default;
            return false;
        }

        if (hasChroma)
        {
            var copyRowBytes = tightW * 4;
            for (var ry = 0; ry < tightH; ry++)
            {
                var srcRow = basePtr + ((minY + ry) * strideBytes) + (minX * 4);
                new ReadOnlySpan<byte>(srcRow, copyRowBytes).CopyTo(destinationBuffer.Slice(ry * copyRowBytes, copyRowBytes));
            }
        }
        else
        {
            for (var ry = 0; ry < tightH; ry++)
            {
                var srcRow = basePtr + ((minY + ry) * strideBytes) + (minX * 4);
                var dstOff = ry * tightW;
                for (var rx = 0; rx < tightW; rx++)
                {
                    destinationBuffer[dstOff + rx] = srcRow[(rx * 4) + 3];
                }
            }
        }

        metrics = new WebGl2SystemGlyphMetrics(
            PixelWidth: tightW,
            PixelHeight: tightH,
            BearingXPhys: minX - originX,
            BearingYPhys: minY - baselineY,
            AdvanceXPhys: advance,
            IsColorRgba: hasChroma);
        return true;
    }

    private bool ExtractTightGlyphViaGetPixelsFallbackLocked(
        Bitmap bitmap,
        int boxW,
        int boxH,
        float originX,
        float baselineY,
        float advance,
        Span<byte> destinationBuffer,
        out WebGl2SystemGlyphMetrics metrics)
    {
        var count = boxW * boxH;
        if (_fallbackPixels is null || _fallbackPixels.Length < count)
        {
            _fallbackPixels = new int[count];
        }

        bitmap.GetPixels(_fallbackPixels, 0, boxW, 0, 0, boxW, boxH);

        var minX = boxW;
        var minY = boxH;
        var maxX = -1;
        var maxY = -1;
        var hasChroma = false;

        for (var y = 0; y < boxH; y++)
        {
            var rowBase = y * boxW;
            for (var x = 0; x < boxW; x++)
            {
                var argb = (uint)_fallbackPixels[rowBase + x];
                var a = (int)((argb >> 24) & 0xFFu);
                if (a == 0)
                {
                    continue;
                }

                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;

                if (!hasChroma)
                {
                    var r = (int)((argb >> 16) & 0xFFu);
                    var g = (int)((argb >> 8) & 0xFFu);
                    var b = (int)(argb & 0xFFu);
                    if (Math.Abs(r - g) > 3 || Math.Abs(g - b) > 3 || Math.Abs(r - b) > 3 || r < 251)
                    {
                        hasChroma = true;
                    }
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            metrics = new WebGl2SystemGlyphMetrics(0, 0, 0f, 0f, advance, IsColorRgba: false);
            return true;
        }

        var tightW = maxX - minX + 1;
        var tightH = maxY - minY + 1;
        var neededBytes = hasChroma ? tightW * tightH * 4 : tightW * tightH;
        if (destinationBuffer.Length < neededBytes)
        {
            metrics = default;
            return false;
        }

        if (hasChroma)
        {
            var di = 0;
            for (var ry = 0; ry < tightH; ry++)
            {
                var rowBase = ((minY + ry) * boxW) + minX;
                for (var rx = 0; rx < tightW; rx++)
                {
                    var argb = (uint)_fallbackPixels[rowBase + rx];
                    var a = (argb >> 24) & 0xFFu;
                    var r = ((argb >> 16) & 0xFFu) * a / 255u;
                    var g = ((argb >> 8) & 0xFFu) * a / 255u;
                    var b = (argb & 0xFFu) * a / 255u;
                    destinationBuffer[di] = (byte)r;
                    destinationBuffer[di + 1] = (byte)g;
                    destinationBuffer[di + 2] = (byte)b;
                    destinationBuffer[di + 3] = (byte)a;
                    di += 4;
                }
            }
        }
        else
        {
            for (var ry = 0; ry < tightH; ry++)
            {
                var rowBase = ((minY + ry) * boxW) + minX;
                var dstOff = ry * tightW;
                for (var rx = 0; rx < tightW; rx++)
                {
                    destinationBuffer[dstOff + rx] = (byte)(((uint)_fallbackPixels[rowBase + rx] >> 24) & 0xFFu);
                }
            }
        }

        metrics = new WebGl2SystemGlyphMetrics(
            PixelWidth: tightW,
            PixelHeight: tightH,
            BearingXPhys: minX - originX,
            BearingYPhys: minY - baselineY,
            AdvanceXPhys: advance,
            IsColorRgba: hasChroma);
        return true;
    }

    private bool EnsurePaintLocked(out Paint paint)
    {
        if (_paint is not null)
        {
            paint = _paint;
            return true;
        }

        _paint = new Paint(PaintFlags.AntiAlias | PaintFlags.SubpixelText);
        _paint.SetStyle(Paint.Style.Fill);
        _paint.TextAlign = Paint.Align.Left;
        paint = _paint;
        return true;
    }

    private bool EnsureScratchCanvasLocked(out Paint paint, out Bitmap bitmap, out Canvas canvas)
    {
        _ = EnsurePaintLocked(out paint);
        if (_scratchBitmap is not null && _scratchCanvas is not null)
        {
            bitmap = _scratchBitmap;
            canvas = _scratchCanvas;
            return true;
        }

        var cfg = Bitmap.Config.Argb8888;
        if (cfg is null)
        {
            bitmap = null!;
            canvas = null!;
            return false;
        }

        _scratchBitmap = Bitmap.CreateBitmap(ScratchBitmapDimension, ScratchBitmapDimension, cfg);
        _scratchCanvas = new Canvas(_scratchBitmap);
        bitmap = _scratchBitmap;
        canvas = _scratchCanvas;
        return true;
    }

    private void ConfigurePaintLocked(Paint paint, string? rawFamily, float sizePx, int weight, bool italic)
    {
        var clampedWeight = Math.Clamp(weight > 0 ? weight : 400, 100, 900);
        var familyToken = NormalizeAndroidSystemFamilyToken(rawFamily);
        var tf = ResolveTypefaceLocked(familyToken, clampedWeight, italic);

        paint.SetTypeface(tf);
        paint.TextSize = sizePx;
        paint.FakeBoldText = !OperatingSystem.IsAndroidVersionAtLeast(28) && clampedWeight >= 600 && !tf.IsBold;
        paint.TextSkewX = italic && !tf.IsItalic ? -0.20f : 0f;
    }

    private Typeface ResolveTypefaceLocked(string familyToken, int clampedWeight, bool italic)
    {
        var weightBucket = ((clampedWeight + 50) / 100) * 100;
        var key = new TypefaceCacheKey(familyToken, weightBucket, italic);
        if (_typefaceCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (_typefaceCache.Count >= MaxTypefaceCacheEntries)
        {
            _typefaceCache.Clear();
        }

        var legacyStyle = (weightBucket >= 600, italic) switch
        {
            (true, true) => TypefaceStyle.BoldItalic,
            (true, false) => TypefaceStyle.Bold,
            (false, true) => TypefaceStyle.Italic,
            _ => TypefaceStyle.Normal
        };

        Typeface baseTf = familyToken switch
        {
            "monospace" => Typeface.Monospace ?? Typeface.Default!,
            "serif" => Typeface.Serif ?? Typeface.Default!,
            "sans-serif" => Typeface.SansSerif ?? Typeface.Default!,
            _ => Typeface.Create(familyToken, TypefaceStyle.Normal) ?? Typeface.SansSerif ?? Typeface.Default!
        };

        Typeface resolved;
        if (OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            resolved = Typeface.Create(baseTf, weightBucket, italic) ?? Typeface.Create(baseTf, legacyStyle) ?? baseTf;
        }
        else
        {
            resolved = legacyStyle == TypefaceStyle.Normal
                ? baseTf
                : (Typeface.Create(baseTf, legacyStyle) ?? baseTf);
        }

        _typefaceCache[key] = resolved;
        return resolved;
    }

    private static string NormalizeAndroidSystemFamilyToken(string? rawFamily)
    {
        if (string.IsNullOrWhiteSpace(rawFamily))
        {
            return "sans-serif";
        }

        var span = rawFamily.AsSpan();
        var start = 0;
        while (start <= span.Length)
        {
            var comma = span[start..].IndexOf(',');
            ReadOnlySpan<char> part;
            if (comma < 0)
            {
                part = span[start..];
                start = span.Length + 1;
            }
            else
            {
                part = span.Slice(start, comma);
                start += comma + 1;
            }

            var token = part.Trim().Trim("\"'").Trim();
            if (token.IsEmpty)
            {
                continue;
            }

            if (token.Equals("monospace", StringComparison.OrdinalIgnoreCase)
                || token.Equals("ui-monospace", StringComparison.OrdinalIgnoreCase)
                || token.Equals(FontRegistryOptions.DefaultMonoFamily, StringComparison.OrdinalIgnoreCase)
                || token.Equals("Consolas", StringComparison.OrdinalIgnoreCase)
                || token.Equals("JetBrains Mono", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Cascadia Mono", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Cascadia Code", StringComparison.OrdinalIgnoreCase)
                || token.Equals("SF Mono", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Menlo", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Droid Sans Mono", StringComparison.OrdinalIgnoreCase))
            {
                return "monospace";
            }

            if (token.Equals("serif", StringComparison.OrdinalIgnoreCase)
                || token.Equals("ui-serif", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Georgia", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Times New Roman", StringComparison.OrdinalIgnoreCase))
            {
                return "serif";
            }

            if (token.Equals("sans-serif", StringComparison.OrdinalIgnoreCase)
                || token.Equals("system-ui", StringComparison.OrdinalIgnoreCase)
                || token.Equals("ui-sans-serif", StringComparison.OrdinalIgnoreCase)
                || token.Equals("-apple-system", StringComparison.OrdinalIgnoreCase)
                || token.Equals("BlinkMacSystemFont", StringComparison.OrdinalIgnoreCase)
                || token.Equals(FontRegistryOptions.DefaultSansFamily, StringComparison.OrdinalIgnoreCase)
                || token.Equals(FontRegistryOptions.DefaultCjkFamily, StringComparison.OrdinalIgnoreCase)
                || token.Equals(FontRegistryOptions.DefaultEmojiFamily, StringComparison.OrdinalIgnoreCase)
                || token.Equals("Segoe UI", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Microsoft YaHei", StringComparison.OrdinalIgnoreCase)
                || token.Equals("PingFang SC", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Helvetica Neue", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Arial", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Roboto", StringComparison.OrdinalIgnoreCase))
            {
                return "sans-serif";
            }

            if (token.Equals("sans-serif-medium", StringComparison.OrdinalIgnoreCase)
                || token.Equals("sans-serif-condensed", StringComparison.OrdinalIgnoreCase)
                || token.Equals("sans-serif-light", StringComparison.OrdinalIgnoreCase))
            {
                return token.ToString();
            }
        }

        return "sans-serif";
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _typefaceCache.Clear();
            _scratchCanvas?.Dispose();
            _scratchCanvas = null;
            _scratchBitmap?.Dispose();
            _scratchBitmap = null;
            _paint?.Dispose();
            _paint = null;
            _capBoundsRect?.Dispose();
            _capBoundsRect = null;
            _fallbackPixels = null;
        }
    }
#else
    /// <inheritdoc />
    public bool SupportsSystemTypography => false;

    /// <inheritdoc />
    public float MeasureSystemTextAdvance(string text, string fontFamily, float fontSizePx, int fontWeight, bool italic) => -1f;

    /// <inheritdoc />
    public bool TryGetSystemFontVerticalMetrics(
        string fontFamily,
        float fontSizePx,
        int fontWeight,
        bool italic,
        out float ascentPx,
        out float descentPx,
        out float lineGapPx)
    {
        ascentPx = 0f;
        descentPx = 0f;
        lineGapPx = 0f;
        return false;
    }

    /// <inheritdoc />
    public bool TryRasterizeSystemGlyph(
        string clusterText,
        string fontFamily,
        float fontSizePhysPx,
        int fontWeight,
        bool italic,
        Span<byte> destinationBuffer,
        out WebGl2SystemGlyphMetrics metrics)
    {
        metrics = default;
        return false;
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }
#endif
}
