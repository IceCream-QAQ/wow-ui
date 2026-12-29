using BenchmarkDotNet.Attributes;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace WowUI.Benchmarks;

/// <summary>Release pressure scenarios separating idle, one-node dirty, and full-style/layout/paint frames.</summary>
[MemoryDiagnoser]
public class FramePipelinePressureBenchmarks : IDisposable
{
    private const int NodeCount = 10_000;
    private NodeArena _arena = null!;
    private NodeId _root;
    private NodeId _target;
    private RenderFramePipeline _pipeline = null!;
    private FlexLayoutEngine _layout = null!;
    private ReactiveScheduler _scheduler = null!;
    private PressureBackend _backend = null!;
    private bool _hover;
    private bool _fullWidth;
    private bool _fullStyleMode;

    [GlobalSetup]
    public void Setup()
    {
        _arena = new NodeArena(NodeCount + 1);
        _root = _arena.CreateNode(ElementTag.Root, "PressureRoot");
        _arena.GetLayoutSpec(_root) = new NodeLayoutSpec { Gap = 1f, Padding = EdgeInsets.All(4f) };
        var cls = CssAtomRegistry.Intern("pressure-frame-node");
        var sheet = new StyleSheetBuilder(0);
        sheet.Rule(cls).Padding(2f).Height(24f).Background(ColorRgba.FromHex("#1677FF"));
        sheet.Rule(cls).When(ElementStateFlags.Hover, r => r.Background(ColorRgba.FromHex("#4096FF")));
        StyleResolver.AddGlobalStyleSheet(_arena, sheet.Build());

        for (var i = 0; i < NodeCount - 1; i++)
        {
            var node = _arena.CreateNode(ElementTag.Div, $"PressureNode{i}");
            _arena.ToggleClass(node, cls, true);
            if (i == NodeCount / 2) _target = node;
            _arena.AppendChild(_root, node);
        }

        _layout = new FlexLayoutEngine();
        _scheduler = new ReactiveScheduler();
        _backend = new PressureBackend();
        _pipeline = new RenderFramePipeline(_arena, _scheduler, _layout, _backend)
        {
            StyleRecalcHook = () =>
            {
                if (_fullStyleMode) StyleResolver.ResolveTree(_arena, _root);
                else StyleResolver.ResolveDirtyTree(_arena, _root);
            }
        };
        _ = _pipeline.TickFrame(_root, 1280f, 16_000f);
    }

    [Benchmark(Description = "Idle no-op frame (10,000 nodes)")]
    public int IdleNoOp10k()
    {
        var frame = _pipeline.TickFrame(_root, 1280f, 16_000f);
        return frame.Skipped ? 1 : 0;
    }

    [Benchmark(Description = "One dirty style frame (10,000 nodes)")]
    public int OneDirtyStyle10k()
    {
        _hover = !_hover;
        _arena.SetStateFlag(_target, ElementStateFlags.Hover, _hover);
        var frame = _pipeline.TickFrame(_root, 1280f, 16_000f);
        return frame.NodesLaidOut;
    }

    [GlobalCleanup]
    public void Cleanup() => Dispose();

    public void Dispose()
    {
        _backend.Dispose();
        GC.SuppressFinalize(this);
    }

    [Benchmark(Description = "Full style/layout/paint frame (10,000 nodes)")]
    public int FullDirty10k()
    {
        _fullStyleMode = true;
        _fullWidth = !_fullWidth;
        _pipeline.RequestFrame();
        var width = _fullWidth ? 1280f : 1284f;
        var frame = _pipeline.TickFrame(_root, width, 16_000f);
        return frame.NodesLaidOut;
    }

    private sealed class PressureBackend : IRenderBackend
    {
        public string BackendName => nameof(PressureBackend);
        public RenderExecutionMode ExecutionMode => RenderExecutionMode.SingleThreaded;
        public void SubmitFrame(DisplayList displayList, float viewportWidth, float viewportHeight, float scaleFactor) { }
        public GpuCacheStats GetCacheStats() => new(BackendName, 0, 0, 0, 0);
        public void Dispose() { }
    }
}
