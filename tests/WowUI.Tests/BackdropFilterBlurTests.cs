extern alias WowUiCompiler;

using System.Numerics;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using WowUI.Compiler.Core;
using WowUI.Core;
using WowUI.DevTools;
using WowUI.DevTools.Protocol;
using WowUI.HotReload;
using WowUI.LanguageServer;
using WowUI.Layout;
using WowUI.Platform.Browser;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Rendering.Gpu;
using WowUI.Rendering.Impeller;
using WowUI.Rendering.Web;
using WowUI.Style;
using Xunit;

using WowUiSourceGenerator = WowUiCompiler::WowUI.Compiler.WowUiSourceGenerator;

namespace WowUI.Tests;

/// <summary>
/// End-to-end verification suite for <c>MOB-10a</c> (<c>backdrop-filter: blur(&lt;px&gt;)</c> / <c>-webkit-backdrop-filter</c>):
/// <c>.wowui</c> compile-time parsing &amp; <c>WOW011</c> diagnostics, reactive <c>style:backdrop-filter</c> bindings,
/// <c>HotReload</c> / <c>DevTools</c> / <c>LSP</c> parity, <see cref="RenderFramePipeline"/> command emission,
/// <see cref="SkiaWasmRenderBackend"/> CPU raster pixel blur &amp; rounded-corner clipping regression,
/// and <see cref="GpuRenderBackend"/> / <see cref="ImpellerRenderBackend"/> multi-pass offscreen blur batch compilation.
/// </summary>
public sealed class BackdropFilterBlurTests
{
    private sealed class InMemoryAdditionalText(string path, string text) : AdditionalText
    {
        private readonly SourceText _sourceText = SourceText.From(text, Encoding.UTF8);
        public override string Path { get; } = path;
        public override SourceText? GetText(CancellationToken cancellationToken = default) => _sourceText;
    }

    private sealed class RecordingBackdropGpuDevice(int physWidth, int physHeight) : IGpuDeviceBackend
    {
        private readonly HashSet<ulong> _textures = [];
        private ulong _nextHandle;

        public string ApiName => "OpenGL ES 3.0";
        public string PlatformLabel => "BackdropBlur-MockGLES3";
        public bool IsLiveHardware => true;
        public bool SupportsFrameCapture => false;

        public int PresentCount { get; private set; }
        public GpuPrimitiveInstance[] LastRootInstances { get; private set; } = [];
        public GpuPrimitiveInstance[] LastOffscreenInstances { get; private set; } = [];
        public GpuDrawBatch[] LastAllBatches { get; private set; } = [];
        public GpuOffscreenLayerPass[] LastOffscreenPasses { get; private set; } = [];
        public int LastRootBatchStart { get; private set; }
        public int LastRootBatchCount { get; private set; }

        public void OnSurfaceChanged(int physicalWidth, int physicalHeight, float scaleFactor, int backingPhysicalWidth = 0, int backingPhysicalHeight = 0)
        {
            _ = (physWidth, physHeight, physicalWidth, physicalHeight, scaleFactor, backingPhysicalWidth, backingPhysicalHeight);
        }

        public void SetPreferUncappedPresent(bool preferUncapped) { }
        public void DetachSurface() { }
        public void AttachOrReattachSurface(in NativeRenderSurface surface) { }
        public void SyncR8Atlas(int width, int height, ReadOnlySpan<byte> fullPixels, int dirtyX, int dirtyY, int dirtyW, int dirtyH, uint version) { }
        public void SyncRgbaAtlas(int width, int height, ReadOnlySpan<byte> fullPixels, int dirtyX, int dirtyY, int dirtyW, int dirtyH, uint version) { }

        public ulong UploadTexture(ulong existingHandle, int width, int height, ReadOnlySpan<byte> premultipliedRgba8888)
        {
            var h = existingHandle != 0UL ? existingHandle : ++_nextHandle;
            _textures.Add(h);
            return h;
        }

        public void ReleaseTexture(ulong textureHandle) => _textures.Remove(textureHandle);

        public bool RenderAndPresent(
            ReadOnlySpan<GpuPrimitiveInstance> rootInstances,
            ReadOnlySpan<GpuDrawBatch> allBatches,
            int rootBatchStart,
            int rootBatchCount,
            ReadOnlySpan<GpuPrimitiveInstance> offscreenInstances,
            ReadOnlySpan<GpuOffscreenLayerPass> offscreenPasses,
            uint clearColorRgba,
            int viewportPhysicalWidth,
            int viewportPhysicalHeight,
            bool captureFrame,
            out FrameCaptureResult capturedFrame)
        {
            _ = (clearColorRgba, viewportPhysicalWidth, viewportPhysicalHeight, captureFrame);
            capturedFrame = default;
            PresentCount++;
            LastRootInstances = rootInstances.ToArray();
            LastOffscreenInstances = offscreenInstances.ToArray();
            LastAllBatches = allBatches.ToArray();
            LastOffscreenPasses = offscreenPasses.ToArray();
            LastRootBatchStart = rootBatchStart;
            LastRootBatchCount = rootBatchCount;
            return true;
        }

        public void TrimMemory() { }
        public void Dispose() => _textures.Clear();
    }

    private sealed class CapturingRenderBackend : IRenderBackend
    {
        public string BackendName => "CapturingTestBackend";
        public RenderExecutionMode ExecutionMode => RenderExecutionMode.SingleThreaded;
        public DisplayList LastDisplayList { get; } = new();
        public int SubmitCount { get; private set; }

        public void SubmitFrame(DisplayList displayList, float viewportWidth, float viewportHeight, float scaleFactor)
        {
            SubmitCount++;
            LastDisplayList.CopyFrom(displayList);
        }

        public GpuCacheStats GetCacheStats() => new(BackendName, 0, 0, 0, 0);
        public void Dispose() { }
    }

    [Fact]
    public void Compiler_SupportsBackdropFilterAndWebkitAlias_CompilesWithRoslyn_AndEmitsWow011ForInvalidValues()
    {
        const string validSource = """
            @namespace Demo.Glass
            <script>
            private readonly Signal<float> _dynamicBlurPx = new(18f);
            private readonly Signal<string> _dynamicFilterCss = new("blur(14px)");
            </script>
            <template>
              <div class="glass-card" style:backdrop-filter={_dynamicFilterCss.Value}>
                <div class="webkit-pill" style:backdropFilter={_dynamicBlurPx.Value} />
                <div class="flat-bar" />
              </div>
            </template>
            <style scoped>
            .glass-card {
              width: 240px;
              height: 120px;
              border-radius: 20px;
              background: rgba(255, 255, 255, 0.55);
              backdrop-filter: blur(18px);
            }
            .webkit-pill {
              width: 120px;
              height: 36px;
              -webkit-backdrop-filter: blur(16px);
            }
            .flat-bar {
              backdrop-filter: none;
            }
            </style>
            """;

        var doc = WowUiParser.Parse("GlassCard.wowui", validSource);
        Assert.Empty(doc.Diagnostics);

        var emitted = WowUiCodeEmitter.EmitComponentCode(doc);
        Assert.Contains(".BackdropBlur(18f)", emitted, StringComparison.Ordinal);
        Assert.Contains(".BackdropBlur(16f)", emitted, StringComparison.Ordinal);
        Assert.Contains(".BackdropFilterNone()", emitted, StringComparison.Ordinal);
        Assert.Contains("__SetStyleBackdropFilter(", emitted, StringComparison.Ordinal);

        // Compile via actual Roslyn WowUiSourceGenerator and verify 0 errors & 0 warnings.
        var generator = new WowUiSourceGenerator();
        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var emptyComp = CSharpCompilation.Create(
            assemblyName: "BackdropFilterGenTestAsm",
            syntaxTrees: [],
            references: GetMetadataReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            additionalTexts: [new InMemoryAdditionalText("GlassCard.wowui", validSource)],
            parseOptions: parseOpts);
        driver.RunGeneratorsAndUpdateCompilation(emptyComp, out var outputComp, out var genDiags);
        Assert.Empty(genDiags);

        var csharpDiags = outputComp.GetDiagnostics()
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .ToArray();
        Assert.Empty(csharpDiags);

        // Invalid static values must emit WOW011 warnings.
        string[] invalidValues =
        [
            "blur(-8px)",
            "blur(50%)",
            "blur()",
            "blur(18)",
            "grayscale(80%)",
            "18px",
            "blur(12px) saturate(150%)"
        ];

        foreach (var bad in invalidValues)
        {
            var badSrc = $$"""
                @namespace Demo.InvalidGlass
                <template><div class="bad" /></template>
                <style scoped>
                .bad { backdrop-filter: {{bad}}; }
                </style>
                """;
            var badDoc = WowUiParser.Parse("BadGlass.wowui", badSrc);
            Assert.Contains(badDoc.Diagnostics, d => d.Code == "WOW011");
        }
    }

    [Fact]
    public void ReactiveInlineBinding_CssVariables_HotReload_DevTools_AndLsp_AlignOnBackdropFilter()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();

        var root = arena.CreateNode(ElementTag.Root, "Root");
        var card = arena.CreateNode(ElementTag.Div, "Card");
        var varCard = arena.CreateNode(ElementTag.Div, "VarCard");
        arena.AppendChild(root, card);
        arena.AppendChild(root, varCard);

        // 1. Reactive inline style:backdrop-filter updates via Signal without triggering Layout dirty flag
        var blurSignal = new Signal<float>(0f);
        var inlineDecl = new StyleDeclaration();
        using var effect = new ReactiveEffect(() =>
        {
            var r = blurSignal.Value;
            inlineDecl.BackdropBlurRadius = r > 0f ? r : 0f;
            StyleResolver.SetInlineStyle(arena, card, inlineDecl);
        });

        Assert.False(StyleResolver.TryGetComputedBackdropBlur(arena, card, out _));
        arena.ClearDirty(card, DirtyFlags.All);

        blurSignal.Value = 22f;
        scheduler.FlushFrame();

        Assert.True(StyleResolver.TryGetComputedBackdropBlur(arena, card, out var resolvedBlur));
        Assert.Equal(22f, resolvedBlur);
        var dirtyAfterBlur = arena.GetDirty(card);
        Assert.True((dirtyAfterBlur & DirtyFlags.Paint) != 0);
        Assert.True((dirtyAfterBlur & DirtyFlags.Layout) == 0, "backdrop-filter mutation must be PaintOnly without forcing layout.");

        blurSignal.Value = 0f;
        scheduler.FlushFrame();
        Assert.False(StyleResolver.TryGetComputedBackdropBlur(arena, card, out _));

        // 2. CSS custom property var(--glass-blur) expansion
        var varCls = CssAtomRegistry.Intern("var-glass");
        arena.ToggleClass(varCard, varCls, true);
        var sb = new StyleSheetBuilder(0);
        sb.Rule(varCls)
          .CustomProperty("--glass-blur", "blur(14px)")
          .VarProperty("backdrop-filter", "var(--glass-blur)");
        StyleResolver.AddGlobalStyleSheet(arena, sb.Build());
        StyleResolver.ResolveTree(arena, root);
        Assert.True(StyleResolver.TryGetComputedBackdropBlur(arena, varCard, out var varBlur));
        Assert.Equal(14f, varBlur);

        // 3. HotReloadStyleEvaluator evaluates both backdrop-filter and -webkit-backdrop-filter
        var theme = ThemeEngine.Resolve(new ThemeConfig());
        const string hrSource = """
            @namespace Demo.HrGlass
            <template><div class="hr-card"><div class="hr-webkit" /></div></template>
            <style scoped>
            .hr-card { backdrop-filter: blur(18px); }
            .hr-webkit { -webkit-backdrop-filter: blur(10px); }
            </style>
            """;
        var hrScope = CssAtomRegistry.Intern("scope:HrGlass");
        var eval = HotReloadStyleEvaluator.EvaluateStyle("HrGlass.wowui", hrSource, hrScope, in theme);
        Assert.True(eval.Succeeded, string.Join("; ", eval.Diagnostics.Select(d => d.Message)));
        Assert.Empty(eval.Diagnostics);

        var hrNode = arena.CreateNode(ElementTag.Div, "HrCard");
        var hrWebkit = arena.CreateNode(ElementTag.Div, "HrWebkit");
        arena.AppendChild(root, hrNode);
        arena.AppendChild(hrNode, hrWebkit);
        arena.ToggleClass(hrNode, CssAtomRegistry.Intern("hr-card"), true);
        arena.ToggleClass(hrWebkit, CssAtomRegistry.Intern("hr-webkit"), true);
        StyleResolver.SetSubtreeScope(arena, hrNode, hrScope);
        HotReloadStyleApplier.ApplySubtree(arena, hrNode, eval.StyleSheet!);

        Assert.True(StyleResolver.TryGetComputedBackdropBlur(arena, hrNode, out var hrBlur1));
        Assert.Equal(18f, hrBlur1);
        Assert.True(StyleResolver.TryGetComputedBackdropBlur(arena, hrWebkit, out var hrBlur2));
        Assert.Equal(10f, hrBlur2);

        // 4. DevToolsAgent live CSS edit parity (applyCssText -> backdrop-filter: blur(26px) & none)
        using var skiaBackend = new SkiaWasmRenderBackend();
        var pipeline = new RenderFramePipeline(arena, scheduler, new FlexLayoutEngine(), skiaBackend);
        var agent = new DevToolsAgent(arena, pipeline, skiaBackend, scheduler, new StyleSheetCache(), () => theme);
        agent.AttachOverlay(root);

        var applyBlur = agent.ExecuteCommand(new DevToolsCommandDto(
            "applyCssText",
            NodeId: hrNode.RawValue,
            CssText: "backdrop-filter: blur(26px);"));
        Assert.True(applyBlur.Success, applyBlur.Message);
        StyleResolver.ResolveNode(arena, hrNode);
        Assert.True(StyleResolver.TryGetComputedBackdropBlur(arena, hrNode, out var dtBlur));
        Assert.Equal(26f, dtBlur);

        var clearBlur = agent.ExecuteCommand(new DevToolsCommandDto(
            "applyCssText",
            NodeId: hrNode.RawValue,
            CssText: "backdrop-filter: none;"));
        Assert.True(clearBlur.Success, clearBlur.Message);
        StyleResolver.ResolveNode(arena, hrNode);
        Assert.False(StyleResolver.TryGetComputedBackdropBlur(arena, hrNode, out _));

        // 5. LSP completion automatically includes backdrop-filter and -webkit-backdrop-filter via CssPropertyCatalog
        var lsp = new WowUiLanguageService();
        lsp.UpdateDocument(
            "file:///BackdropLsp.wowui",
            "<template><div class=\"g\" /></template>\n<style scoped>\n.g { back }\n</style>");
        var completions = lsp.GetCompletions("file:///BackdropLsp.wowui", new LspPosition(2, 9));
        Assert.Contains(completions, c => c.Label == "backdrop-filter");
        Assert.Contains(CssPropertyCatalog.AllSupportedPropertyNames, p => p == "backdrop-filter");
        Assert.Contains(CssPropertyCatalog.AllSupportedPropertyNames, p => p == "-webkit-backdrop-filter");
    }

    [Fact]
    public void RenderFramePipeline_EmitsDrawBackdropBlurRRect_BeforeTranslucentBackground_AndRespectsCornerRadii()
    {
        var arena = new NodeArena();
        var scheduler = new ReactiveScheduler();
        var backend = new CapturingRenderBackend();
        var pipeline = new RenderFramePipeline(arena, scheduler, new FlexLayoutEngine(), backend);

        var root = arena.CreateNode(ElementTag.Root, "Root");
        var backdropBar = arena.CreateNode(ElementTag.Div, "BackdropBar");
        var glassCard = arena.CreateNode(ElementTag.Div, "GlassCard");
        arena.AppendChild(root, backdropBar);
        arena.AppendChild(root, glassCard);

        var rootCls = CssAtomRegistry.Intern("bf-root");
        var barCls = CssAtomRegistry.Intern("bf-bar");
        var glassCls = CssAtomRegistry.Intern("bf-glass");
        arena.ToggleClass(root, rootCls, true);
        arena.ToggleClass(backdropBar, barCls, true);
        arena.ToggleClass(glassCard, glassCls, true);

        var sb = new StyleSheetBuilder(0);
        sb.Rule(rootCls).Width(300f).Height(200f);
        sb.Rule(barCls).Width(300f).Height(60f).Background(ColorRgba.FromHex("#1677FF"));
        sb.Rule(glassCls)
          .Width(180f)
          .Height(80f)
          .BorderRadius(20f, 8f, 20f, 8f)
          .BoxShadow(new BoxShadowLayer(0f, 6f, 16f, 0f, new ColorRgba(0, 0, 0, 80)))
          .BackdropBlur(18f)
          .Background(new ColorRgba(255, 255, 255, 140));
        StyleResolver.AddGlobalStyleSheet(arena, sb.Build());
        StyleResolver.ResolveTree(arena, root);

        var metrics = pipeline.TickFrame(root, 300f, 200f, 1f);
        Assert.False(metrics.Skipped);

        var cmds = backend.LastDisplayList.Commands;
        var shadowIdx = -1;
        var blurIdx = -1;
        var glassBgIdx = -1;
        for (var i = 0; i < cmds.Count; i++)
        {
            var c = cmds[i];
            if (c.Kind == DisplayListCommandKind.DrawBoxShadow && c.Rect.Width == 180f && shadowIdx < 0)
            {
                shadowIdx = i;
            }
            else if (c.Kind == DisplayListCommandKind.DrawBackdropBlurRRect && blurIdx < 0)
            {
                blurIdx = i;
            }
            else if (c.Kind == DisplayListCommandKind.DrawRRect && c.Rect.Width == 180f && c.ColorRgba == new ColorRgba(255, 255, 255, 140).Packed && glassBgIdx < 0)
            {
                glassBgIdx = i;
            }
        }

        Assert.True(shadowIdx >= 0, "Expected outer box-shadow command.");
        Assert.True(blurIdx > shadowIdx, "DrawBackdropBlurRRect must be emitted after outer box-shadow.");
        Assert.True(glassBgIdx > blurIdx, "DrawBackdropBlurRRect must be emitted BEFORE the node's own translucent background fill.");

        var blurCmd = cmds[blurIdx];
        Assert.Equal(18f, blurCmd.BlurRadius);
        Assert.Equal(20f, blurCmd.CornerRadii.ResolveTopLeft(0f));
        Assert.Equal(8f, blurCmd.CornerRadii.ResolveTopRight(0f));
        Assert.Equal(20f, blurCmd.CornerRadii.ResolveBottomRight(0f));
        Assert.Equal(8f, blurCmd.CornerRadii.ResolveBottomLeft(0f));
    }

    [Fact]
    public void SkiaWasmRenderBackend_CpuRaster_BlursHighContrastBackdropSmoothly_AndPreservesPixelsOutsideRoundedCorners()
    {
        const int viewW = 200;
        const int viewH = 160;
        using var skia = new SkiaWasmRenderBackend();
        skia.OnSurfaceChanged(viewW, viewH, 1f);

        static void RecordHighContrastStripes(DisplayList dl)
        {
            dl.Clear();
            dl.ClearColorRgba = 0xFF101218u;
            // Left half: pure saturated Red (#FF0000); Right half: pure saturated Cyan (#00FFFF) meeting at x = 100
            dl.DrawRect(new LayoutRect(20f, 10f, 80f, 140f), 0xFFFF0000u);
            dl.DrawRect(new LayoutRect(100f, 10f, 80f, 140f), 0xFF00FFFFu);
        }

        // 1. Baseline without frosted glass: sharp 1px cliff at x = 99 vs x = 100
        var baselineDl = new DisplayList();
        RecordHighContrastStripes(baselineDl);
        skia.SubmitFrame(baselineDl, viewW, viewH, 1f);

        var sharpLeft = skia.SamplePixelRgba(99, 80);
        var sharpRight = skia.SamplePixelRgba(100, 80);
        Assert.Equal((byte)255, sharpLeft.R);
        Assert.Equal((byte)0, sharpLeft.G);
        Assert.Equal((byte)0, sharpRight.R);
        Assert.Equal((byte)255, sharpRight.G);

        // Record exterior corner reference pixels at (42, 32), (157, 32), (42, 127), (157, 127)
        // which lie INSIDE the card's [40..160, 30..130] bounding box but OUTSIDE its 28px rounded corner arcs!
        var refTopLeftCorner = skia.SamplePixelRgba(42, 32);
        var refTopRightCorner = skia.SamplePixelRgba(157, 32);
        var refBottomLeftCorner = skia.SamplePixelRgba(42, 127);
        var refBottomRightCorner = skia.SamplePixelRgba(157, 127);
        var refOutsideTop = skia.SamplePixelRgba(100, 20);

        // 2. Render frosted glass card [40..160, 30..130] with radius = 28px, blur = 18px, and subtle 15% white tint
        var blurredDl = new DisplayList();
        RecordHighContrastStripes(blurredDl);
        var cardRect = new LayoutRect(40f, 30f, 120f, 100f);
        var cardRadii = CornerRadii.AllFour(28f, 28f, 28f, 28f);
        blurredDl.DrawBackdropBlurRRect(cardRect, cardRadii, blurRadius: 18f);
        blurredDl.DrawRRect(cardRect, 28f, new ColorRgba(255, 255, 255, 38).Packed, cardRadii);
        skia.SubmitFrame(blurredDl, viewW, viewH, 1f);

        // Inside the frosted-glass card across x = 92..108, Red and Cyan must smoothly blend into a monotonic gradient!
        var midLeft = skia.SamplePixelRgba(92, 80);
        var center = skia.SamplePixelRgba(100, 80);
        var midRight = skia.SamplePixelRgba(108, 80);

        Assert.True(center.R > 80 && center.G > 80 && center.B > 80,
            $"Expected smooth Red+Cyan neighborhood blend at glass center, got RGBA({center.R},{center.G},{center.B},{center.A}).");
        Assert.True(midLeft.R > center.R && center.R > midRight.R,
            $"Expected monotonic Red falloff across blurred boundary ({midLeft.R} > {center.R} > {midRight.R}).");
        Assert.True(midLeft.G < center.G && center.G < midRight.G,
            $"Expected monotonic Green/Cyan rise across blurred boundary ({midLeft.G} < {center.G} < {midRight.G}).");

        // Adjacent 1px step across x = 99 -> 100 must be smooth (< 35 instead of the unblurred 255 cliff)
        var blur99 = skia.SamplePixelRgba(99, 80);
        var blur100 = skia.SamplePixelRgba(100, 80);
        Assert.True(Math.Abs(blur99.R - blur100.R) < 35,
            $"Expected smooth 1px transition at x=99..100, got R={blur99.R} vs {blur100.R}.");

        // Pixels outside the card AND pixels in the 4 square corners outside the 28px corner radius arc MUST remain untouched!
        Assert.Equal(refOutsideTop, skia.SamplePixelRgba(100, 20));
        Assert.Equal(refTopLeftCorner, skia.SamplePixelRgba(42, 32));
        Assert.Equal(refTopRightCorner, skia.SamplePixelRgba(157, 32));
        Assert.Equal(refBottomLeftCorner, skia.SamplePixelRgba(42, 127));
        Assert.Equal(refBottomRightCorner, skia.SamplePixelRgba(157, 127));
    }

    [Fact]
    public void GpuAndImpellerBackends_CompileMultiPassDownsampledBackdropBlur_AndSubmitAcrossLiveWebGl2AndHeadlessCleanly()
    {
        const float logicalW = 360f;
        const float logicalH = 640f;
        const float scale = 2f;
        const int physW = 720;
        const int physH = 1280;

        var dl = new DisplayList { ClearColorRgba = 0xFF0F172Au };
        dl.DrawRect(new LayoutRect(0f, 0f, 360f, 220f), 0xFF2563EBu);
        dl.DrawRRect(new LayoutRect(24f, 60f, 140f, 100f), 16f, 0xFFEC4899u);
        dl.DrawText(new LayoutRect(32f, 80f, 200f, 32f), "Backdrop Content", 16f, 0xFFFFFFFFu);

        var glassRect = new LayoutRect(20f, 110f, 320f, 96f);
        var glassRadii = CornerRadii.AllFour(24f, 12f, 24f, 12f);
        dl.DrawBackdropBlurRRect(glassRect, glassRadii, blurRadius: 18f);
        dl.DrawRRect(glassRect, 24f, new ColorRgba(255, 255, 255, 110).Packed, glassRadii);

        // 1. Live hardware mock GPU device verification (verifies GpuBatchCompiler multi-pass downsampled blur + SDF RRect composite)
        var mockDevice = new RecordingBackdropGpuDevice(physW, physH);
        var surface = new NativeRenderSurface
        {
            Kind = NativeRenderSurfaceKind.OpenGles,
            PhysicalWidth = physW,
            PhysicalHeight = physH,
            ScaleFactor = scale
        };
        var textEngine = GpuPlatformFactory.CreateTextEngine(FontRegistryOptions.Default, isHeadless: true, in surface);
        using (var liveGpu = new GpuRenderBackend(mockDevice, textEngine, in surface, RenderExecutionMode.SingleThreaded))
        {
            liveGpu.SubmitFrame(dl, logicalW, logicalH, scale);
            Assert.Equal(1, mockDevice.PresentCount);

            // Expect at least 3 offscreen passes: downsampled capture -> horizontal Gaussian -> vertical Gaussian
            Assert.True(mockDevice.LastOffscreenPasses.Length >= 3,
                $"Expected >= 3 offscreen passes for downsampled separable backdrop blur, got {mockDevice.LastOffscreenPasses.Length}.");

            foreach (var pass in mockDevice.LastOffscreenPasses)
            {
                Assert.True(pass.PhysicalWidth > 0 && pass.PhysicalWidth < physW,
                    $"Expected downsampled offscreen width < {physW}, got {pass.PhysicalWidth}.");
                Assert.True(pass.PhysicalHeight > 0 && pass.PhysicalHeight < physH,
                    $"Expected downsampled offscreen height < {physH}, got {pass.PhysicalHeight}.");
                Assert.True(pass.BatchCount >= 1);
            }

            var finalBlurLayerIdx = mockDevice.LastOffscreenPasses[^1].LayerIndex;

            // Find the composite batch in root batches referencing finalBlurLayerIdx, and verify it precedes the glass card's own SolidRRect tint!
            var compositeBatchOffset = -1;
            var tintBatchOffset = -1;
            GpuPrimitiveInstance compositeInst = default;

            for (var b = 0; b < mockDevice.LastRootBatchCount; b++)
            {
                var batch = mockDevice.LastAllBatches[mockDevice.LastRootBatchStart + b];
                if (batch.TextureKind == GpuBatchTextureKind.OffscreenLayer && batch.OffscreenLayerIndex == finalBlurLayerIdx)
                {
                    compositeBatchOffset = b;
                    Assert.Equal(1, batch.InstanceCount);
                    compositeInst = mockDevice.LastRootInstances[batch.InstanceStart];
                }
                else if (compositeBatchOffset >= 0 && batch.TextureKind == GpuBatchTextureKind.AtlasOnly)
                {
                    for (var k = 0; k < batch.InstanceCount; k++)
                    {
                        var inst = mockDevice.LastRootInstances[batch.InstanceStart + k];
                        if ((GpuPrimitiveKind)(int)MathF.Round(inst.V6.Z) == GpuPrimitiveKind.SolidRRect
                            && inst.V0 == new Vector4(20f, 110f, 320f, 96f))
                        {
                            tintBatchOffset = b;
                        }
                    }
                }
            }

            Assert.True(compositeBatchOffset >= 0, "Expected root composite batch bound to final blurred OffscreenLayer.");
            Assert.True(tintBatchOffset > compositeBatchOffset, "Expected translucent card fill batch after blurred backdrop composite batch.");
            Assert.Equal((float)GpuPrimitiveKind.RgbaTextureQuad, compositeInst.V6.Z);
            Assert.Equal(1f, compositeInst.V6.W); // V6.W == 1f enables analytical 4-corner rounded-box SDF clipping in shader!
            Assert.Equal(new Vector4(24f, 12f, 24f, 12f), compositeInst.V1);
        }

        // 2. BrowserWebGl2GpuDevice end-to-end serialization & submission verification
        var jsHost = new InMemoryBrowserJsHost { SupportsWebGl2 = true };
        var webGlSurface = NativeRenderSurface.CreateWebGl2(jsHost, physW, physH, scale);
        using (var webGlBackend = new GpuRenderBackend(in webGlSurface, new RenderBackendCreationOptions(RenderExecutionMode.SingleThreaded)))
        {
            Assert.True(webGlBackend.IsNativeGpuActive);
            webGlBackend.SubmitFrame(dl, logicalW, logicalH, scale);
            Assert.Equal(1, webGlBackend.CompletedFrames);
            Assert.Equal(1, webGlBackend.GpuPresentedFrames);
        }

        // 3. Headless GpuRenderBackend (SingleThreaded & DualThreadPipelined) and headless ImpellerRenderBackend execute with 0 exceptions
        using (var headlessGpu = new GpuRenderBackend(RenderExecutionMode.SingleThreaded))
        {
            headlessGpu.SubmitFrame(dl, logicalW, logicalH, scale);
            headlessGpu.SetExecutionMode(RenderExecutionMode.DualThreadPipelined);
            headlessGpu.SubmitFrame(dl, logicalW, logicalH, scale);
            headlessGpu.Flush();
            Assert.Equal(2, headlessGpu.CompletedFrames);
        }

        using (var headlessImpeller = new ImpellerRenderBackend(ImpellerGraphicsApi.Vulkan, RenderExecutionMode.SingleThreaded))
        {
            headlessImpeller.SubmitFrame(dl, logicalW, logicalH, scale);
            Assert.Equal(1, headlessImpeller.CompletedFrames);
        }
    }

    private static MetadataReference[] GetMetadataReferences()
    {
        var trusted = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var refs = new List<MetadataReference>(trusted.Length + 8);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in trusted)
        {
            if (seen.Add(path) && File.Exists(path))
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        Type[] anchors =
        [
            typeof(NodeArena),
            typeof(ReactiveScheduler),
            typeof(AliasToken),
            typeof(LayoutStyleTable),
            typeof(DisplayList)
        ];
        foreach (var t in anchors)
        {
            var loc = t.Assembly.Location;
            if (!string.IsNullOrEmpty(loc) && seen.Add(loc) && File.Exists(loc))
            {
                refs.Add(MetadataReference.CreateFromFile(loc));
            }
        }

        return refs.ToArray();
    }
}
