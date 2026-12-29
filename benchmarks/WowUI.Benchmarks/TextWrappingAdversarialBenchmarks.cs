using BenchmarkDotNet.Attributes;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Rendering.Abstractions;
using WowUI.Rendering.Gpu;

namespace WowUI.Benchmarks;

/// <summary>
/// Adversarial text wrapping workload used as a before/after gate for a future single-pass wrapping rewrite.
/// It intentionally keeps the current paragraph layout path uncached while covering unbroken Latin, dense CJK,
/// mixed wide/narrow text, and frequent whitespace break opportunities.
/// </summary>
[MemoryDiagnoser]
public class TextWrappingAdversarialBenchmarks : IDisposable
{
    private const float MaxWidth = 160f;
    private const float FontSize = 14f;

    private ManagedFallbackTextEngine _engine = null!;
    private GpuShelfAtlas _atlas = null!;
    private List<PositionedGlyphQuad> _glyphs = null!;
    private List<PositionedDecorationRect> _decorations = null!;
    private string _longLatin = null!;
    private string _denseCjk = null!;
    private string _mixedWideNarrow = null!;
    private string _frequentSpaces = null!;
    private bool _disposed;

    [GlobalSetup]
    public void Setup()
    {
        _engine = new ManagedFallbackTextEngine(
            new FontRegistryOptions { IncludeSystemDefaultFonts = false },
            isHeadless: true);
        _atlas = new GpuShelfAtlas();
        _glyphs = new List<PositionedGlyphQuad>(4096);
        _decorations = new List<PositionedDecorationRect>(64);
        _longLatin = new string('a', 32_768);
        _denseCjk = new string('中', 32_768);
        _mixedWideNarrow = BuildMixed(32_768);
        _frequentSpaces = BuildSpaced(32_768);

        Layout(_longLatin);
        Layout(_denseCjk);
        Layout(_mixedWideNarrow);
        Layout(_frequentSpaces);
        _glyphs.Clear();
        _decorations.Clear();
    }

    [Benchmark(Description = "Adversarial long unbroken Latin")]
    public int LongUnbrokenLatin() => Layout(_longLatin);

    [Benchmark(Description = "Adversarial dense CJK")]
    public int DenseCjk() => Layout(_denseCjk);

    [Benchmark(Description = "Adversarial mixed wide and narrow")]
    public int MixedWideNarrow() => Layout(_mixedWideNarrow);

    [Benchmark(Description = "Adversarial frequent whitespace breaks")]
    public int FrequentSpaces() => Layout(_frequentSpaces);

    [GlobalCleanup]
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _engine.Dispose();
        GC.SuppressFinalize(this);
    }

    private int Layout(string text)
    {
        _glyphs.Clear();
        _decorations.Clear();
        _engine.LayoutAndRasterizeParagraph(
            text,
            new LayoutRect(0f, 0f, MaxWidth, 100_000f),
            FontSize,
            0xFFFF_FFFFu,
            1f,
            style: null,
            _atlas,
            _glyphs,
            _decorations);
        return _glyphs.Count;
    }

    private static string BuildMixed(int length)
    {
        var chars = new char[length];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = (i % 17) == 0 ? '中' : 'a';
        }
        return new string(chars);
    }

    private static string BuildSpaced(int length)
    {
        var chars = new char[length];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = (i % 9) == 8 ? ' ' : 'a';
        }
        return new string(chars);
    }
}
