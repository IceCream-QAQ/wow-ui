using BenchmarkDotNet.Attributes;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Rendering.Abstractions;
using WowUI.Rendering.Gpu;
using WowUI.Style;

namespace WowUI.Benchmarks;

/// <summary>
/// Headless GPU batch compiler coverage for SaveLayer decisions, text/image/vector emission,
/// and RepaintBoundary cache hits. <see cref="MemoryDiagnoserAttribute"/> reports managed allocations.
/// </summary>
[MemoryDiagnoser]
public class GpuBatchCompilationBenchmarks : IDisposable
{
    private const int ViewportWidth = 800;
    private const int ViewportHeight = 600;

    private GpuBatchCompiler _compiler = null!;
    private ManagedFallbackTextEngine _textEngine = null!;
    private DisplayList _saveLayerDisplayList = null!;
    private DisplayList _textDisplayList = null!;
    private DisplayList _imageDisplayList = null!;
    private DisplayList _vectorDisplayList = null!;
    private DisplayList _cacheHitDisplayList = null!;
    private GpuBatchCompiler _liveCompiler = null!;
    private BenchmarkGpuDevice _liveDevice = null!;
    private DisplayList _liveSingleImageDisplayList = null!;
    private DisplayList _liveBurstImageDisplayList = null!;
    private bool _disposed;

    /// <summary>Builds deterministic headless display lists and warms all reusable compiler state.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _compiler = new GpuBatchCompiler(new GpuShelfAtlas(), new GpuTextureCache(), new Lock());
        _textEngine = new ManagedFallbackTextEngine(FontRegistryOptions.Default, isHeadless: true);

        _saveLayerDisplayList = new DisplayList();
        _saveLayerDisplayList.PushSaveLayer(new LayoutRect(20f, 20f, 240f, 120f), 0.65f);
        _saveLayerDisplayList.DrawRRect(new LayoutRect(20f, 20f, 160f, 80f), 8f, 0xEF4444FFu);
        _saveLayerDisplayList.DrawRRect(new LayoutRect(80f, 50f, 160f, 80f), 8f, 0x3B82F6FFu);
        _saveLayerDisplayList.PopSaveLayer();

        _textDisplayList = new DisplayList();
        _textDisplayList.DrawText(new LayoutRect(20f, 20f, 500f, 40f), "GPU batch compiler text benchmark", 16f, 0xFFFFFFFFu);

        var imagePixels = new byte[32 * 32 * 4];
        Array.Fill(imagePixels, (byte)200);
        var image = DecodedImage.CreateFromOwnedBuffer(32, 32, imagePixels, isPremultiplied: true);
        _imageDisplayList = new DisplayList();
        _imageDisplayList.DrawImage(new LayoutRect(20f, 20f, 64f, 64f), ImageKey.FromId(0xBEEF), image, ImageFit.Cover, ImageSampling.Linear);

        var pathBuilder = new VectorPathBuilder();
        pathBuilder.MoveTo(2f, 12f);
        pathBuilder.LineTo(10f, 20f);
        pathBuilder.LineTo(22f, 4f);
        pathBuilder.Close();
        var path = new VectorPathLayer(
            pathBuilder.Build(),
            ViewBoxWidth: 24f,
            ViewBoxHeight: 24f,
            FillRgba: 0x22C55EFF,
            UseCurrentColorForFill: false);
        _vectorDisplayList = new DisplayList();
        _vectorDisplayList.DrawPath(new LayoutRect(20f, 20f, 48f, 48f), in path);

        var cachedLayer = new DisplayList();
        cachedLayer.DrawRRect(new LayoutRect(0f, 0f, 160f, 48f), 8f, 0x2563EBFFu);
        cachedLayer.DrawText(new LayoutRect(8f, 8f, 140f, 28f), "cached layer", 14f, 0xFFFFFFFFu);
        _cacheHitDisplayList = new DisplayList();
        _cacheHitDisplayList.RegisterLayer(1u, cachedLayer);
        _cacheHitDisplayList.DrawLayer(new LayoutRect(24f, 24f, 160f, 48f), 1u, 1u);

        var liveImagePixels = new byte[32 * 32 * 4];
        Array.Fill(liveImagePixels, (byte)160);
        var liveImageA = DecodedImage.CreateFromOwnedBuffer(32, 32, liveImagePixels, isPremultiplied: true);
        var liveImageB = DecodedImage.CreateFromOwnedBuffer(32, 32, liveImagePixels, isPremultiplied: true);
        _liveSingleImageDisplayList = new DisplayList();
        _liveSingleImageDisplayList.DrawImage(new LayoutRect(20f, 20f, 64f, 64f), ImageKey.FromId(0xBEEFu), liveImageB);
        _liveBurstImageDisplayList = new DisplayList();
        _liveBurstImageDisplayList.DrawImage(new LayoutRect(20f, 20f, 64f, 64f), ImageKey.FromId(0xA11CEu), liveImageA);
        _liveBurstImageDisplayList.DrawImage(new LayoutRect(100f, 20f, 64f, 64f), ImageKey.FromId(0xBEEFu), liveImageB);
        _liveDevice = new BenchmarkGpuDevice();
        _liveCompiler = new GpuBatchCompiler(
            new GpuShelfAtlas(),
            new GpuTextureCache(maxBytes: 32L * 32L * 4L),
            new Lock());

        Compile(_saveLayerDisplayList);
        Compile(_textDisplayList);
        Compile(_imageDisplayList);
        Compile(_vectorDisplayList);
        Compile(_cacheHitDisplayList);
        CompileLive(_liveBurstImageDisplayList);
        _liveCompiler.ReleaseTransientTextures(_liveDevice);
    }

    /// <summary>Compiles a multi-draw opacity group through the offscreen SaveLayer path.</summary>
    [Benchmark(Description = "GPU batch compile SaveLayer multi-draw")]
    public int CompileSaveLayer() => Compile(_saveLayerDisplayList);

    /// <summary>Compiles a text command through the managed headless typography path.</summary>
    [Benchmark(Description = "GPU batch compile text")]
    public int CompileText() => Compile(_textDisplayList);

    /// <summary>Compiles a cached decoded image command.</summary>
    [Benchmark(Description = "GPU batch compile image cache hit")]
    public int CompileImageCacheHit() => Compile(_imageDisplayList);

    /// <summary>Compiles a vector path command through the analytical mask rasterizer.</summary>
    [Benchmark(Description = "GPU batch compile vector")]
    public int CompileVector() => Compile(_vectorDisplayList);

    /// <summary>Compiles a warmed RepaintBoundary and exercises the fast-blit cache-hit path.</summary>
    [Benchmark(Description = "GPU batch compile RepaintBoundary cache hit")]
    public int CompileRepaintBoundaryCacheHit() => Compile(_cacheHitDisplayList);

    /// <summary>Exercises live-handle upload, one-entry eviction, same-frame transient overflow, and release.</summary>
    [Benchmark(Description = "GPU batch compile live image upload eviction transient")]
    public int CompileLiveImageUploadEvictionTransient()
    {
        var uploadsBefore = _liveDevice.UploadCount;
        CompileLive(_liveSingleImageDisplayList);
        _liveCompiler.ReleaseTransientTextures(_liveDevice);
        CompileLive(_liveBurstImageDisplayList);
        _liveCompiler.ReleaseTransientTextures(_liveDevice);
        return _liveDevice.UploadCount - uploadsBefore;
    }

    [GlobalCleanup]
    public void Cleanup() => Dispose();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _textEngine.Dispose();
        _liveDevice.Dispose();
        GC.SuppressFinalize(this);
    }

    private int Compile(DisplayList displayList)
    {
        _compiler.Compile(
            displayList,
            device: null,
            _textEngine,
            ViewportWidth,
            ViewportHeight,
            scaleX: 1f,
            scaleY: 1f,
            isOnRasterThread: true);
        return _compiler.RootInstances.Length + _compiler.OffscreenPasses.Length;
    }

    private int CompileLive(DisplayList displayList)
    {
        _liveCompiler.Compile(
            displayList,
            _liveDevice,
            _textEngine,
            ViewportWidth,
            ViewportHeight,
            scaleX: 1f,
            scaleY: 1f,
            isOnRasterThread: true);
        return _liveCompiler.RootInstances.Length + _liveCompiler.OffscreenPasses.Length;
    }

    private sealed class BenchmarkGpuDevice : IGpuDeviceBackend
    {
        private ulong _nextTextureHandle;

        public string ApiName => "BenchmarkGpu";
        public string PlatformLabel => "HeadlessLiveTextureCache";
        public bool IsLiveHardware => true;
        public bool SupportsFrameCapture => false;
        public int UploadCount { get; private set; }
        public int ReleaseCount { get; private set; }

        public void OnSurfaceChanged(int physicalWidth, int physicalHeight, float scaleFactor, int backingPhysicalWidth = 0, int backingPhysicalHeight = 0) { }
        public void SetPreferUncappedPresent(bool preferUncapped) { }
        public void DetachSurface() { }
        public void AttachOrReattachSurface(in NativeRenderSurface surface) { }
        public void SyncR8Atlas(int width, int height, ReadOnlySpan<byte> fullPixels, int dirtyX, int dirtyY, int dirtyW, int dirtyH, uint version) { }
        public void SyncRgbaAtlas(int width, int height, ReadOnlySpan<byte> fullPixels, int dirtyX, int dirtyY, int dirtyW, int dirtyH, uint version) { }

        public ulong UploadTexture(ulong existingHandle, int width, int height, ReadOnlySpan<byte> premultipliedRgba8888)
        {
            UploadCount++;
            return existingHandle != 0UL ? existingHandle : ++_nextTextureHandle;
        }

        public void ReleaseTexture(ulong textureHandle) => ReleaseCount++;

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
            capturedFrame = default;
            return true;
        }

        public void TrimMemory() { }
        public void Dispose() { }
    }
}
