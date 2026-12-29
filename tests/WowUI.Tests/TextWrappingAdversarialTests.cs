using WowUI.Rendering.Abstractions;
using WowUI.Rendering.Gpu;
using Xunit;

namespace WowUI.Tests;

/// <summary>Golden layout snapshots for long and pathological wrapping inputs before any single-pass rewrite.</summary>
public sealed class TextWrappingAdversarialTests
{
    [Fact]
    public void ManagedFallbackTextEngine_AdversarialWrapBaseline_IsStable()
    {
        using var engine = new ManagedFallbackTextEngine(
            new FontRegistryOptions { IncludeSystemDefaultFonts = false },
            isHeadless: true);

        var cases = new[]
        {
            (Name: "latin", Text: new string('a', 4096), Width: 159.59999f, Height: 4233.6f, Baseline: 11.2f, Lines: 216, Min: 34407.168f, Max: 34407.168f),
            (Name: "cjk", Text: new string('中', 4096), Width: 154f, Height: 7310.8003f, Baseline: 11.2f, Lines: 373, Min: 14f, Max: 57344f),
            (Name: "mixed", Text: BuildMixed(), Width: 148.40001f, Height: 4723.6f, Baseline: 11.2f, Lines: 241, Min: 134.40001f, Max: 35756.47f),
            (Name: "spaces", Text: BuildSpaced(), Width: 144.20001f, Height: 4468.8003f, Baseline: 11.2f, Lines: 228, Min: 67.200005f, Max: 32815.016f)
        };

        foreach (var item in cases)
        {
            var metrics = engine.MeasureRichText(item.Text, 14f, 160f, style: null);
            Assert.Equal(item.Lines, metrics.LineCount);
            AssertClose(item.Width, metrics.Width, item.Name, nameof(metrics.Width));
            AssertClose(item.Height, metrics.Height, item.Name, nameof(metrics.Height));
            AssertClose(item.Baseline, metrics.AlphabeticBaseline, item.Name, nameof(metrics.AlphabeticBaseline));
            AssertClose(item.Min, metrics.MinIntrinsicWidth, item.Name, nameof(metrics.MinIntrinsicWidth));
            AssertClose(item.Max, metrics.MaxIntrinsicWidth, item.Name, nameof(metrics.MaxIntrinsicWidth));
        }
    }

    private static void AssertClose(float expected, float actual, string caseName, string metric)
        => Assert.True(
            MathF.Abs(expected - actual) <= 0.01f,
            $"{caseName} {metric}: expected {expected:R}, actual {actual:R}");

    private static string BuildMixed()
    {
        var chars = new char[4096];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = (i % 17) == 0 ? '中' : 'a';
        }
        return new string(chars);
    }

    private static string BuildSpaced()
    {
        var chars = new char[4096];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = (i % 9) == 8 ? ' ' : 'a';
        }
        return new string(chars);
    }
}
