using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Rendering.Gpu;
using WowUI.Style;
using Xunit;

namespace WowUI.Tests;

/// <summary>Collection counts are process-wide, so other test collections must not overlap these samples.</summary>
[CollectionDefinition(nameof(AllocationTestGroup), DisableParallelization = true)]
public sealed class AllocationTestGroup { }

/// <summary>Measures synchronous hot paths after setup, cache population and JIT warmup.</summary>
[Collection(nameof(AllocationTestGroup))]
public sealed class PerfZeroAllocTests(ITestOutputHelper output)
{
    private const int Warmup = 128;
    private const int Frames = 200;
    private const int Updates = 5_000;

    /// <summary>Checks both pipeline telemetry and the entire caller-side allocation interval.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TickFrame_SteadyIdleOrStaticRepaint_AllocatesNothing(bool repaint)
    {
        var (arena, root) = CreateTree();
        using var backend = new CountingBackend();
        var pipeline = new RenderFramePipeline(arena, new ReactiveScheduler(), new FlexLayoutEngine(), backend);
        var first = pipeline.TickFrame(root, 800, 600);
        Assert.False(first.Skipped);
        Assert.True(first.DrawCommands >= 2);

        for (var i = 0; i < Warmup; i++)
        {
            if (repaint) pipeline.RequestFrame();
            pipeline.TickFrame(root, 800, 600);
        }

        var submissions = backend.Submissions;
        var commands = backend.Commands;
        var skipped = 0;
        var laidOut = 0;
        long peakFrameBytes = 0;
        long frameBytes = 0;
        var before = Counters.Read();
        for (var i = 0; i < Frames; i++)
        {
            if (repaint) pipeline.RequestFrame();
            var frame = pipeline.TickFrame(root, 800, 600);
            skipped += frame.Skipped ? 1 : 0;
            laidOut += frame.NodesLaidOut;
            peakFrameBytes = Math.Max(peakFrameBytes, frame.ManagedAllocatedBytesDelta);
            frameBytes += frame.ManagedAllocatedBytesDelta;
        }
        var after = Counters.Read();

        output.WriteLine(FormattableString.Invariant(
            $"FrameMetrics: total={frameBytes} B, mean={(double)frameBytes / Frames:R} B/frame, peak={peakFrameBytes} B/frame"));
        AssertSteady(repaint ? "Static repaint" : "Idle", Frames, before, after);
        Assert.Equal(0L, peakFrameBytes);
        Assert.Equal(0L, frameBytes);
        Assert.Equal(0, laidOut);
        Assert.Equal(repaint ? 0 : Frames, skipped);
        Assert.Equal(repaint ? Frames : 0, backend.Submissions - submissions);
        Assert.Equal(repaint ? Frames * first.DrawCommands : 0, backend.Commands - commands);
    }

    /// <summary>Every update must reach a subscribed effect in its own flush.</summary>
    [Fact]
    public void Signal_ChangeAndFlushWithSubscriber_AllocatesNothing()
    {
        var scheduler = new ReactiveScheduler();
        var signal = new Signal<int>(0, scheduler);
        var observed = 0;
        using var effect = new ReactiveEffect(() => observed = signal.Value, scheduler);
        for (var i = 1; i <= Warmup; i++)
        {
            signal.Value = i;
            scheduler.FlushFrame();
        }

        var processed = 0;
        var before = Counters.Read();
        for (var i = 1; i <= Updates; i++)
        {
            signal.Value = Warmup + i;
            processed += scheduler.FlushFrame();
        }
        var after = Counters.Read();

        AssertSteady("Signal + FlushFrame", Updates, before, after);
        Assert.Equal(Updates, processed);
        Assert.Equal(Warmup + Updates, observed);
        Assert.Equal(1, signal.SubscriberCount);
    }

    /// <summary>Repeated headless GPU text compilation reuses typography scratch buffers after warmup.</summary>
    [Fact]
    public void GpuBatchCompiler_TextSteadyState_AllocatesNothing()
    {
        var compiler = new GpuBatchCompiler(new GpuShelfAtlas(), new GpuTextureCache(), new Lock());
        using var textEngine = new ManagedFallbackTextEngine(FontRegistryOptions.Default, isHeadless: true);
        var displayList = new DisplayList();
        displayList.DrawText(new LayoutRect(20f, 20f, 500f, 40f), "GPU batch compiler text benchmark", 16f, 0xFFFFFFFFu);

        for (var i = 0; i < Warmup; i++)
        {
            compiler.Compile(displayList, device: null, textEngine, 800, 600, 1f, 1f, isOnRasterThread: true);
        }

        Assert.True(compiler.RootInstances.Length > 0);
        var before = Counters.Read();
        for (var i = 0; i < Frames; i++)
        {
            compiler.Compile(displayList, device: null, textEngine, 800, 600, 1f, 1f, isOnRasterThread: true);
        }
        var after = Counters.Read();

        AssertSteady("GPU text compilation", Frames, before, after);
    }

    /// <summary>Repeated browser-native GPU text compilation reuses cluster and line scratch buffers after warmup.</summary>
    [Fact]
    public void BrowserCanvasTextEngine_TextSteadyState_AllocatesNothing()
    {
        using var engine = new BrowserCanvasTextEngine(
            new AllocationTypographyBridge(),
            new FontRegistryOptions { IncludeSystemDefaultFonts = false });
        var atlas = new GpuShelfAtlas();
        var glyphs = new List<PositionedGlyphQuad>();
        var decorations = new List<PositionedDecorationRect>();
        const string text = "Browser GPU text benchmark";
        var box = new LayoutRect(0f, 0f, 500f, 40f);

        for (var i = 0; i < Warmup; i++)
        {
            glyphs.Clear();
            decorations.Clear();
            engine.LayoutAndRasterizeParagraph(text, box, 16f, 0xFFFFFFFFu, 1f, null, atlas, glyphs, decorations);
        }

        Assert.NotEmpty(glyphs);
        var before = Counters.Read();
        for (var i = 0; i < Frames; i++)
        {
            glyphs.Clear();
            decorations.Clear();
            engine.LayoutAndRasterizeParagraph(text, box, 16f, 0xFFFFFFFFu, 1f, null, atlas, glyphs, decorations);
        }
        var after = Counters.Read();

        AssertSteady("Browser GPU text compilation", Frames, before, after);
    }

    /// <summary>Repeated style resolution must not dirty the tree or force any new layout work.</summary>
    [Fact]
    public void ResolveTreeAndComputeLayout_CleanTree_AllocateNothing()
    {
        var (arena, root) = CreateTree();
        var layout = new FlexLayoutEngine();
        using var backend = new CountingBackend();
        var pipeline = new RenderFramePipeline(arena, new ReactiveScheduler(), layout, backend);
        Assert.True(pipeline.TickFrame(root, 800, 600).NodesLaidOut > 0);
        for (var i = 0; i < Warmup; i++)
        {
            StyleResolver.ResolveTree(arena, root);
            layout.ComputeLayout(arena, root, 800, 600);
        }
        Assert.Equal(DirtyFlags.None, arena.GetDirty(root));

        var impact = StyleChangeImpact.None;
        var laidOut = 0;
        var before = Counters.Read();
        for (var i = 0; i < Frames; i++)
        {
            impact |= StyleResolver.ResolveTree(arena, root);
        }
        var between = Counters.Read();
        for (var i = 0; i < Frames; i++)
        {
            laidOut += layout.ComputeLayout(arena, root, 800, 600).NodesLaidOut;
        }
        var after = Counters.Read();

        AssertSteady("ResolveTree", Frames, before, between);
        AssertSteady("ComputeLayout", Frames, between, after);
        Assert.Equal(StyleChangeImpact.None, impact);
        Assert.Equal(0, laidOut);
        Assert.Equal(DirtyFlags.None, arena.GetDirty(root));
    }

    /// <summary>Steady-state layout and DisplayList recording with direct and inherited CSS font-weight/line-height must allocate 0 bytes.</summary>
    [Fact]
    public void TickFrame_CssFontWeightAndLineHeightRepaint_AllocatesNothing()
    {
        var arena = new NodeArena();
        var root = arena.CreateNode(ElementTag.Root, "Root");
        var section = arena.CreateNode(ElementTag.Div, "Section");
        var inheritedTitle = arena.CreateNode(ElementTag.Text, "InheritedTitle");
        var directButtonText = arena.CreateNode(ElementTag.Text, "DirectButtonText");
        arena.AppendChild(root, section);
        arena.AppendChild(section, inheritedTitle);
        arena.AppendChild(section, directButtonText);
        arena.SetText(inheritedTitle, "Heading Bold");
        arena.SetText(directButtonText, "Action Semibold");
        arena.ToggleClass(section, CssAtomRegistry.Intern("perf-typo-section"), true);
        arena.ToggleClass(directButtonText, CssAtomRegistry.Intern("perf-typo-btn"), true);

        var builder = new StyleSheetBuilder(scopeId: 0);
        builder.Rule(".perf-typo-section").FlexColumn().FontSize(18f).FontWeight(700).LineHeight(1.6f);
        builder.Rule(".perf-typo-btn").FontSize(14f).FontWeight(600).LineHeight(1.45f);
        StyleResolver.AddGlobalStyleSheet(arena, builder.Build());
        StyleResolver.ResolveTree(arena, root);

        using var backend = new CountingBackend();
        var layout = new FlexLayoutEngine();
        var pipeline = new RenderFramePipeline(arena, new ReactiveScheduler(), layout, backend);
        Assert.False(pipeline.TickFrame(root, 800, 600).Skipped);

        for (var i = 0; i < Warmup; i++)
        {
            arena.MarkDirty(inheritedTitle, DirtyFlags.Layout | DirtyFlags.Paint);
            arena.MarkDirty(directButtonText, DirtyFlags.Layout | DirtyFlags.Paint);
            pipeline.TickFrame(root, 800, 600);
        }

        long frameBytes = 0;
        var before = Counters.Read();
        for (var i = 0; i < Frames; i++)
        {
            arena.MarkDirty(inheritedTitle, DirtyFlags.Layout | DirtyFlags.Paint);
            arena.MarkDirty(directButtonText, DirtyFlags.Layout | DirtyFlags.Paint);
            var frame = pipeline.TickFrame(root, 800, 600);
            frameBytes += frame.ManagedAllocatedBytesDelta;
        }
        var after = Counters.Read();

        AssertSteady("CSS FontWeight + LineHeight layout & repaint", Frames, before, after);
        Assert.Equal(0L, frameBytes);
    }

    private static (NodeArena Arena, NodeId Root) CreateTree()
    {
        var arena = new NodeArena();
        var root = arena.CreateNode(ElementTag.Root, "Root");
        var panel = arena.CreateNode(ElementTag.Div, "Panel");
        var label = arena.CreateNode(ElementTag.Text, "Label");
        arena.AppendChild(root, panel);
        arena.AppendChild(panel, label);
        arena.SetText(label, "Static label");
        arena.ToggleClass(panel, CssAtomRegistry.Intern("perf-panel"), true);
        arena.ToggleClass(label, CssAtomRegistry.Intern("perf-label"), true);
        var builder = new StyleSheetBuilder(scopeId: 0);
        builder.Rule(".perf-panel").Height(64).Padding(8).Background(ColorRgba.FromHex("#1677FF"));
        builder.Rule(".perf-panel > .perf-label").FontSize(18);
        StyleResolver.AddGlobalStyleSheet(arena, builder.Build());
        StyleResolver.ResolveTree(arena, root);
        Assert.Equal(18f, arena.GetVisualStyle(label).FontSize);
        return (arena, root);
    }

    private readonly record struct Counters(long Bytes, int Gen0, int Gen1, int Gen2)
    {
        internal static Counters Read() => new(GC.GetAllocatedBytesForCurrentThread(),
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    }

    private void AssertSteady(string path, int iterations, Counters before, Counters after)
    {
        var bytes = after.Bytes - before.Bytes;
        var gen0 = after.Gen0 - before.Gen0;
        var gen1 = after.Gen1 - before.Gen1;
        var gen2 = after.Gen2 - before.Gen2;
        output.WriteLine(FormattableString.Invariant(
            $"{path}: iterations={iterations}, total={bytes} B, mean={(double)bytes / iterations:R} B/op, Gen0={gen0}, Gen1={gen1}, Gen2={gen2}"));
        Assert.Equal(0L, bytes);
        Assert.Equal(0, gen0);
        Assert.Equal(0, gen1);
        Assert.Equal(0, gen2);
    }

    private sealed class AllocationTypographyBridge : INativeSystemTypographyBridge
    {
        public bool SupportsSystemTypography => true;

        public float MeasureSystemTextAdvance(string text, string fontFamily, float fontSizePx, int fontWeight, bool italic)
            => text.Length * fontSizePx * 0.5f;

        public bool TryGetSystemFontVerticalMetrics(
            string fontFamily,
            float fontSizePx,
            int fontWeight,
            bool italic,
            out float ascentPx,
            out float descentPx,
            out float lineGapPx)
        {
            ascentPx = fontSizePx * 0.8f;
            descentPx = fontSizePx * 0.2f;
            lineGapPx = fontSizePx * 0.1f;
            return true;
        }

        public bool TryRasterizeSystemGlyph(
            string clusterText,
            string fontFamily,
            float fontSizePhysPx,
            int fontWeight,
            bool italic,
            Span<byte> destinationBuffer,
            out WebGl2SystemGlyphMetrics metrics)
        {
            var width = Math.Clamp((int)MathF.Ceiling(fontSizePhysPx * 0.6f), 1, 32);
            var height = Math.Clamp((int)MathF.Ceiling(fontSizePhysPx), 1, 32);
            metrics = new WebGl2SystemGlyphMetrics(width, height, 0f, -height, width, false);
            if (destinationBuffer.Length < width * height)
            {
                return false;
            }

            destinationBuffer[..(width * height)].Fill(255);
            return true;
        }
    }

    // Isolate DisplayList recording from the headless Impeller backend's formatted paragraph cache keys.
    private sealed class CountingBackend : IRenderBackend
    {
        internal int Submissions { get; private set; }
        internal int Commands { get; private set; }
        public string BackendName => nameof(CountingBackend);
        public RenderExecutionMode ExecutionMode => RenderExecutionMode.SingleThreaded;

        public void SubmitFrame(DisplayList displayList, float viewportWidth, float viewportHeight, float scaleFactor)
        {
            Submissions++;
            Commands += displayList.CommandCount;
        }

        public GpuCacheStats GetCacheStats() => new(BackendName, 0, 0, 0, 0);
        public void Dispose() { }
    }
}
