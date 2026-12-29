using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace WowUI.Rendering.Gpu;

/// <summary>
/// Compiles platform-agnostic <see cref="DisplayList"/> IR commands into compact 128-byte
/// <see cref="GpuPrimitiveInstance"/> arrays, state-coalesced <see cref="GpuDrawBatch"/> slices,
/// and on-demand <c>1x</c> RGBA8 <see cref="GpuOffscreenLayerPass"/> compositing passes.
/// Zero LINQ and zero closures on frame hot paths.
/// </summary>
internal sealed class GpuBatchCompiler(GpuShelfAtlas atlas, GpuTextureCache textureCache, Lock typographyLock)
{
    private const int InitialInstanceCapacity = 256;
    private const int InitialBatchCapacity = 16;
    private const int MaxStackDepth = 32;
    private const int MaxLayerRecursionDepth = 16;
    private const ulong SyntheticVectorTextureTag = 0x8000_0000_0000_0000UL;

    private readonly record struct ClipState(
        Vector4 PrimaryAabbPhys,
        int ClipMode,
        Vector4 SecondaryRectPhys,
        Vector4 SecondaryRadiiPhys,
        Vector4 TertiaryDiffRectPhys);

    private readonly record struct BatchStateKey(
        GpuBatchTextureKind TextureKind,
        ulong TextureHandle,
        int OffscreenLayerIndex,
        bool UseNearestSampling,
        int ClipMode,
        Vector4 SecondaryRectPhys,
        Vector4 SecondaryRadiiPhys,
        Vector4 TertiaryDiffRectPhys,
        ImageKey ResidentCacheKey);

    private readonly record struct CachedLayerSubBatch(
        int InstanceOffset,
        int InstanceCount,
        GpuBatchTextureKind TextureKind,
        ulong TextureHandle,
        ImageKey ResidentCacheKey,
        bool UseNearestSampling);

    private sealed class PassAccumulationBuffer
    {
        public readonly List<GpuDrawBatch> Batches = [with(8)];
        public readonly List<ImageKey> BatchResidentKeys = [with(8)];
        public int PhysWidth;
        public int PhysHeight;
        public bool HasOpenBatch;
        public BatchStateKey OpenBatchKey;
        public int OpenBatchStart;
        public int OpenBatchCount;

        public void Reset(int physWidth, int physHeight)
        {
            Batches.Clear();
            BatchResidentKeys.Clear();
            PhysWidth = physWidth;
            PhysHeight = physHeight;
            HasOpenBatch = false;
            OpenBatchKey = default;
            OpenBatchStart = 0;
            OpenBatchCount = 0;
        }
    }

    private sealed class CachedGpuLayer
    {
        public uint Version;
        public DisplayList FrozenIr { get; } = new();
        public GpuPrimitiveInstance[]? CachedLocalInstances;
        public int CachedInstanceCount;
        public CachedLayerSubBatch[]? CachedSubBatches;
        public int CachedSubBatchCount;
        public float BuiltScaleX;
        public float BuiltScaleY;
        public int BuiltR8Width;
        public int BuiltR8Height;
        public uint BuiltR8Epoch;
        public int BuiltRgbaWidth;
        public int BuiltRgbaHeight;
        public uint BuiltRgbaEpoch;
        public bool CanFastBlitInstances;
    }

    private sealed class SaveLayerAnalysis
    {
        public int[] MatchingPopIndices = [];
        public int[] VisibleDrawPrefixes = [];
        public int[] SaveLayerStack = [];
        public int CommandCount;
        public bool IsBuilding;

        public void Reset(int commandCount)
        {
            if (MatchingPopIndices.Length < commandCount)
            {
                MatchingPopIndices = new int[commandCount];
            }
            if (VisibleDrawPrefixes.Length < commandCount + 1)
            {
                VisibleDrawPrefixes = new int[commandCount + 1];
            }
            if (SaveLayerStack.Length < commandCount)
            {
                SaveLayerStack = new int[commandCount];
            }

            CommandCount = commandCount;
            IsBuilding = true;
        }
    }

    private readonly GpuShelfAtlas _atlas = atlas;
    private readonly GpuTextureCache _textureCache = textureCache;
    private readonly Lock _typographyLock = typographyLock;
    private readonly Dictionary<uint, CachedGpuLayer> _layerCache = [];
    private readonly Stack<ClipState[]> _clipStackPool = new(4);
    private readonly Dictionary<DisplayList, SaveLayerAnalysis> _saveLayerAnalyses = [];
    private readonly Stack<SaveLayerAnalysis> _saveLayerAnalysisPool = new(4);
    private readonly Stack<SaveLayerAnalysis> _retiredSaveLayerAnalyses = new(4);
    private readonly List<PositionedGlyphQuad> _glyphScratch = [with(128)];
    private readonly List<PositionedDecorationRect> _decoScratch = [with(16)];
    private readonly List<ulong> _transientTextures = [with(4)];
    private readonly Stack<PassAccumulationBuffer> _passPool = new(4);
    private readonly PassAccumulationBuffer _rootPassBuffer = new();
    private readonly List<GpuDrawBatch> _offscreenBatches = [with(8)];
    private readonly List<GpuOffscreenLayerPass> _offscreenPasses = [with(4)];

    private GpuPrimitiveInstance[] _rootInstances = new GpuPrimitiveInstance[InitialInstanceCapacity];
    private int _rootInstanceCount;

    private GpuPrimitiveInstance[] _offscreenInstances = [];
    private int _offscreenInstanceCount;

    private GpuDrawBatch[] _allBatches = new GpuDrawBatch[InitialBatchCapacity];
    private int _allBatchCount;
    private GpuOffscreenLayerPass[] _offscreenPassArray = [];
    private int _offscreenPassCount;
    private long _displayListCacheHits;
    private long _displayListCacheMisses;

    public ReadOnlySpan<GpuPrimitiveInstance> RootInstances => _rootInstances.AsSpan(0, _rootInstanceCount);
    public ReadOnlySpan<GpuPrimitiveInstance> OffscreenInstances => _offscreenInstances.AsSpan(0, _offscreenInstanceCount);
    public ReadOnlySpan<GpuDrawBatch> AllBatches => _allBatches.AsSpan(0, _allBatchCount);
    public ReadOnlySpan<GpuOffscreenLayerPass> OffscreenPasses => _offscreenPassArray.AsSpan(0, _offscreenPassCount);
    public int RootBatchStart { get; private set; }
    public int RootBatchCount { get; private set; }
    public uint ClearColorRgba { get; private set; }
    public int ViewportPhysicalWidth { get; private set; }
    public int ViewportPhysicalHeight { get; private set; }
    public bool HasCompiledFrame { get; private set; }
    public bool HasTransientTextures => _transientTextures.Count > 0;
    public int CachedLayerCount => _layerCache.Count;
    public long DisplayListCacheHits => Volatile.Read(ref _displayListCacheHits);
    public long DisplayListCacheMisses => Volatile.Read(ref _displayListCacheMisses);
    internal int SaveLayerAnalysisBuildCount { get; private set; }
    internal int SaveLayerAnalysisCommandsScanned { get; private set; }
    internal int SaveLayerAnalysisPoolCount => _saveLayerAnalysisPool.Count;

    /// <summary>Releases any transient oversized textures uploaded during the frame after GPU presentation finishes.</summary>
    public void ReleaseTransientTextures(IGpuDeviceBackend? device)
    {
        if (_transientTextures.Count == 0) return;
        for (var i = 0; i < _transientTextures.Count; i++)
        {
            var handle = _transientTextures[i];
            if (handle != 0UL)
            {
                device?.ReleaseTexture(handle);
            }
        }
        _transientTextures.Clear();
    }

    /// <summary>Invalidates fast-blit instance caches on cached layers while keeping frozen DisplayList IR snapshots intact.</summary>
    public void InvalidateLayerInstanceSnapshots()
    {
        foreach (var layer in _layerCache.Values)
        {
            layer.CanFastBlitInstances = false;
            layer.CachedInstanceCount = 0;
            layer.CachedSubBatchCount = 0;
        }
    }

    /// <summary>Clears cached RepaintBoundary layers and shrinks oversized frame buffers on memory trim.</summary>
    public void ClearCaches(bool trimScratchArrays)
    {
        ResetSaveLayerAnalyses();
        foreach (var layer in _layerCache.Values)
        {
            layer.FrozenIr.Clear();
            layer.FrozenIr.TrimExcess();
            layer.CachedLocalInstances = null;
            layer.CachedSubBatches = null;
            layer.CachedInstanceCount = 0;
            layer.CachedSubBatchCount = 0;
        }
        _layerCache.Clear();
        HasCompiledFrame = false;

        _rootInstanceCount = 0;
        _offscreenInstanceCount = 0;
        _allBatchCount = 0;
        RootBatchStart = 0;
        RootBatchCount = 0;
        _offscreenPassCount = 0;

        if (trimScratchArrays)
        {
            if (_rootInstances.Length > 1024)
            {
                _rootInstances = new GpuPrimitiveInstance[InitialInstanceCapacity];
            }
            if (_offscreenInstances.Length > 256)
            {
                _offscreenInstances = [];
            }
            if (_allBatches.Length > 64)
            {
                _allBatches = new GpuDrawBatch[InitialBatchCapacity];
            }
            _glyphScratch.Clear();
            _glyphScratch.TrimExcess();
            _decoScratch.Clear();
            _decoScratch.TrimExcess();
            _saveLayerAnalysisPool.Clear();
        }
    }

    /// <summary>Compiles <paramref name="frameDisplayList"/> into GPU instances, draw batches, and offscreen passes.</summary>
    public void Compile(
        DisplayList frameDisplayList,
        IGpuDeviceBackend? device,
        IGpuTextEngine textEngine,
        int viewportPhysicalWidth,
        int viewportPhysicalHeight,
        float scaleX,
        float scaleY,
        bool isOnRasterThread)
    {
        ResetSaveLayerAnalyses();
        SaveLayerAnalysisBuildCount = 0;
        SaveLayerAnalysisCommandsScanned = 0;
        _atlas.BeginFrame();
        _textureCache.BeginFrame();

        try
        {
            // If atlas dimensions grew or reset at BeginFrame, invalidate pre-baked UV instance slices on cached layers.
            CheckLayerAtlasCompatibility();

            RetireLayers(frameDisplayList.RetiredLayerIds);

            _rootInstanceCount = 0;
            _offscreenInstanceCount = 0;
            _allBatchCount = 0;
            RootBatchStart = 0;
            RootBatchCount = 0;
            _offscreenPassCount = 0;
            _offscreenBatches.Clear();
            _offscreenPasses.Clear();
            _transientTextures.Clear();

            ClearColorRgba = frameDisplayList.ClearColorRgba;
            ViewportPhysicalWidth = Math.Max(1, viewportPhysicalWidth);
            ViewportPhysicalHeight = Math.Max(1, viewportPhysicalHeight);

            _rootPassBuffer.Reset(
                physWidth: ViewportPhysicalWidth,
                physHeight: ViewportPhysicalHeight);

            var rootTransform = Matrix3x2.CreateScale(scaleX, scaleY);
            var rootClip = new ClipState(
                PrimaryAabbPhys: new Vector4(0f, 0f, ViewportPhysicalWidth, ViewportPhysicalHeight),
                ClipMode: 0,
                SecondaryRectPhys: Vector4.Zero,
                SecondaryRadiiPhys: Vector4.Zero,
                TertiaryDiffRectPhys: Vector4.Zero);

            var nextOffscreenLayerIndex = 0;
            CompileCommandList(
                rootFrameList: frameDisplayList,
                currentList: frameDisplayList,
                device: device,
                textEngine: textEngine,
                targetPass: _rootPassBuffer,
                isOffscreenTarget: false,
                baseTransform: rootTransform,
                baseClip: rootClip,
                inheritedGroupOpacity: 1f,
                scaleX: scaleX,
                scaleY: scaleY,
                isOnRasterThread: isOnRasterThread,
                layerRecursionDepth: 0,
                ref nextOffscreenLayerIndex);

            FlushOpenBatch(_rootPassBuffer);

            var offBatchCount = _offscreenBatches.Count;
            var rootBatchCount = _rootPassBuffer.Batches.Count;
            var totalBatches = offBatchCount + rootBatchCount;
            if (_allBatches.Length < totalBatches)
            {
                _allBatches = new GpuDrawBatch[Math.Max(totalBatches, _allBatches.Length * 2)];
            }

            for (var i = 0; i < offBatchCount; i++)
            {
                _allBatches[i] = _offscreenBatches[i];
            }
            for (var i = 0; i < rootBatchCount; i++)
            {
                _allBatches[offBatchCount + i] = _rootPassBuffer.Batches[i];
            }

            _allBatchCount = totalBatches;
            RootBatchStart = offBatchCount;
            RootBatchCount = rootBatchCount;

            var passCount = _offscreenPasses.Count;
            if (passCount > 0)
            {
                if (_offscreenPassArray.Length < passCount)
                {
                    _offscreenPassArray = new GpuOffscreenLayerPass[Math.Max(passCount, 4)];
                }
                for (var i = 0; i < passCount; i++)
                {
                    _offscreenPassArray[i] = _offscreenPasses[i];
                }
            }
            _offscreenPassCount = passCount;
            HasCompiledFrame = true;
        }
        finally
        {
            RecycleRetiredSaveLayerAnalyses();
            _textureCache.EndFrame();
        }
    }

    private void CompileCommandList(
        DisplayList rootFrameList,
        DisplayList currentList,
        IGpuDeviceBackend? device,
        IGpuTextEngine textEngine,
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        Matrix3x2 baseTransform,
        in ClipState baseClip,
        float inheritedGroupOpacity,
        float scaleX,
        float scaleY,
        bool isOnRasterThread,
        int layerRecursionDepth,
        ref int nextOffscreenLayerIndex)
    {
        Span<Matrix3x2> transformStack = stackalloc Matrix3x2[MaxStackDepth];
        var transformDepth = 0;
        var curTransform = baseTransform;

        // Each active recursive CompileCommandList owns a distinct stack from the per-compiler pool;
        // a shared single stack would corrupt parent clips while compiling nested offscreen ranges.
        var clipStack = RentClipStack();
        var clipDepth = 0;
        var curClip = baseClip;

        Span<float> inlineOpacityStack = stackalloc float[MaxStackDepth];
        var inlineOpacityDepth = 0;
        var curOpacity = inheritedGroupOpacity;

        try
        {
            var commands = currentList.Commands;
            var cmdCount = commands.Count;
            for (var i = 0; i < cmdCount; i++)
            {
                var cmd = commands[i];
                switch (cmd.Kind)
                {
                    case DisplayListCommandKind.PushTransform:
                    {
                        if (transformDepth < MaxStackDepth)
                        {
                            transformStack[transformDepth] = curTransform;
                        }
                        transformDepth++;
                        curTransform = Matrix3x2.CreateTranslation(cmd.Rect.X, cmd.Rect.Y) * curTransform;
                        break;
                    }

                    case DisplayListCommandKind.PushTransformMatrix:
                    {
                        if (transformDepth < MaxStackDepth)
                        {
                            transformStack[transformDepth] = curTransform;
                        }
                        transformDepth++;
                        curTransform = cmd.Transform * curTransform;
                        break;
                    }

                    case DisplayListCommandKind.PopTransform:
                    {
                        if (transformDepth > 0)
                        {
                            transformDepth--;
                            if (transformDepth < MaxStackDepth)
                            {
                                curTransform = transformStack[transformDepth];
                            }
                        }
                        break;
                    }

                    case DisplayListCommandKind.PushClipRect:
                    {
                        if (clipDepth < clipStack.Length)
                        {
                            clipStack[clipDepth] = curClip;
                        }
                        clipDepth++;
                        curClip = ApplyClip(in curClip, cmd.Rect, 0f, cmd.ClipOp, in curTransform);
                        break;
                    }

                    case DisplayListCommandKind.PushClipRRect:
                    {
                        if (clipDepth < clipStack.Length)
                        {
                            clipStack[clipDepth] = curClip;
                        }
                        clipDepth++;
                        curClip = ApplyClip(in curClip, cmd.Rect, MathF.Max(0f, cmd.Radius), cmd.ClipOp, in curTransform);
                        break;
                    }

                    case DisplayListCommandKind.PopClip:
                    {
                        if (clipDepth > 0)
                        {
                            clipDepth--;
                            if (clipDepth < clipStack.Length)
                            {
                                curClip = clipStack[clipDepth];
                            }
                        }
                        break;
                    }

                    case DisplayListCommandKind.PushSaveLayer:
                    {
                        var layerAlpha = Math.Clamp(cmd.Opacity, 0f, 1f);
                        var saveLayerAnalysis = GetSaveLayerAnalysis(rootFrameList, currentList);
                        var matchingPopIdx = saveLayerAnalysis.MatchingPopIndices[i];

                        if (layerAlpha <= 0.001f)
                        {
                            // Completely transparent group: skip straight to matching PopSaveLayer!
                            i = matchingPopIdx;
                            break;
                        }

                        var visibleDrawsInGroup = saveLayerAnalysis.VisibleDrawPrefixes[matchingPopIdx]
                            - saveLayerAnalysis.VisibleDrawPrefixes[i + 1];
                        if (layerAlpha >= 0.999f || visibleDrawsInGroup <= 1)
                        {
                            // Zero-offscreen exact fast path: 0 or 1 draw call inside group cannot self-overlap!
                            if (inlineOpacityDepth < MaxStackDepth)
                            {
                                inlineOpacityStack[inlineOpacityDepth] = curOpacity;
                            }
                            inlineOpacityDepth++;
                            curOpacity *= layerAlpha;
                            break;
                        }

                        // True W3C group opacity across 2+ draws: render [i+1 .. matchingPopIdx-1] into a tight 1x offscreen pass.
                        CompileOffscreenSaveLayerRange(
                            rootFrameList,
                            commands,
                            startIndex: i + 1,
                            endIndexExclusive: matchingPopIdx,
                            saveBoundsLogical: cmd.Rect,
                            layerOpacity: layerAlpha * curOpacity,
                            device: device,
                            textEngine: textEngine,
                            parentPass: targetPass,
                            parentIsOffscreen: isOffscreenTarget,
                            curTransform: in curTransform,
                            curClip: in curClip,
                            scaleX: scaleX,
                            scaleY: scaleY,
                            isOnRasterThread: isOnRasterThread,
                            layerRecursionDepth: layerRecursionDepth,
                            ref nextOffscreenLayerIndex);

                        i = matchingPopIdx;
                        break;
                    }

                    case DisplayListCommandKind.PopSaveLayer:
                    {
                        if (inlineOpacityDepth > 0)
                        {
                            inlineOpacityDepth--;
                            if (inlineOpacityDepth < MaxStackDepth)
                            {
                                curOpacity = inlineOpacityStack[inlineOpacityDepth];
                            }
                        }
                        break;
                    }

                    case DisplayListCommandKind.DrawRect:
                        EmitSolidRRect(targetPass, isOffscreenTarget, cmd.Rect, radius: 0f, default, cmd.ColorRgba, curOpacity, in curTransform, in curClip);
                        break;

                    case DisplayListCommandKind.DrawRRect:
                        EmitSolidRRect(targetPass, isOffscreenTarget, cmd.Rect, cmd.Radius, cmd.CornerRadii, cmd.ColorRgba, curOpacity, in curTransform, in curClip);
                        break;

                    case DisplayListCommandKind.DrawBorderRRect:
                        EmitBorderRRect(targetPass, isOffscreenTarget, in cmd, curOpacity, in curTransform, in curClip);
                        break;

                    case DisplayListCommandKind.DrawLine:
                        EmitLineSegment(targetPass, isOffscreenTarget, in cmd, curOpacity, in curTransform, in curClip);
                        break;

                    case DisplayListCommandKind.DrawBoxShadow:
                        EmitBoxShadow(targetPass, isOffscreenTarget, in cmd, curOpacity, in curTransform, in curClip);
                        break;

                    case DisplayListCommandKind.DrawBackdropBlurRRect:
                        EmitBackdropBlurRRect(targetPass, isOffscreenTarget, in cmd, curOpacity, in curTransform, in curClip, ref nextOffscreenLayerIndex);
                        break;

                    case DisplayListCommandKind.DrawLinearGradientRRect:
                        if (cmd.Gradient is LinearGradientBrush lg)
                        {
                            EmitLinearGradient(targetPass, isOffscreenTarget, cmd.Rect, cmd.Radius, cmd.CornerRadii, lg, curOpacity, in curTransform, in curClip);
                        }
                        break;

                    case DisplayListCommandKind.DrawRadialGradientRRect:
                        if (cmd.Gradient is RadialGradientBrush rg)
                        {
                            EmitRadialGradient(targetPass, isOffscreenTarget, cmd.Rect, cmd.Radius, cmd.CornerRadii, rg, curOpacity, in curTransform, in curClip);
                        }
                        break;

                    case DisplayListCommandKind.DrawImage:
                        EmitImage(rootFrameList, targetPass, isOffscreenTarget, device, in cmd, curOpacity, in curTransform, in curClip, isOnRasterThread);
                        break;

                    case DisplayListCommandKind.DrawPath:
                        EmitVectorPath(targetPass, isOffscreenTarget, device, in cmd, curOpacity, in curTransform, in curClip);
                        break;

                    case DisplayListCommandKind.DrawText:
                        EmitText(targetPass, isOffscreenTarget, textEngine, in cmd, curOpacity, in curTransform, in curClip);
                        break;

                    case DisplayListCommandKind.DrawLayer:
                        if (layerRecursionDepth < MaxLayerRecursionDepth)
                        {
                            EmitRepaintBoundaryLayer(
                                rootFrameList,
                                targetPass,
                                isOffscreenTarget,
                                device,
                                textEngine,
                                in cmd,
                                curOpacity,
                                in curTransform,
                                in curClip,
                                scaleX,
                                scaleY,
                                isOnRasterThread,
                                layerRecursionDepth,
                                ref nextOffscreenLayerIndex);
                        }
                        break;
                }
            }
        }
        finally
        {
            ReturnClipStack(clipStack);
        }
    }

    private void CompileOffscreenSaveLayerRange(
        DisplayList rootFrameList,
        IReadOnlyList<DisplayListCommand> commands,
        int startIndex,
        int endIndexExclusive,
        LayoutRect saveBoundsLogical,
        float layerOpacity,
        IGpuDeviceBackend? device,
        IGpuTextEngine textEngine,
        PassAccumulationBuffer parentPass,
        bool parentIsOffscreen,
        in Matrix3x2 curTransform,
        in ClipState curClip,
        float scaleX,
        float scaleY,
        bool isOnRasterThread,
        int layerRecursionDepth,
        ref int nextOffscreenLayerIndex)
    {
        if (startIndex >= endIndexExclusive || IsClipEmpty(in curClip))
        {
            return;
        }

        // Compute tight physical bounds intersected with active parent clip.
        float minX, minY, maxX, maxY;
        if (saveBoundsLogical.Width > 0f && saveBoundsLogical.Height > 0f)
        {
            TransformRectToPhysAabb(saveBoundsLogical, in curTransform, out minX, out minY, out maxX, out maxY);
            // Allow modest shadow bleed margin around explicit SaveLayer bounds while staying clipped to parent clip.
            var margin = 4f * MathF.Max(scaleX, scaleY);
            minX -= margin;
            minY -= margin;
            maxX += margin;
            maxY += margin;
        }
        else
        {
            minX = curClip.PrimaryAabbPhys.X;
            minY = curClip.PrimaryAabbPhys.Y;
            maxX = curClip.PrimaryAabbPhys.Z;
            maxY = curClip.PrimaryAabbPhys.W;
        }

        var leftPx = (int)MathF.Floor(MathF.Max(minX, curClip.PrimaryAabbPhys.X));
        var topPx = (int)MathF.Floor(MathF.Max(minY, curClip.PrimaryAabbPhys.Y));
        var rightPx = (int)MathF.Ceiling(MathF.Min(maxX, curClip.PrimaryAabbPhys.Z));
        var bottomPx = (int)MathF.Ceiling(MathF.Min(maxY, curClip.PrimaryAabbPhys.W));
        var passW = rightPx - leftPx;
        var passH = bottomPx - topPx;
        if (passW <= 0 || passH <= 0)
        {
            return;
        }

        var layerIndex = nextOffscreenLayerIndex++;
        var offPassBuf = _passPool.Count > 0 ? _passPool.Pop() : new PassAccumulationBuffer();
        offPassBuf.Reset(passW, passH);

        // Build a sub-DisplayList slice for [startIndex .. endIndexExclusive)
        var sliceList = new DisplayList();
        for (var k = startIndex; k < endIndexExclusive; k++)
        {
            CopySingleCommandTo(sliceList, commands[k]);
        }

        var offTransform = curTransform * Matrix3x2.CreateTranslation(-leftPx, -topPx);
        var offClip = new ClipState(
            PrimaryAabbPhys: new Vector4(0f, 0f, passW, passH),
            ClipMode: 0,
            SecondaryRectPhys: Vector4.Zero,
            SecondaryRadiiPhys: Vector4.Zero,
            TertiaryDiffRectPhys: Vector4.Zero);

        try
        {
            CompileCommandList(
                rootFrameList: rootFrameList,
                currentList: sliceList,
                device: device,
                textEngine: textEngine,
                targetPass: offPassBuf,
                isOffscreenTarget: true,
                baseTransform: offTransform,
                baseClip: in offClip,
                inheritedGroupOpacity: 1f,
                scaleX: scaleX,
                scaleY: scaleY,
                isOnRasterThread: isOnRasterThread,
                layerRecursionDepth: layerRecursionDepth,
                ref nextOffscreenLayerIndex);
        }
        finally
        {
            ReleaseSaveLayerAnalysis(sliceList);
        }

        FlushOpenBatch(offPassBuf);
        var childBatchCount = offPassBuf.Batches.Count;
        if (childBatchCount > 0)
        {
            var batchStart = _offscreenBatches.Count;
            for (var b = 0; b < childBatchCount; b++)
            {
                _offscreenBatches.Add(offPassBuf.Batches[b]);
            }
            _offscreenPasses.Add(new GpuOffscreenLayerPass(layerIndex, passW, passH, batchStart, childBatchCount));

            // Composite the completed 1x offscreen layer into parentPass at physical coordinates (leftPx, topPx, passW, passH).
            var alpha = Math.Clamp(layerOpacity, 0f, 1f);
            var inst = new GpuPrimitiveInstance
            {
                V0 = new Vector4(leftPx, topPx, passW, passH),
                V1 = Vector4.Zero,
                V2 = new Vector4(alpha, alpha, alpha, alpha),
                V3 = Vector4.Zero,
                V4 = new Vector4(0f, 0f, 1f, 1f),
                V5 = new Vector4(1f, 0f, 0f, 1f),
                V6 = new Vector4(0f, 0f, (float)GpuPrimitiveKind.RgbaTextureQuad, 0f),
                V7 = curClip.PrimaryAabbPhys
            };

            var batchKey = CreateBatchKey(
                GpuBatchTextureKind.OffscreenLayer,
                textureHandle: 0UL,
                offscreenLayerIndex: layerIndex,
                useNearestSampling: false,
                in curClip);
            AppendInstance(parentPass, parentIsOffscreen, in batchKey, in inst);
        }

        offPassBuf.Batches.Clear();
        _passPool.Push(offPassBuf);
    }

    private void EmitRepaintBoundaryLayer(
        DisplayList rootFrameList,
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        IGpuDeviceBackend? device,
        IGpuTextEngine textEngine,
        in DisplayListCommand cmd,
        float inheritedOpacity,
        in Matrix3x2 curTransform,
        in ClipState curClip,
        float scaleX,
        float scaleY,
        bool isOnRasterThread,
        int layerRecursionDepth,
        ref int nextOffscreenLayerIndex)
    {
        if (IsClipEmpty(in curClip)) return;

        var layerOpacity = Math.Clamp(cmd.Opacity * inheritedOpacity, 0f, 1f);
        if (layerOpacity <= 0.001f) return;

        var hasCached = _layerCache.TryGetValue(cmd.LayerId, out var cached);
        if (hasCached && cached is not null && cached.Version == cmd.LayerVersion)
        {
            _displayListCacheHits++;
        }
        else if (rootFrameList.TryGetLayer(cmd.LayerId, out var liveIr) && liveIr is not null)
        {
            _displayListCacheMisses++;
            if (cached is null)
            {
                cached = new CachedGpuLayer();
                _layerCache[cmd.LayerId] = cached;
            }
            InvalidateSaveLayerAnalyses();
            cached.Version = cmd.LayerVersion;
            cached.FrozenIr.CopyFrom(liveIr);
            cached.CanFastBlitInstances = false;
            cached.CachedInstanceCount = 0;
            cached.CachedSubBatchCount = 0;
        }
        else if (!hasCached || cached is null)
        {
            return;
        }

        var isPureScaleTranslate = curTransform.M12 == 0f
            && curTransform.M21 == 0f
            && MathF.Abs(curTransform.M11 - scaleX) <= 1e-4f
            && MathF.Abs(curTransform.M22 - scaleY) <= 1e-4f;

        float layerTxPhys;
        float layerTyPhys;
        Matrix3x2 childTransform;
        if (isPureScaleTranslate)
        {
            layerTxPhys = MathF.Floor((cmd.Rect.X * curTransform.M11) + curTransform.M31 + 0.5f);
            layerTyPhys = MathF.Floor((cmd.Rect.Y * curTransform.M22) + curTransform.M32 + 0.5f);
            childTransform = new Matrix3x2(scaleX, 0f, 0f, scaleY, layerTxPhys, layerTyPhys);
        }
        else
        {
            layerTxPhys = 0f;
            layerTyPhys = 0f;
            childTransform = Matrix3x2.CreateTranslation(cmd.Rect.X, cmd.Rect.Y) * curTransform;
        }

        // Fast-blit cached local instances (including both R8/RGBA atlas quads and resident cached vector/image textures)
        // when the RepaintBoundary is axis-aligned and opaque so scroll frames execute in O(N) struct copies with zero rasterization!
        if (isPureScaleTranslate
            && layerOpacity >= 0.999f
            && cached.CanFastBlitInstances
            && MathF.Abs(cached.BuiltScaleX - scaleX) <= 1e-4f
            && MathF.Abs(cached.BuiltScaleY - scaleY) <= 1e-4f)
        {
            if (cached.CachedInstanceCount == 0 || cached.CachedSubBatchCount == 0)
            {
                return;
            }

            var requiresLive = device is { IsLiveHardware: true };
            var allResident = cached.CachedLocalInstances is not null && cached.CachedSubBatches is not null;
            if (allResident)
            {
                for (var sb = 0; sb < cached.CachedSubBatchCount; sb++)
                {
                    var sub = cached.CachedSubBatches![sb];
                    if (sub.TextureKind == GpuBatchTextureKind.ExternalImage)
                    {
                        if (sub.ResidentCacheKey.IsNone
                            || !_textureCache.TryGetResident(sub.ResidentCacheKey, requiresLive, out var liveHandle, out _, out _))
                        {
                            allResident = false;
                            break;
                        }

                        if (liveHandle != sub.TextureHandle)
                        {
                            cached.CachedSubBatches[sb] = sub with { TextureHandle = liveHandle };
                        }
                    }
                }
            }

            if (allResident)
            {
                var parentClip = curClip.PrimaryAabbPhys;
                for (var sb = 0; sb < cached.CachedSubBatchCount; sb++)
                {
                    var sub = cached.CachedSubBatches![sb];
                    var batchKey = CreateBatchKey(
                        sub.TextureKind,
                        sub.TextureHandle,
                        offscreenLayerIndex: -1,
                        sub.UseNearestSampling,
                        in curClip,
                        sub.ResidentCacheKey);
                    var src = cached.CachedLocalInstances!.AsSpan(sub.InstanceOffset, sub.InstanceCount);
                    for (var k = 0; k < src.Length; k++)
                    {
                        var inst = src[k];
                        inst.V6.X += layerTxPhys;
                        inst.V6.Y += layerTyPhys;

                        var cL = MathF.Max(parentClip.X, inst.V7.X + layerTxPhys);
                        var cT = MathF.Max(parentClip.Y, inst.V7.Y + layerTyPhys);
                        var cR = MathF.Min(parentClip.Z, inst.V7.Z + layerTxPhys);
                        var cB = MathF.Min(parentClip.W, inst.V7.W + layerTyPhys);
                        if (cR <= cL || cB <= cT) continue;

                        inst.V7 = new Vector4(cL, cT, cR, cB);
                        AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
                    }
                }
                return;
            }

            cached.CanFastBlitInstances = false;
            cached.CachedInstanceCount = 0;
            cached.CachedSubBatchCount = 0;
        }

        // Record layer commands; if eligible (opacity=1, no secondary clip changes inside layer),
        // capture the emitted local instances and sub-batch bindings so subsequent scroll/drag frames fast-blit in O(N) struct copies!
        var canRecordFastSnapshot = !isOffscreenTarget
            && isPureScaleTranslate
            && layerOpacity >= 0.999f
            && !cached.CanFastBlitInstances
            && LayerIsEligibleForFastBlit(cached.FrozenIr);

        if (canRecordFastSnapshot)
        {
            FlushOpenBatch(targetPass);
            var startBatchIdx = targetPass.Batches.Count;
            var startRootIdx = _rootInstanceCount;
            var startOffCount = _offscreenPasses.Count;
            var startTransientCount = _transientTextures.Count;
            var originTransform = Matrix3x2.CreateScale(scaleX, scaleY);
            var unboundedLocalClip = new ClipState(
                PrimaryAabbPhys: new Vector4(-1_000_000f, -1_000_000f, 1_000_000f, 1_000_000f),
                ClipMode: curClip.ClipMode,
                SecondaryRectPhys: curClip.SecondaryRectPhys,
                SecondaryRadiiPhys: curClip.SecondaryRadiiPhys,
                TertiaryDiffRectPhys: curClip.TertiaryDiffRectPhys);

            CompileCommandList(
                rootFrameList: rootFrameList,
                currentList: cached.FrozenIr,
                device: device,
                textEngine: textEngine,
                targetPass: targetPass,
                isOffscreenTarget: false,
                baseTransform: originTransform,
                baseClip: in unboundedLocalClip,
                inheritedGroupOpacity: 1f,
                scaleX: scaleX,
                scaleY: scaleY,
                isOnRasterThread: isOnRasterThread,
                layerRecursionDepth: layerRecursionDepth + 1,
                ref nextOffscreenLayerIndex);

            FlushOpenBatch(targetPass);

            var emitted = _rootInstanceCount - startRootIdx;
            var emittedBatches = targetPass.Batches.Count - startBatchIdx;
            var canCacheSnapshot = _offscreenPasses.Count == startOffCount
                && _transientTextures.Count == startTransientCount
                && emitted >= 0
                && emittedBatches >= 0;

            if (canCacheSnapshot && emittedBatches > 0)
            {
                for (var b = startBatchIdx; b < targetPass.Batches.Count; b++)
                {
                    var batch = targetPass.Batches[b];
                    var resKey = targetPass.BatchResidentKeys[b];
                    if ((int)MathF.Round(batch.Uniforms.Options.X) != curClip.ClipMode
                        || batch.TextureKind == GpuBatchTextureKind.OffscreenLayer
                        || (batch.TextureKind == GpuBatchTextureKind.ExternalImage && resKey.IsNone))
                    {
                        canCacheSnapshot = false;
                        break;
                    }
                }
            }

            if (emitted > 0)
            {
                if (canCacheSnapshot)
                {
                    if (cached.CachedLocalInstances is null || cached.CachedLocalInstances.Length < emitted)
                    {
                        cached.CachedLocalInstances = new GpuPrimitiveInstance[emitted];
                    }
                    _rootInstances.AsSpan(startRootIdx, emitted).CopyTo(cached.CachedLocalInstances);

                    if (cached.CachedSubBatches is null || cached.CachedSubBatches.Length < emittedBatches)
                    {
                        cached.CachedSubBatches = new CachedLayerSubBatch[Math.Max(4, emittedBatches)];
                    }
                    for (var b = 0; b < emittedBatches; b++)
                    {
                        var batch = targetPass.Batches[startBatchIdx + b];
                        var resKey = targetPass.BatchResidentKeys[startBatchIdx + b];
                        cached.CachedSubBatches[b] = new CachedLayerSubBatch(
                            InstanceOffset: batch.InstanceStart - startRootIdx,
                            InstanceCount: batch.InstanceCount,
                            TextureKind: batch.TextureKind,
                            TextureHandle: batch.TextureHandle,
                            ResidentCacheKey: resKey,
                            UseNearestSampling: batch.UseNearestSampling);
                    }
                }

                // Always fix up the in-place instances emitted into _rootInstances by adding (layerTxPhys, layerTyPhys) and parent clip!
                var parentClip = curClip.PrimaryAabbPhys;
                for (var k = startRootIdx; k < _rootInstanceCount; k++)
                {
                    ref var inst = ref _rootInstances[k];
                    inst.V6.X += layerTxPhys;
                    inst.V6.Y += layerTyPhys;
                    inst.V7 = new Vector4(
                        MathF.Max(parentClip.X, inst.V7.X + layerTxPhys),
                        MathF.Max(parentClip.Y, inst.V7.Y + layerTyPhys),
                        MathF.Min(parentClip.Z, inst.V7.Z + layerTxPhys),
                        MathF.Min(parentClip.W, inst.V7.W + layerTyPhys));
                }
            }

            if (canCacheSnapshot)
            {
                cached.CachedInstanceCount = emitted;
                cached.CachedSubBatchCount = emittedBatches;
                cached.BuiltScaleX = scaleX;
                cached.BuiltScaleY = scaleY;
                cached.BuiltR8Width = _atlas.R8Width;
                cached.BuiltR8Height = _atlas.R8Height;
                cached.BuiltR8Epoch = _atlas.R8LayoutEpoch;
                cached.BuiltRgbaWidth = _atlas.RgbaWidth;
                cached.BuiltRgbaHeight = _atlas.RgbaHeight;
                cached.BuiltRgbaEpoch = _atlas.RgbaLayoutEpoch;
                cached.CanFastBlitInstances = true;
            }
            return;
        }

        // General replay path (handles group opacity < 1 via SaveLayer if multi-draw, rotation, images, nested rounded clips).
        var subCommands = cached.FrozenIr.Commands;
        if (layerOpacity < 0.999f
            && GetVisibleDrawCount(rootFrameList, cached.FrozenIr, depth: 0) > 1)
        {
            var layerLogicalRect = new LayoutRect(0f, 0f, cmd.Rect.Width, cmd.Rect.Height);
            CompileOffscreenSaveLayerRange(
                rootFrameList,
                subCommands,
                startIndex: 0,
                endIndexExclusive: subCommands.Count,
                saveBoundsLogical: layerLogicalRect,
                layerOpacity: layerOpacity,
                device: device,
                textEngine: textEngine,
                parentPass: targetPass,
                parentIsOffscreen: isOffscreenTarget,
                curTransform: in childTransform,
                curClip: in curClip,
                scaleX: scaleX,
                scaleY: scaleY,
                isOnRasterThread: isOnRasterThread,
                layerRecursionDepth: layerRecursionDepth + 1,
                ref nextOffscreenLayerIndex);
            return;
        }

        CompileCommandList(
            rootFrameList: rootFrameList,
            currentList: cached.FrozenIr,
            device: device,
            textEngine: textEngine,
            targetPass: targetPass,
            isOffscreenTarget: isOffscreenTarget,
            baseTransform: childTransform,
            baseClip: in curClip,
            inheritedGroupOpacity: layerOpacity,
            scaleX: scaleX,
            scaleY: scaleY,
            isOnRasterThread: isOnRasterThread,
            layerRecursionDepth: layerRecursionDepth + 1,
            ref nextOffscreenLayerIndex);
    }

    private static bool LayerIsEligibleForFastBlit(DisplayList layerIr)
    {
        var cmds = layerIr.Commands;
        for (var i = 0; i < cmds.Count; i++)
        {
            var c = cmds[i];
            switch (c.Kind)
            {
                case DisplayListCommandKind.DrawImage:
                    if (c.Radius > 0f) return false;
                    break;
                case DisplayListCommandKind.DrawLayer:
                case DisplayListCommandKind.PushSaveLayer:
                case DisplayListCommandKind.PushClipRRect:
                case DisplayListCommandKind.DrawBackdropBlurRRect:
                    return false;
                case DisplayListCommandKind.PushClipRect:
                    if (c.ClipOp == ClipOperation.Difference) return false;
                    break;
            }
        }
        return true;
    }

    private void CheckLayerAtlasCompatibility()
    {
        if (_layerCache.Count == 0) return;
        var r8W = _atlas.R8Width;
        var r8H = _atlas.R8Height;
        var r8Epoch = _atlas.R8LayoutEpoch;
        var rgbaW = _atlas.RgbaWidth;
        var rgbaH = _atlas.RgbaHeight;
        var rgbaEpoch = _atlas.RgbaLayoutEpoch;
        foreach (var layer in _layerCache.Values)
        {
            if (layer.CanFastBlitInstances
                && (layer.BuiltR8Epoch != r8Epoch
                    || layer.BuiltRgbaEpoch != rgbaEpoch
                    || (layer.BuiltR8Width != 0 && (layer.BuiltR8Width != r8W || layer.BuiltR8Height != r8H))
                    || (layer.BuiltRgbaWidth != 0 && (layer.BuiltRgbaWidth != rgbaW || layer.BuiltRgbaHeight != rgbaH))))
            {
                layer.CanFastBlitInstances = false;
                layer.CachedInstanceCount = 0;
                layer.CachedSubBatchCount = 0;
            }
        }
    }

    private void RetireLayers(IReadOnlyList<uint> retiredIds)
    {
        for (var i = 0; i < retiredIds.Count; i++)
        {
            if (_layerCache.Remove(retiredIds[i], out var removed))
            {
                removed.FrozenIr.Clear();
                removed.CachedLocalInstances = null;
                removed.CachedSubBatches = null;
            }
        }
    }

    private void EmitSolidRRect(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        LayoutRect rect,
        float radius,
        CornerRadii cornerRadii,
        uint colorRgba,
        float opacity,
        in Matrix3x2 transform,
        in ClipState clip)
    {
        if (rect.Width <= 0f || rect.Height <= 0f || IsClipEmpty(in clip)) return;
        var premul = ToPremulVector4(colorRgba, opacity);
        if (premul.W <= 0.0005f) return;
        if (!IntersectsPrimaryClip(rect, padLocal: 2f, in transform, in clip)) return;

        var inst = new GpuPrimitiveInstance
        {
            V0 = new Vector4(rect.X, rect.Y, rect.Width, rect.Height),
            V1 = ResolveCornerRadii(radius, cornerRadii, rect.Width, rect.Height),
            V2 = premul,
            V3 = Vector4.Zero,
            V4 = Vector4.Zero,
            V5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22),
            V6 = new Vector4(transform.M31, transform.M32, (float)GpuPrimitiveKind.SolidRRect, 0f),
            V7 = clip.PrimaryAabbPhys
        };

        var batchKey = CreateBatchKey(GpuBatchTextureKind.AtlasOnly, 0UL, -1, useNearestSampling: false, in clip);
        AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
    }

    private void EmitBorderRRect(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        in DisplayListCommand cmd,
        float opacity,
        in Matrix3x2 transform,
        in ClipState clip)
    {
        if (cmd.BorderStyle == CssBorderStyle.None
            || cmd.Rect.Width <= 0f
            || cmd.Rect.Height <= 0f
            || IsClipEmpty(in clip))
        {
            return;
        }

        var premul = ToPremulVector4(cmd.ColorRgba, opacity);
        if (premul.W <= 0.0005f) return;

        var strokeW = MathF.Max(1f, cmd.StrokeWidth);
        if (!IntersectsPrimaryClip(cmd.Rect, padLocal: strokeW + 2f, in transform, in clip)) return;

        var dashPeriod = cmd.BorderStyle == CssBorderStyle.Dotted
            ? MathF.Max(2.2f, strokeW * 2.2f)
            : MathF.Max(5f, strokeW * 5f);

        var inst = new GpuPrimitiveInstance
        {
            V0 = new Vector4(cmd.Rect.X, cmd.Rect.Y, cmd.Rect.Width, cmd.Rect.Height),
            V1 = ResolveCornerRadii(cmd.Radius, cmd.CornerRadii, cmd.Rect.Width, cmd.Rect.Height),
            V2 = premul,
            V3 = Vector4.Zero,
            V4 = new Vector4(strokeW, (float)cmd.BorderStyle, dashPeriod, 0f),
            V5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22),
            V6 = new Vector4(transform.M31, transform.M32, (float)GpuPrimitiveKind.BorderRRect, 0f),
            V7 = clip.PrimaryAabbPhys
        };

        var batchKey = CreateBatchKey(GpuBatchTextureKind.AtlasOnly, 0UL, -1, useNearestSampling: false, in clip);
        AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
    }

    private void EmitLineSegment(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        in DisplayListCommand cmd,
        float opacity,
        in Matrix3x2 transform,
        in ClipState clip)
    {
        if (cmd.BorderStyle == CssBorderStyle.None || IsClipEmpty(in clip)) return;

        var premul = ToPremulVector4(cmd.ColorRgba, opacity);
        if (premul.W <= 0.0005f) return;

        var x1 = cmd.Rect.X;
        var y1 = cmd.Rect.Y;
        var x2 = x1 + cmd.Rect.Width;
        var y2 = y1 + cmd.Rect.Height;

        float xA, yA, xB, yB;
        if (x1 <= x2)
        {
            xA = x1; yA = y1;
            xB = x2; yB = y2;
        }
        else
        {
            xA = x2; yA = y2;
            xB = x1; yB = y1;
        }

        var bbox = new LayoutRect(xA, MathF.Min(yA, yB), xB - xA, MathF.Abs(yB - yA));
        var strokeW = MathF.Max(1f, cmd.StrokeWidth);
        if (!IntersectsPrimaryClip(bbox, padLocal: strokeW + 2f, in transform, in clip)) return;

        var dashPeriod = cmd.BorderStyle == CssBorderStyle.Dotted
            ? MathF.Max(2.2f, strokeW * 2.2f)
            : MathF.Max(5f, strokeW * 5f);

        var inst = new GpuPrimitiveInstance
        {
            V0 = new Vector4(bbox.X, bbox.Y, bbox.Width, bbox.Height),
            V1 = Vector4.Zero,
            V2 = premul,
            V3 = Vector4.Zero,
            V4 = new Vector4(strokeW, (float)cmd.BorderStyle, dashPeriod, yB - yA),
            V5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22),
            V6 = new Vector4(transform.M31, transform.M32, (float)GpuPrimitiveKind.LineSegment, 0f),
            V7 = clip.PrimaryAabbPhys
        };

        var batchKey = CreateBatchKey(GpuBatchTextureKind.AtlasOnly, 0UL, -1, useNearestSampling: false, in clip);
        AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
    }

    private void EmitBoxShadow(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        in DisplayListCommand cmd,
        float opacity,
        in Matrix3x2 transform,
        in ClipState clip)
    {
        var shadow = cmd.BoxShadow;
        if (!shadow.IsVisible || cmd.Rect.Width <= 0f || cmd.Rect.Height <= 0f || IsClipEmpty(in clip))
        {
            return;
        }

        if (!shadow.Inset)
        {
            if (cmd.Rect.Width + (shadow.SpreadRadius * 2f) <= 0f
                || cmd.Rect.Height + (shadow.SpreadRadius * 2f) <= 0f)
            {
                return;
            }
        }

        var premul = ToPremulVector4(shadow.ColorRgba, opacity);
        if (premul.W <= 0.0005f) return;

        var elemRadius = MathF.Max(0f, cmd.Radius);
        var sigma = MathF.Max(0f, shadow.BlurRadius) * 0.5f;
        var cullPad = shadow.Inset
            ? 2f
            : ((sigma * 3.5f) + MathF.Max(0f, shadow.SpreadRadius) + MathF.Abs(shadow.OffsetX) + MathF.Abs(shadow.OffsetY) + 4f);
        if (!IntersectsPrimaryClip(cmd.Rect, cullPad, in transform, in clip)) return;

        var adjustedRadius = !shadow.Inset
            ? BoxShadowEffect.ComputeSpreadCornerRadius(elemRadius, shadow.SpreadRadius)
            : (shadow.SpreadRadius >= 0f
                ? (elemRadius > 0f ? MathF.Max(0f, elemRadius - shadow.SpreadRadius) : 0f)
                : BoxShadowEffect.ComputeSpreadCornerRadius(elemRadius, -shadow.SpreadRadius));

        var inst = new GpuPrimitiveInstance
        {
            V0 = new Vector4(cmd.Rect.X, cmd.Rect.Y, cmd.Rect.Width, cmd.Rect.Height),
            V1 = ResolveCornerRadii(cmd.Radius, cmd.CornerRadii, cmd.Rect.Width, cmd.Rect.Height),
            V2 = premul,
            V3 = new Vector4(shadow.OffsetX, shadow.OffsetY, adjustedRadius, 0f),
            V4 = new Vector4(sigma, shadow.SpreadRadius, shadow.Inset ? 1f : 0f, elemRadius),
            V5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22),
            V6 = new Vector4(transform.M31, transform.M32, (float)GpuPrimitiveKind.BoxShadowRRect, 0f),
            V7 = clip.PrimaryAabbPhys
        };

        var batchKey = CreateBatchKey(GpuBatchTextureKind.AtlasOnly, 0UL, -1, useNearestSampling: false, in clip);
        AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
    }

    private void EmitBackdropBlurRRect(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        in DisplayListCommand cmd,
        float inheritedOpacity,
        in Matrix3x2 curTransform,
        in ClipState curClip,
        ref int nextOffscreenLayerIndex)
    {
        var effectiveOpacity = Math.Clamp(cmd.Opacity * inheritedOpacity, 0f, 1f);
        if (cmd.BlurRadius <= 0.05f
            || cmd.Rect.Width <= 0f
            || cmd.Rect.Height <= 0f
            || effectiveOpacity <= 0.001f
            || IsClipEmpty(in curClip))
        {
            return;
        }

        TransformRectToPhysAabb(cmd.Rect, in curTransform, out var cardMinX, out var cardMinY, out var cardMaxX, out var cardMaxY);
        var visLeft = MathF.Max(0f, MathF.Max(cardMinX, curClip.PrimaryAabbPhys.X));
        var visTop = MathF.Max(0f, MathF.Max(cardMinY, curClip.PrimaryAabbPhys.Y));
        var visRight = MathF.Min(targetPass.PhysWidth, MathF.Min(cardMaxX, curClip.PrimaryAabbPhys.Z));
        var visBottom = MathF.Min(targetPass.PhysHeight, MathF.Min(cardMaxY, curClip.PrimaryAabbPhys.W));
        if (visRight <= visLeft || visBottom <= visTop)
        {
            return;
        }

        var sx = MathF.Sqrt((curTransform.M11 * curTransform.M11) + (curTransform.M12 * curTransform.M12));
        var sy = MathF.Sqrt((curTransform.M21 * curTransform.M21) + (curTransform.M22 * curTransform.M22));
        var avgScale = MathF.Max(0.5f, 0.5f * (sx + sy));
        var sigmaPhys = cmd.BlurRadius * avgScale;
        if (sigmaPhys <= 0.1f)
        {
            return;
        }

        var capDownsample = sigmaPhys <= 2.5f ? 1 : (sigmaPhys <= 6.5f ? 2 : 4);
        var haloPx = MathF.Ceiling(MathF.Min(sigmaPhys * 2.5f, 256f));
        var rawLeft = Math.Max(0, (int)MathF.Floor(MathF.Min(cardMinX, visLeft) - haloPx));
        var rawTop = Math.Max(0, (int)MathF.Floor(MathF.Min(cardMinY, visTop) - haloPx));
        var rawRight = Math.Min(targetPass.PhysWidth, (int)MathF.Ceiling(MathF.Max(cardMaxX, visRight) + haloPx));
        var rawBottom = Math.Min(targetPass.PhysHeight, (int)MathF.Ceiling(MathF.Max(cardMaxY, visBottom) + haloPx));
        var rawW = rawRight - rawLeft;
        var rawH = rawBottom - rawTop;
        if (rawW <= 0 || rawH <= 0)
        {
            return;
        }

        var dsW = Math.Max(1, (int)MathF.Ceiling(rawW / (float)capDownsample));
        var dsH = Math.Max(1, (int)MathF.Ceiling(rawH / (float)capDownsample));
        var scaleDownX = dsW / (float)rawW;
        var scaleDownY = dsH / (float)rawH;
        var avgScaleDown = 0.5f * (scaleDownX + scaleDownY);

        FlushOpenBatch(targetPass);
        var priorBatchCount = targetPass.Batches.Count;

        var capPassBuf = _passPool.Count > 0 ? _passPool.Pop() : new PassAccumulationBuffer();
        capPassBuf.Reset(dsW, dsH);

        // 1. Seed backdrop capture offscreen layer with root ClearColorRgba when capturing from root framebuffer.
        if (!isOffscreenTarget && (ClearColorRgba >> 24) != 0)
        {
            var clearPremul = ToPremulVector4(ClearColorRgba, 1f);
            var clearInst = new GpuPrimitiveInstance
            {
                V0 = new Vector4(0f, 0f, dsW, dsH),
                V1 = Vector4.Zero,
                V2 = clearPremul,
                V3 = Vector4.Zero,
                V4 = Vector4.Zero,
                V5 = new Vector4(1f, 0f, 0f, 1f),
                V6 = new Vector4(0f, 0f, (float)GpuPrimitiveKind.SolidRRect, 0f),
                V7 = new Vector4(0f, 0f, dsW, dsH)
            };
            var clearClip = new ClipState(new Vector4(0f, 0f, dsW, dsH), 0, Vector4.Zero, Vector4.Zero, Vector4.Zero);
            var clearKey = CreateBatchKey(GpuBatchTextureKind.AtlasOnly, 0UL, -1, useNearestSampling: false, in clearClip);
            AppendInstance(capPassBuf, isOffscreenTarget: true, in clearKey, in clearInst);
        }

        // 2. Re-emit intersecting already-recorded backdrop instances from targetPass into downsampled capture pass.
        for (var b = 0; b < priorBatchCount; b++)
        {
            var srcBatch = targetPass.Batches[b];
            if (srcBatch.InstanceCount <= 0 || srcBatch.InstanceStart < 0)
            {
                continue;
            }

            var clipMode = (int)MathF.Round(srcBatch.Uniforms.Options.X);
            var secRect = srcBatch.Uniforms.SecondaryClipRect;
            if (clipMode == 1
                && (secRect.X + secRect.Z <= rawLeft
                    || secRect.X >= rawRight
                    || secRect.Y + secRect.W <= rawTop
                    || secRect.Y >= rawBottom))
            {
                continue;
            }

            var dsSecRect = clipMode != 0
                ? new Vector4(
                    (secRect.X - rawLeft) * scaleDownX,
                    (secRect.Y - rawTop) * scaleDownY,
                    secRect.Z * scaleDownX,
                    secRect.W * scaleDownY)
                : Vector4.Zero;
            var dsSecRadii = clipMode != 0 ? srcBatch.Uniforms.SecondaryClipRadii * avgScaleDown : Vector4.Zero;
            var tert = srcBatch.Uniforms.TertiaryDiffRect;
            var dsTertRect = tert.Z > 0f && tert.W > 0f
                ? new Vector4(
                    (tert.X - rawLeft) * scaleDownX,
                    (tert.Y - rawTop) * scaleDownY,
                    tert.Z * scaleDownX,
                    tert.W * scaleDownY)
                : Vector4.Zero;

            var residentKey = b < targetPass.BatchResidentKeys.Count ? targetPass.BatchResidentKeys[b] : default;
            var capBatchKey = new BatchStateKey(
                TextureKind: srcBatch.TextureKind,
                TextureHandle: srcBatch.TextureHandle,
                OffscreenLayerIndex: srcBatch.OffscreenLayerIndex,
                UseNearestSampling: srcBatch.UseNearestSampling,
                ClipMode: clipMode,
                SecondaryRectPhys: dsSecRect,
                SecondaryRadiiPhys: dsSecRadii,
                TertiaryDiffRectPhys: dsTertRect,
                ResidentCacheKey: residentKey);

            for (var k = 0; k < srcBatch.InstanceCount; k++)
            {
                var srcIdx = srcBatch.InstanceStart + k;
                var inst = isOffscreenTarget ? _offscreenInstances[srcIdx] : _rootInstances[srcIdx];
                if (inst.V7.Z <= rawLeft || inst.V7.X >= rawRight || inst.V7.W <= rawTop || inst.V7.Y >= rawBottom)
                {
                    continue;
                }

                ComputeInstancePhysBounds(in inst, out var pMinX, out var pMinY, out var pMaxX, out var pMaxY);
                if (pMaxX <= rawLeft || pMinX >= rawRight || pMaxY <= rawTop || pMinY >= rawBottom)
                {
                    continue;
                }

                var cL = MathF.Max(0f, (inst.V7.X - rawLeft) * scaleDownX);
                var cT = MathF.Max(0f, (inst.V7.Y - rawTop) * scaleDownY);
                var cR = MathF.Min(dsW, (inst.V7.Z - rawLeft) * scaleDownX);
                var cB = MathF.Min(dsH, (inst.V7.W - rawTop) * scaleDownY);
                if (cR <= cL || cB <= cT)
                {
                    continue;
                }

                var dsInst = inst;
                dsInst.V5 = new Vector4(
                    inst.V5.X * scaleDownX,
                    inst.V5.Y * scaleDownY,
                    inst.V5.Z * scaleDownX,
                    inst.V5.W * scaleDownY);
                dsInst.V6 = new Vector4(
                    (inst.V6.X - rawLeft) * scaleDownX,
                    (inst.V6.Y - rawTop) * scaleDownY,
                    inst.V6.Z,
                    inst.V6.W);
                dsInst.V7 = new Vector4(cL, cT, cR, cB);
                AppendInstance(capPassBuf, isOffscreenTarget: true, in capBatchKey, in dsInst);
            }
        }

        FlushOpenBatch(capPassBuf);
        if (capPassBuf.Batches.Count == 0)
        {
            _passPool.Push(capPassBuf);
            return;
        }

        var curLayerIdx = CommitOffscreenPassBuffer(capPassBuf, dsW, dsH, ref nextOffscreenLayerIndex);
        _passPool.Push(capPassBuf);

        var curW = dsW;
        var curH = dsH;
        var curSigmaX = sigmaPhys * scaleDownX;
        var curSigmaY = sigmaPhys * scaleDownY;

        // 3. Progressive 2x box-bilinear pyramid downsample for large blur radii to eliminate aliasing & keep kernel compact.
        while ((curSigmaX > 4.25f || curSigmaY > 4.25f) && (curW > 2 || curH > 2))
        {
            var nextW = Math.Max(1, (curW + 1) / 2);
            var nextH = Math.Max(1, (curH + 1) / 2);
            if (nextW == curW && nextH == curH)
            {
                break;
            }

            curLayerIdx = EmitBilinearDownsampleOffscreenPass(curLayerIdx, curW, curH, nextW, nextH, ref nextOffscreenLayerIndex);
            curSigmaX *= (float)nextW / curW;
            curSigmaY *= (float)nextH / curH;
            curW = nextW;
            curH = nextH;
        }

        // 4. Separable Horizontal + Vertical bilinear-optimized Gaussian blur passes.
        var hBlurredLayerIdx = EmitSeparableBlurOffscreenPass(curLayerIdx, curW, curH, curSigmaX, horizontal: true, ref nextOffscreenLayerIndex);
        var blurredLayerIdx = EmitSeparableBlurOffscreenPass(hBlurredLayerIdx, curW, curH, curSigmaY, horizontal: false, ref nextOffscreenLayerIndex);

        // 5. Composite blurred backdrop back onto targetPass with analytical 4-corner rounded-box SDF clipping (V6.W = 1f).
        float pX0, pY0, pX1, pY1;
        if (MathF.Abs(curTransform.M12) <= 1e-5f && MathF.Abs(curTransform.M21) <= 1e-5f)
        {
            pX0 = (cmd.Rect.X * curTransform.M11) + curTransform.M31;
            pY0 = (cmd.Rect.Y * curTransform.M22) + curTransform.M32;
            pX1 = ((cmd.Rect.X + cmd.Rect.Width) * curTransform.M11) + curTransform.M31;
            pY1 = ((cmd.Rect.Y + cmd.Rect.Height) * curTransform.M22) + curTransform.M32;
        }
        else
        {
            pX0 = cardMinX;
            pY0 = cardMinY;
            pX1 = cardMaxX;
            pY1 = cardMaxY;
        }

        var u0 = (pX0 - rawLeft) / rawW;
        var v0 = (pY0 - rawTop) / rawH;
        var u1 = (pX1 - rawLeft) / rawW;
        var v1 = (pY1 - rawTop) / rawH;

        var compositeInst = new GpuPrimitiveInstance
        {
            V0 = new Vector4(cmd.Rect.X, cmd.Rect.Y, cmd.Rect.Width, cmd.Rect.Height),
            V1 = ResolveCornerRadii(cmd.Radius, cmd.CornerRadii, cmd.Rect.Width, cmd.Rect.Height),
            V2 = new Vector4(effectiveOpacity, effectiveOpacity, effectiveOpacity, effectiveOpacity),
            V3 = Vector4.Zero,
            V4 = new Vector4(u0, v0, u1, v1),
            V5 = new Vector4(curTransform.M11, curTransform.M12, curTransform.M21, curTransform.M22),
            V6 = new Vector4(curTransform.M31, curTransform.M32, (float)GpuPrimitiveKind.RgbaTextureQuad, 1f),
            V7 = curClip.PrimaryAabbPhys
        };

        var compositeKey = CreateBatchKey(
            GpuBatchTextureKind.OffscreenLayer,
            textureHandle: 0UL,
            offscreenLayerIndex: blurredLayerIdx,
            useNearestSampling: false,
            in curClip);
        AppendInstance(targetPass, isOffscreenTarget, in compositeKey, in compositeInst);
    }

    private int CommitOffscreenPassBuffer(PassAccumulationBuffer offPassBuf, int physW, int physH, ref int nextOffscreenLayerIndex)
    {
        var layerIndex = nextOffscreenLayerIndex++;
        var batchStart = _offscreenBatches.Count;
        var count = offPassBuf.Batches.Count;
        for (var i = 0; i < count; i++)
        {
            _offscreenBatches.Add(offPassBuf.Batches[i]);
        }
        _offscreenPasses.Add(new GpuOffscreenLayerPass(layerIndex, physW, physH, batchStart, count));
        offPassBuf.Batches.Clear();
        offPassBuf.BatchResidentKeys.Clear();
        return layerIndex;
    }

    private int EmitBilinearDownsampleOffscreenPass(
        int srcLayerIdx,
        int srcW,
        int srcH,
        int dstW,
        int dstH,
        ref int nextOffscreenLayerIndex)
    {
        var passBuf = _passPool.Count > 0 ? _passPool.Pop() : new PassAccumulationBuffer();
        passBuf.Reset(dstW, dstH);

        var clip = new ClipState(new Vector4(0f, 0f, dstW, dstH), 0, Vector4.Zero, Vector4.Zero, Vector4.Zero);
        var key = CreateBatchKey(GpuBatchTextureKind.OffscreenLayer, 0UL, srcLayerIdx, useNearestSampling: false, in clip);

        var du = 0.25f / Math.Max(1, srcW);
        var dv = 0.25f / Math.Max(1, srcH);
        Span<Vector2> offsets = stackalloc Vector2[4]
        {
            new(-du, -dv),
            new(du, -dv),
            new(-du, dv),
            new(du, dv)
        };

        for (var t = 0; t < 4; t++)
        {
            var alpha = 1f / (t + 1);
            var off = offsets[t];
            var inst = new GpuPrimitiveInstance
            {
                V0 = new Vector4(0f, 0f, dstW, dstH),
                V1 = Vector4.Zero,
                V2 = new Vector4(alpha, alpha, alpha, alpha),
                V3 = Vector4.Zero,
                V4 = new Vector4(off.X, off.Y, 1f + off.X, 1f + off.Y),
                V5 = new Vector4(1f, 0f, 0f, 1f),
                V6 = new Vector4(0f, 0f, (float)GpuPrimitiveKind.RgbaTextureQuad, 0f),
                V7 = new Vector4(0f, 0f, dstW, dstH)
            };
            AppendInstance(passBuf, isOffscreenTarget: true, in key, in inst);
        }

        FlushOpenBatch(passBuf);
        var outIdx = CommitOffscreenPassBuffer(passBuf, dstW, dstH, ref nextOffscreenLayerIndex);
        _passPool.Push(passBuf);
        return outIdx;
    }

    private int EmitSeparableBlurOffscreenPass(
        int srcLayerIdx,
        int width,
        int height,
        float sigmaTexels,
        bool horizontal,
        ref int nextOffscreenLayerIndex)
    {
        var passBuf = _passPool.Count > 0 ? _passPool.Pop() : new PassAccumulationBuffer();
        passBuf.Reset(width, height);

        var clip = new ClipState(new Vector4(0f, 0f, width, height), 0, Vector4.Zero, Vector4.Zero, Vector4.Zero);
        var key = CreateBatchKey(GpuBatchTextureKind.OffscreenLayer, 0UL, srcLayerIdx, useNearestSampling: false, in clip);

        var clampedSigma = Math.Clamp(sigmaTexels, 0.25f, 6f);
        var halfRadius = Math.Clamp((int)MathF.Ceiling(clampedSigma * 2.5f), 1, 8);
        var invTwoSigmaSq = 1f / (2f * clampedSigma * clampedSigma);

        Span<float> weights = stackalloc float[9];
        weights[0] = 1f;
        var weightSum = 1f;
        for (var d = 1; d <= halfRadius; d++)
        {
            var w = MathF.Exp(-(d * d) * invTwoSigmaSq);
            weights[d] = w;
            weightSum += 2f * w;
        }
        for (var d = 0; d <= halfRadius; d++)
        {
            weights[d] /= weightSum;
        }

        Span<float> tapOffsets = stackalloc float[9];
        Span<float> tapWeights = stackalloc float[9];
        var tapCount = 0;
        tapOffsets[tapCount] = 0f;
        tapWeights[tapCount] = weights[0];
        tapCount++;

        for (var d = 1; d <= halfRadius; d += 2)
        {
            if (d + 1 <= halfRadius)
            {
                var wPair = weights[d] + weights[d + 1];
                var off = d + (weights[d + 1] / MathF.Max(wPair, 1e-7f));
                tapOffsets[tapCount] = off;
                tapWeights[tapCount] = wPair;
                tapCount++;
                tapOffsets[tapCount] = -off;
                tapWeights[tapCount] = wPair;
                tapCount++;
            }
            else
            {
                tapOffsets[tapCount] = d;
                tapWeights[tapCount] = weights[d];
                tapCount++;
                tapOffsets[tapCount] = -d;
                tapWeights[tapCount] = weights[d];
                tapCount++;
            }
        }

        var invDim = horizontal ? (1f / Math.Max(1, width)) : (1f / Math.Max(1, height));
        var prefixWeight = 0f;
        for (var t = 0; t < tapCount; t++)
        {
            var w = tapWeights[t];
            prefixWeight += w;
            var alpha = t == 0 ? 1f : Math.Clamp(w / MathF.Max(prefixWeight, 1e-7f), 0f, 1f);
            var du = horizontal ? (tapOffsets[t] * invDim) : 0f;
            var dv = horizontal ? 0f : (tapOffsets[t] * invDim);

            var inst = new GpuPrimitiveInstance
            {
                V0 = new Vector4(0f, 0f, width, height),
                V1 = Vector4.Zero,
                V2 = new Vector4(alpha, alpha, alpha, alpha),
                V3 = Vector4.Zero,
                V4 = new Vector4(du, dv, 1f + du, 1f + dv),
                V5 = new Vector4(1f, 0f, 0f, 1f),
                V6 = new Vector4(0f, 0f, (float)GpuPrimitiveKind.RgbaTextureQuad, 0f),
                V7 = new Vector4(0f, 0f, width, height)
            };
            AppendInstance(passBuf, isOffscreenTarget: true, in key, in inst);
        }

        FlushOpenBatch(passBuf);
        var outIdx = CommitOffscreenPassBuffer(passBuf, width, height, ref nextOffscreenLayerIndex);
        _passPool.Push(passBuf);
        return outIdx;
    }

    private static void ComputeInstancePhysBounds(
        in GpuPrimitiveInstance inst,
        out float minX,
        out float minY,
        out float maxX,
        out float maxY)
    {
        var kind = (int)MathF.Round(inst.V6.Z);
        LayoutRect localQuad;
        if (kind is 6 or 7)
        {
            localQuad = new LayoutRect(inst.V0.X, inst.V0.Y, inst.V0.Z, inst.V0.W);
        }
        else if (kind == 5)
        {
            if (inst.V4.Z > 0.5f)
            {
                localQuad = new LayoutRect(inst.V0.X - 3f, inst.V0.Y - 3f, inst.V0.Z + 6f, inst.V0.W + 6f);
            }
            else
            {
                var pad = (3.5f * MathF.Max(inst.V4.X, 0f)) + inst.V4.Y + 4f;
                var sx0 = inst.V0.X + inst.V3.X - pad;
                var sy0 = inst.V0.Y + inst.V3.Y - pad;
                var sx1 = inst.V0.X + inst.V0.Z + inst.V3.X + pad;
                var sy1 = inst.V0.Y + inst.V0.W + inst.V3.Y + pad;
                localQuad = new LayoutRect(sx0, sy0, MathF.Max(0f, sx1 - sx0), MathF.Max(0f, sy1 - sy0));
            }
        }
        else if (kind == 2)
        {
            var pad = (0.5f * MathF.Max(inst.V4.X, 1f)) + 4f;
            localQuad = new LayoutRect(inst.V0.X - pad, inst.V0.Y - pad, inst.V0.Z + (pad * 2f), inst.V0.W + (pad * 2f));
        }
        else
        {
            localQuad = new LayoutRect(inst.V0.X - 3f, inst.V0.Y - 3f, inst.V0.Z + 6f, inst.V0.W + 6f);
        }

        var m = new Matrix3x2(inst.V5.X, inst.V5.Y, inst.V5.Z, inst.V5.W, inst.V6.X, inst.V6.Y);
        TransformRectToPhysAabb(localQuad, in m, out minX, out minY, out maxX, out maxY);
        minX = MathF.Max(minX, inst.V7.X);
        minY = MathF.Max(minY, inst.V7.Y);
        maxX = MathF.Min(maxX, inst.V7.Z);
        maxY = MathF.Min(maxY, inst.V7.W);
    }

    private void EmitLinearGradient(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        LayoutRect rect,
        float radius,
        CornerRadii cornerRadii,
        LinearGradientBrush gradient,
        float opacity,
        in Matrix3x2 transform,
        in ClipState clip)
    {
        var stops = gradient.StopsSpan;
        if (stops.Length < 2 || rect.Width <= 0f || rect.Height <= 0f || opacity <= 0.001f || IsClipEmpty(in clip))
        {
            return;
        }
        if (!IntersectsPrimaryClip(rect, padLocal: 2f, in transform, in clip)) return;

        gradient.ResolvePoints(rect, out var sx, out var sy, out var ex, out var ey);
        if (MathF.Abs(ex - sx) < 1e-4f && MathF.Abs(ey - sy) < 1e-4f)
        {
            ey = sy + 0.002f;
        }

        Vector4 v2;
        Vector4 v3;
        float rampParam;
        var prevRgbaW = _atlas.RgbaWidth;
        var prevRgbaH = _atlas.RgbaHeight;
        if (stops.Length == 2
            && stops[0].Offset <= 0.0001f
            && stops[1].Offset >= 0.9999f
            && gradient.TileMode == GradientTileMode.Clamp)
        {
            v2 = ToPremulVector4(stops[0].ColorRgba, opacity);
            v3 = ToPremulVector4(stops[1].ColorRgba, opacity);
            rampParam = -1f;
        }
        else if (_atlas.TryGetOrInsertGradientRamp(gradient, out var ramp))
        {
            SyncMidFrameRgbaAtlasGrowth(prevRgbaW, prevRgbaH);
            var a = Math.Clamp(opacity, 0f, 1f);
            v2 = new Vector4(a, a, a, a);
            v3 = new Vector4(ramp.U0, ramp.U1, (float)gradient.TileMode, 0f);
            rampParam = ramp.V;
        }
        else
        {
            SyncMidFrameRgbaAtlasGrowth(prevRgbaW, prevRgbaH);
            v2 = ToPremulVector4(stops[0].ColorRgba, opacity);
            v3 = ToPremulVector4(stops[^1].ColorRgba, opacity);
            rampParam = -1f;
        }

        var inst = new GpuPrimitiveInstance
        {
            V0 = new Vector4(rect.X, rect.Y, rect.Width, rect.Height),
            V1 = ResolveCornerRadii(radius, cornerRadii, rect.Width, rect.Height),
            V2 = v2,
            V3 = v3,
            V4 = new Vector4(sx, sy, ex, ey),
            V5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22),
            V6 = new Vector4(transform.M31, transform.M32, (float)GpuPrimitiveKind.LinearGradientRRect, rampParam),
            V7 = clip.PrimaryAabbPhys
        };

        var batchKey = CreateBatchKey(GpuBatchTextureKind.AtlasOnly, 0UL, -1, useNearestSampling: false, in clip);
        AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
    }

    private void EmitRadialGradient(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        LayoutRect rect,
        float radius,
        CornerRadii cornerRadii,
        RadialGradientBrush gradient,
        float opacity,
        in Matrix3x2 transform,
        in ClipState clip)
    {
        var stops = gradient.StopsSpan;
        if (stops.Length < 2 || rect.Width <= 0f || rect.Height <= 0f || opacity <= 0.001f || IsClipEmpty(in clip))
        {
            return;
        }
        if (!IntersectsPrimaryClip(rect, padLocal: 2f, in transform, in clip)) return;

        gradient.ResolveGeometry(rect, out var cx, out var cy, out var gradRadius);

        Vector4 v2;
        Vector4 v3;
        float rampParam;
        var prevRgbaW = _atlas.RgbaWidth;
        var prevRgbaH = _atlas.RgbaHeight;
        if (stops.Length == 2
            && stops[0].Offset <= 0.0001f
            && stops[1].Offset >= 0.9999f
            && gradient.TileMode == GradientTileMode.Clamp)
        {
            v2 = ToPremulVector4(stops[0].ColorRgba, opacity);
            v3 = ToPremulVector4(stops[1].ColorRgba, opacity);
            rampParam = -1f;
        }
        else if (_atlas.TryGetOrInsertGradientRamp(gradient, out var ramp))
        {
            SyncMidFrameRgbaAtlasGrowth(prevRgbaW, prevRgbaH);
            var a = Math.Clamp(opacity, 0f, 1f);
            v2 = new Vector4(a, a, a, a);
            v3 = new Vector4(ramp.U0, ramp.U1, (float)gradient.TileMode, 0f);
            rampParam = ramp.V;
        }
        else
        {
            SyncMidFrameRgbaAtlasGrowth(prevRgbaW, prevRgbaH);
            v2 = ToPremulVector4(stops[0].ColorRgba, opacity);
            v3 = ToPremulVector4(stops[^1].ColorRgba, opacity);
            rampParam = -1f;
        }

        var inst = new GpuPrimitiveInstance
        {
            V0 = new Vector4(rect.X, rect.Y, rect.Width, rect.Height),
            V1 = ResolveCornerRadii(radius, cornerRadii, rect.Width, rect.Height),
            V2 = v2,
            V3 = v3,
            V4 = new Vector4(cx, cy, gradRadius, gradRadius),
            V5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22),
            V6 = new Vector4(transform.M31, transform.M32, (float)GpuPrimitiveKind.RadialGradientRRect, rampParam),
            V7 = clip.PrimaryAabbPhys
        };

        var batchKey = CreateBatchKey(GpuBatchTextureKind.AtlasOnly, 0UL, -1, useNearestSampling: false, in clip);
        AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
    }

    private void EmitImage(
        DisplayList rootFrameList,
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        IGpuDeviceBackend? device,
        in DisplayListCommand cmd,
        float opacity,
        in Matrix3x2 transform,
        in ClipState clip,
        bool isOnRasterThread)
    {
        if (cmd.Rect.Width <= 0f || cmd.Rect.Height <= 0f || IsClipEmpty(in clip)) return;

        var effOpacity = Math.Clamp(cmd.Opacity * opacity, 0f, 1f);
        if (effOpacity <= 0.001f) return;

        var image = ResolveCommandImage(rootFrameList, in cmd, isOnRasterThread, out var version);
        var requiresLiveHandle = device is { IsLiveHardware: true };

        ulong handle;
        int imgW;
        int imgH;

        if (image is not null && image.Width > 0 && image.Height > 0)
        {
            imgW = image.Width;
            imgH = image.Height;
            handle = _textureCache.GetOrUpload(device, cmd.ImageKey, version, image, out var isTransient);
            if (isTransient && handle != 0UL)
            {
                _transientTextures.Add(handle);
            }
        }
        else if (!cmd.ImageKey.IsNone && _textureCache.TryGetResident(cmd.ImageKey, requiresLiveHandle, out handle, out imgW, out imgH))
        {
            // Resident on GPU after CPU ImageSourceRegistry LRU eviction.
        }
        else
        {
            return;
        }

        if ((requiresLiveHandle && handle == 0UL) || imgW <= 0 || imgH <= 0)
        {
            return;
        }

        ImageFitCalculator.ComputeSourceAndDestRects(imgW, imgH, cmd.Rect, cmd.ImageFit, out var srcRect, out var dstRect);
        if (srcRect.Width <= 0f || srcRect.Height <= 0f || dstRect.Width <= 0f || dstRect.Height <= 0f)
        {
            return;
        }
        if (!IntersectsPrimaryClip(dstRect, padLocal: 1f, in transform, in clip))
        {
            return;
        }

        var invW = 1f / imgW;
        var invH = 1f / imgH;
        var u0 = srcRect.X * invW;
        var v0 = srcRect.Y * invH;
        var u1 = (srcRect.X + srcRect.Width) * invW;
        var v1 = (srcRect.Y + srcRect.Height) * invH;

        var radius = MathF.Max(0f, cmd.Radius);
        var effectiveClip = clip;
        var inlineRadius = 0f;
        if (radius > 0f)
        {
            if (MathF.Abs(dstRect.X - cmd.Rect.X) <= 0.01f
                && MathF.Abs(dstRect.Y - cmd.Rect.Y) <= 0.01f
                && MathF.Abs(dstRect.Width - cmd.Rect.Width) <= 0.01f
                && MathF.Abs(dstRect.Height - cmd.Rect.Height) <= 0.01f)
            {
                inlineRadius = radius;
            }
            else
            {
                effectiveClip = ApplyClip(in clip, cmd.Rect, radius, ClipOperation.Intersect, in transform);
            }
        }

        var inst = new GpuPrimitiveInstance
        {
            V0 = new Vector4(dstRect.X, dstRect.Y, dstRect.Width, dstRect.Height),
            V1 = inlineRadius > 0f ? ResolveCornerRadii(inlineRadius, cmd.CornerRadii, dstRect.Width, dstRect.Height) : Vector4.Zero,
            V2 = new Vector4(effOpacity, effOpacity, effOpacity, effOpacity),
            V3 = Vector4.Zero,
            V4 = new Vector4(u0, v0, u1, v1),
            V5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22),
            V6 = new Vector4(transform.M31, transform.M32, (float)GpuPrimitiveKind.RgbaTextureQuad, inlineRadius),
            V7 = effectiveClip.PrimaryAabbPhys
        };

        var batchKey = CreateBatchKey(
            GpuBatchTextureKind.ExternalImage,
            textureHandle: handle,
            offscreenLayerIndex: -1,
            useNearestSampling: cmd.ImageSampling == ImageSampling.Nearest,
            in effectiveClip,
            residentCacheKey: cmd.ImageKey);
        AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
    }

    private void EmitVectorPath(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        IGpuDeviceBackend? device,
        in DisplayListCommand cmd,
        float opacity,
        in Matrix3x2 transform,
        in ClipState clip)
    {
        var layer = cmd.VectorPath;
        var path = layer.Path;
        if (path is null || path.VerbCount == 0 || cmd.Rect.Width <= 0f || cmd.Rect.Height <= 0f || IsClipEmpty(in clip))
        {
            return;
        }

        var vw = layer.ViewBoxWidth > 0f ? layer.ViewBoxWidth : cmd.Rect.Width;
        var vh = layer.ViewBoxHeight > 0f ? layer.ViewBoxHeight : cmd.Rect.Height;
        if (vw <= 0f || vh <= 0f) return;

        var effOpacity = Math.Clamp(layer.Opacity * Math.Clamp(cmd.Opacity, 0f, 1f) * opacity, 0f, 1f);
        if (effOpacity <= 0.001f) return;

        var fillPremul = ToPremulVector4(layer.FillRgba, effOpacity);
        var strokePremul = ToPremulVector4(layer.StrokeRgba, effOpacity);
        var hasFill = fillPremul.W > 0.0005f;
        var hasStroke = strokePremul.W > 0.0005f && layer.StrokeWidth > 0f;
        if (!hasFill && !hasStroke) return;

        var physScaleX = MathF.Sqrt((transform.M11 * transform.M11) + (transform.M12 * transform.M12));
        var physScaleY = MathF.Sqrt((transform.M21 * transform.M21) + (transform.M22 * transform.M22));
        if (physScaleX <= 1e-4f || physScaleY <= 1e-4f) return;

        var boxPhysW = Math.Clamp((int)MathF.Round(cmd.Rect.Width * physScaleX), 1, 4096);
        var boxPhysH = Math.Clamp((int)MathF.Round(cmd.Rect.Height * physScaleY), 1, 4096);

        if (!TryComputeTightPathViewBoxBounds(path, out var vbMinX, out var vbMinY, out var vbMaxX, out var vbMaxY))
        {
            return;
        }

        // Fast analytical SDF path for stroke-only independent straight line segments (chart gridlines, dashed lines, ticks, guides):
        // renders with 0 bytes of atlas/texture memory and 0 CPU scanline rasterization.
        if (!hasFill
            && hasStroke
            && TryEmitAnalyticalStraightLineSegments(
                targetPass,
                isOffscreenTarget,
                path,
                cmd.Rect,
                vw,
                vh,
                layer.ViewBoxX,
                layer.ViewBoxY,
                layer.StrokeWidth,
                layer.StrokeCap,
                strokePremul,
                in transform,
                in clip))
        {
            return;
        }

        var viewBoxHash = HashCode.Combine(
            (int)MathF.Round(layer.ViewBoxX * 4f),
            (int)MathF.Round(layer.ViewBoxY * 4f),
            (int)MathF.Round(vw * 4f),
            (int)MathF.Round(vh * 4f));

        if (hasFill)
        {
            EmitSingleVectorMaskPass(
                targetPass,
                isOffscreenTarget,
                device,
                path,
                cmd.Rect,
                vw,
                vh,
                layer.ViewBoxX,
                layer.ViewBoxY,
                vbMinX,
                vbMinY,
                vbMaxX,
                vbMaxY,
                physScaleX,
                physScaleY,
                boxPhysW,
                boxPhysH,
                isStroke: false,
                strokeWidthViewBox: 0f,
                layer.FillRule,
                layer.StrokeCap,
                layer.StrokeJoin,
                viewBoxHash,
                fillPremul,
                in transform,
                in clip);
        }

        if (hasStroke)
        {
            EmitSingleVectorMaskPass(
                targetPass,
                isOffscreenTarget,
                device,
                path,
                cmd.Rect,
                vw,
                vh,
                layer.ViewBoxX,
                layer.ViewBoxY,
                vbMinX,
                vbMinY,
                vbMaxX,
                vbMaxY,
                physScaleX,
                physScaleY,
                boxPhysW,
                boxPhysH,
                isStroke: true,
                strokeWidthViewBox: layer.StrokeWidth,
                layer.FillRule,
                layer.StrokeCap,
                layer.StrokeJoin,
                viewBoxHash,
                strokePremul,
                in transform,
                in clip);
        }
    }

    private static bool TryComputeTightPathViewBoxBounds(
        VectorPath path,
        out float minX,
        out float minY,
        out float maxX,
        out float maxY)
    {
        minX = float.PositiveInfinity;
        minY = float.PositiveInfinity;
        maxX = float.NegativeInfinity;
        maxY = float.NegativeInfinity;

        var verbs = path.Verbs;
        var points = path.Points;
        if (verbs.IsEmpty || points.IsEmpty)
        {
            return false;
        }

        var hasBounds = false;
        var curX = 0f;
        var curY = 0f;
        var startX = 0f;
        var startY = 0f;
        var hasSubpath = false;
        var pendingMoveExpand = false;
        var pi = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Expand(float x, float y, ref float x0, ref float y0, ref float x1, ref float y1, ref bool any)
        {
            if (!float.IsFinite(x) || !float.IsFinite(y)) return;
            if (x < x0) x0 = x;
            if (x > x1) x1 = x;
            if (y < y0) y0 = y;
            if (y > y1) y1 = y;
            any = true;
        }

        for (var i = 0; i < verbs.Length; i++)
        {
            switch (verbs[i])
            {
                case VectorPathVerb.MoveTo:
                {
                    if (pi + 1 >= points.Length) break;
                    curX = startX = points[pi];
                    curY = startY = points[pi + 1];
                    pi += 2;
                    hasSubpath = true;
                    pendingMoveExpand = true;
                    break;
                }

                case VectorPathVerb.LineTo:
                {
                    if (pi + 1 >= points.Length) break;
                    if (hasSubpath && pendingMoveExpand)
                    {
                        Expand(curX, curY, ref minX, ref minY, ref maxX, ref maxY, ref hasBounds);
                        pendingMoveExpand = false;
                    }
                    var nx = points[pi];
                    var ny = points[pi + 1];
                    pi += 2;
                    Expand(nx, ny, ref minX, ref minY, ref maxX, ref maxY, ref hasBounds);
                    if (!hasSubpath)
                    {
                        startX = nx;
                        startY = ny;
                        hasSubpath = true;
                    }
                    curX = nx;
                    curY = ny;
                    break;
                }

                case VectorPathVerb.QuadTo:
                {
                    if (pi + 3 >= points.Length) break;
                    if (pendingMoveExpand || !hasSubpath)
                    {
                        Expand(curX, curY, ref minX, ref minY, ref maxX, ref maxY, ref hasBounds);
                        pendingMoveExpand = false;
                        if (!hasSubpath) { startX = curX; startY = curY; hasSubpath = true; }
                    }
                    var cx = points[pi];
                    var cy = points[pi + 1];
                    var nx = points[pi + 2];
                    var ny = points[pi + 3];
                    pi += 4;
                    Expand(cx, cy, ref minX, ref minY, ref maxX, ref maxY, ref hasBounds);
                    Expand(nx, ny, ref minX, ref minY, ref maxX, ref maxY, ref hasBounds);
                    curX = nx;
                    curY = ny;
                    break;
                }

                case VectorPathVerb.CubicTo:
                {
                    if (pi + 5 >= points.Length) break;
                    if (pendingMoveExpand || !hasSubpath)
                    {
                        Expand(curX, curY, ref minX, ref minY, ref maxX, ref maxY, ref hasBounds);
                        pendingMoveExpand = false;
                        if (!hasSubpath) { startX = curX; startY = curY; hasSubpath = true; }
                    }
                    var c1x = points[pi];
                    var c1y = points[pi + 1];
                    var c2x = points[pi + 2];
                    var c2y = points[pi + 3];
                    var nx = points[pi + 4];
                    var ny = points[pi + 5];
                    pi += 6;
                    Expand(c1x, c1y, ref minX, ref minY, ref maxX, ref maxY, ref hasBounds);
                    Expand(c2x, c2y, ref minX, ref minY, ref maxX, ref maxY, ref hasBounds);
                    Expand(nx, ny, ref minX, ref minY, ref maxX, ref maxY, ref hasBounds);
                    curX = nx;
                    curY = ny;
                    break;
                }

                case VectorPathVerb.Close:
                {
                    if (hasSubpath)
                    {
                        curX = startX;
                        curY = startY;
                        hasSubpath = false;
                        pendingMoveExpand = false;
                    }
                    break;
                }
            }
        }

        return hasBounds && minX <= maxX && minY <= maxY;
    }

    private void EmitSingleVectorMaskPass(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        IGpuDeviceBackend? device,
        VectorPath path,
        LayoutRect targetRect,
        float viewBoxW,
        float viewBoxH,
        float viewBoxX,
        float viewBoxY,
        float vbMinX,
        float vbMinY,
        float vbMaxX,
        float vbMaxY,
        float physScaleX,
        float physScaleY,
        int boxPhysW,
        int boxPhysH,
        bool isStroke,
        float strokeWidthViewBox,
        VectorFillRule fillRule,
        VectorStrokeCap strokeCap,
        VectorStrokeJoin strokeJoin,
        int viewBoxHash,
        Vector4 premulColor,
        in Matrix3x2 transform,
        in ClipState clip)
    {
        var exactBoxPhysW = MathF.Max(1e-3f, targetRect.Width * physScaleX);
        var exactBoxPhysH = MathF.Max(1e-3f, targetRect.Height * physScaleY);
        var scaleVbToPhysX = exactBoxPhysW / viewBoxW;
        var scaleVbToPhysY = exactBoxPhysH / viewBoxH;
        var strokePhys = isStroke ? strokeWidthViewBox * MathF.Max(scaleVbToPhysX, scaleVbToPhysY) : 0f;

        // Crop rasterized coverage mask tightly around the path's actual geometry (plus miter/cap stroke pad and 1px AA gutter)
        // rather than allocating a full-canvas mask for every scatter marker, column bar, or wedge.
        var padVb = isStroke
            ? strokeWidthViewBox * (strokeJoin == VectorStrokeJoin.Miter ? 2.1f : 0.8f)
            : 0f;
        var minPhysX = (vbMinX - padVb - viewBoxX) * scaleVbToPhysX;
        var maxPhysX = (vbMaxX + padVb - viewBoxX) * scaleVbToPhysX;
        var minPhysY = (vbMinY - padVb - viewBoxY) * scaleVbToPhysY;
        var maxPhysY = (vbMaxY + padVb - viewBoxY) * scaleVbToPhysY;

        var maxBleedPx = isStroke ? Math.Clamp((int)MathF.Ceiling((strokePhys * 2.1f) + 2f), 2, 96) : 2;
        var outerMaxX = (int)MathF.Ceiling(exactBoxPhysW) + maxBleedPx;
        var outerMaxY = (int)MathF.Ceiling(exactBoxPhysH) + maxBleedPx;

        var cropX0 = Math.Max(-maxBleedPx, (int)MathF.Floor(minPhysX) - 1);
        var cropY0 = Math.Max(-maxBleedPx, (int)MathF.Floor(minPhysY) - 1);
        var cropX1 = Math.Min(outerMaxX, (int)MathF.Ceiling(maxPhysX) + 1);
        var cropY1 = Math.Min(outerMaxY, (int)MathF.Ceiling(maxPhysY) + 1);

        var cropPhysW = cropX1 - cropX0;
        var cropPhysH = cropY1 - cropY0;
        if (cropPhysW <= 0 || cropPhysH <= 0)
        {
            return;
        }

        var invPhysScaleX = 1f / physScaleX;
        var invPhysScaleY = 1f / physScaleY;
        var drawRect = new LayoutRect(
            targetRect.X + (cropX0 * invPhysScaleX),
            targetRect.Y + (cropY0 * invPhysScaleY),
            cropPhysW * invPhysScaleX,
            cropPhysH * invPhysScaleY);

        if (!IntersectsPrimaryClip(drawRect, padLocal: 1f, in transform, in clip))
        {
            return;
        }

        var rasterDownscaleX = 1f;
        var rasterDownscaleY = 1f;
        var maskW = cropPhysW;
        var maskH = cropPhysH;
        if (maskW > 2048)
        {
            rasterDownscaleX = 2048f / cropPhysW;
            maskW = 2048;
        }
        if (maskH > 2048)
        {
            rasterDownscaleY = 2048f / cropPhysH;
            maskH = 2048;
        }

        var effScaleVbX = scaleVbToPhysX * rasterDownscaleX;
        var effScaleVbY = scaleVbToPhysY * rasterDownscaleY;
        var offsetMaskX = (-cropX0 - (viewBoxX * scaleVbToPhysX)) * rasterDownscaleX;
        var offsetMaskY = (-cropY0 - (viewBoxY * scaleVbToPhysY)) * rasterDownscaleY;

        var strokeQuarterPx = isStroke ? Math.Max(1, (int)MathF.Round(strokePhys * 4f)) : 0;
        var cropHash = HashCode.Combine(cropX0, cropY0, maskW, maskH);
        var maskKey = new GpuVectorMaskKey(
            PathId: path.PathId,
            PhysWidth: boxPhysW,
            PhysHeight: boxPhysH,
            MarginPx: cropHash,
            StrokeQuarterPx: strokeQuarterPx,
            FillRule: isStroke ? (byte)0 : (byte)fillRule,
            StrokeCap: isStroke ? (byte)strokeCap : (byte)0,
            StrokeJoin: isStroke ? (byte)strokeJoin : (byte)0,
            IsStroke: isStroke ? (byte)1 : (byte)0,
            ViewBoxHash: viewBoxHash);

        if (GpuShelfAtlas.CanPackVectorMaskInAtlas(maskW, maskH))
        {
            if (!_atlas.TryGetVectorMask(in maskKey, out var region))
            {
                var pixelCount = maskW * maskH;
                var alphaBuf = ArrayPool<byte>.Shared.Rent(pixelCount);
                try
                {
                    var hasCoverage = isStroke
                        ? GpuAnalyticPathRasterizer.RasterizeStroke(
                            path, maskW, maskH, effScaleVbX, effScaleVbY, offsetMaskX, offsetMaskY,
                            strokeWidthViewBox, strokeCap, strokeJoin, alphaBuf.AsSpan(0, pixelCount))
                        : GpuAnalyticPathRasterizer.RasterizeFill(
                            path, maskW, maskH, effScaleVbX, effScaleVbY, offsetMaskX, offsetMaskY,
                            fillRule, alphaBuf.AsSpan(0, pixelCount));

                    if (!hasCoverage) return;
                    if (!_atlas.TryInsertVectorMask(in maskKey, maskW, maskH, alphaBuf.AsSpan(0, pixelCount), out region))
                    {
                        // Fallback to LRU external texture if R8 shelf filled mid-frame.
                        EmitOversizedVectorTexture(
                            targetPass, isOffscreenTarget, device, in maskKey, maskW, maskH,
                            alphaBuf.AsSpan(0, pixelCount), drawRect, premulColor, in transform, in clip);
                        return;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(alphaBuf);
                }
            }

            var inst = new GpuPrimitiveInstance
            {
                V0 = new Vector4(drawRect.X, drawRect.Y, drawRect.Width, drawRect.Height),
                V1 = Vector4.Zero,
                V2 = premulColor,
                V3 = Vector4.Zero,
                V4 = new Vector4(region.U0, region.V0, region.U1, region.V1),
                V5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22),
                V6 = new Vector4(transform.M31, transform.M32, (float)GpuPrimitiveKind.AlphaMaskQuad, 0f),
                V7 = clip.PrimaryAabbPhys
            };

            var batchKey = CreateBatchKey(GpuBatchTextureKind.AtlasOnly, 0UL, -1, useNearestSampling: false, in clip);
            AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
            return;
        }

        // Wide vector path (>512px or >96 KiB): cache in GpuTextureCache so the R8 glyph/icon atlas stays compact.
        var syntheticKey = new ImageKey(ComputeSyntheticVectorImageKey(in maskKey));
        var requiresLive = device is { IsLiveHardware: true };
        if (!_textureCache.TryGetResident(syntheticKey, requiresLive, out var texHandle, out _, out _))
        {
            var pixelCount = maskW * maskH;
            var alphaBuf = ArrayPool<byte>.Shared.Rent(pixelCount);
            try
            {
                var hasCoverage = isStroke
                    ? GpuAnalyticPathRasterizer.RasterizeStroke(
                        path, maskW, maskH, effScaleVbX, effScaleVbY, offsetMaskX, offsetMaskY,
                        strokeWidthViewBox, strokeCap, strokeJoin, alphaBuf.AsSpan(0, pixelCount))
                    : GpuAnalyticPathRasterizer.RasterizeFill(
                        path, maskW, maskH, effScaleVbX, effScaleVbY, offsetMaskX, offsetMaskY,
                        fillRule, alphaBuf.AsSpan(0, pixelCount));

                if (!hasCoverage) return;

                EmitOversizedVectorTexture(
                    targetPass, isOffscreenTarget, device, in maskKey, maskW, maskH,
                    alphaBuf.AsSpan(0, pixelCount), drawRect, premulColor, in transform, in clip);
                return;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(alphaBuf);
            }
        }

        if (requiresLive && texHandle == 0UL) return;

        var extInst = new GpuPrimitiveInstance
        {
            V0 = new Vector4(drawRect.X, drawRect.Y, drawRect.Width, drawRect.Height),
            V1 = Vector4.Zero,
            V2 = premulColor,
            V3 = Vector4.Zero,
            V4 = new Vector4(0f, 0f, 1f, 1f),
            V5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22),
            V6 = new Vector4(transform.M31, transform.M32, (float)GpuPrimitiveKind.RgbaTextureQuad, 0f),
            V7 = clip.PrimaryAabbPhys
        };

        var extBatchKey = CreateBatchKey(GpuBatchTextureKind.ExternalImage, texHandle, -1, useNearestSampling: false, in clip, syntheticKey);
        AppendInstance(targetPass, isOffscreenTarget, in extBatchKey, in extInst);
    }

    private bool TryEmitAnalyticalStraightLineSegments(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        VectorPath path,
        LayoutRect targetRect,
        float viewBoxW,
        float viewBoxH,
        float viewBoxX,
        float viewBoxY,
        float strokeWidthViewBox,
        VectorStrokeCap strokeCap,
        Vector4 strokePremul,
        in Matrix3x2 transform,
        in ClipState clip)
    {
        if (strokeCap is not (VectorStrokeCap.Butt or VectorStrokeCap.Square) || strokeWidthViewBox <= 0f)
        {
            return false;
        }

        var scaleX = targetRect.Width / viewBoxW;
        var scaleY = targetRect.Height / viewBoxH;
        if (scaleX <= 1e-4f || MathF.Abs(scaleX - scaleY) > 1e-3f)
        {
            return false;
        }

        var verbs = path.Verbs;
        var points = path.Points;
        if (verbs.Length < 2)
        {
            return false;
        }

        // Verify path is purely independent 2-point MoveTo -> LineTo straight segments (zero joins, zero curves, zero Close).
        var segmentCount = 0;
        for (var i = 0; i < verbs.Length; i++)
        {
            var v = verbs[i];
            if (v == VectorPathVerb.MoveTo)
            {
                if (i + 1 < verbs.Length && verbs[i + 1] == VectorPathVerb.LineTo)
                {
                    segmentCount++;
                    i++;
                }
            }
            else
            {
                return false;
            }
        }

        if (segmentCount == 0)
        {
            return false;
        }

        var strokeLocal = MathF.Max(0.5f, strokeWidthViewBox * scaleX);
        var halfStroke = strokeLocal * 0.5f;
        var batchKey = CreateBatchKey(GpuBatchTextureKind.AtlasOnly, 0UL, -1, useNearestSampling: false, in clip);

        var pi = 0;
        for (var i = 0; i < verbs.Length; i++)
        {
            if (verbs[i] != VectorPathVerb.MoveTo)
            {
                break;
            }

            var p0x = points[pi];
            var p0y = points[pi + 1];
            pi += 2;

            if (i + 1 >= verbs.Length || verbs[i + 1] != VectorPathVerb.LineTo)
            {
                continue;
            }

            i++;
            var p1x = points[pi];
            var p1y = points[pi + 1];
            pi += 2;

            var x1 = targetRect.X + ((p0x - viewBoxX) * scaleX);
            var y1 = targetRect.Y + ((p0y - viewBoxY) * scaleY);
            var x2 = targetRect.X + ((p1x - viewBoxX) * scaleX);
            var y2 = targetRect.Y + ((p1y - viewBoxY) * scaleY);

            var dx = x2 - x1;
            var dy = y2 - y1;
            var len = MathF.Sqrt((dx * dx) + (dy * dy));
            if (len <= 1e-4f)
            {
                if (strokeCap == VectorStrokeCap.Butt)
                {
                    continue;
                }
                x1 -= halfStroke;
                x2 += halfStroke;
            }
            else if (strokeCap == VectorStrokeCap.Square)
            {
                var ex = (dx / len) * halfStroke;
                var ey = (dy / len) * halfStroke;
                x1 -= ex;
                y1 -= ey;
                x2 += ex;
                y2 += ey;
            }

            float xA, yA, xB, yB;
            if (x1 <= x2)
            {
                xA = x1; yA = y1;
                xB = x2; yB = y2;
            }
            else
            {
                xA = x2; yA = y2;
                xB = x1; yB = y1;
            }

            var bbox = new LayoutRect(xA, MathF.Min(yA, yB), xB - xA, MathF.Abs(yB - yA));
            if (!IntersectsPrimaryClip(bbox, padLocal: strokeLocal + 2f, in transform, in clip))
            {
                continue;
            }

            var inst = new GpuPrimitiveInstance
            {
                V0 = new Vector4(bbox.X, bbox.Y, bbox.Width, bbox.Height),
                V1 = Vector4.Zero,
                V2 = strokePremul,
                V3 = Vector4.Zero,
                V4 = new Vector4(strokeLocal, 0f, 5f, yB - yA),
                V5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22),
                V6 = new Vector4(transform.M31, transform.M32, (float)GpuPrimitiveKind.LineSegment, 0f),
                V7 = clip.PrimaryAabbPhys
            };
            AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
        }

        return true;
    }

    private void EmitOversizedVectorTexture(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        IGpuDeviceBackend? device,
        in GpuVectorMaskKey maskKey,
        int maskW,
        int maskH,
        ReadOnlySpan<byte> alphaSpan,
        LayoutRect drawRect,
        Vector4 premulColor,
        in Matrix3x2 transform,
        in ClipState clip)
    {
        var rgbaByteLen = maskW * maskH * 4;
        var rgbaBuf = ArrayPool<byte>.Shared.Rent(rgbaByteLen);
        try
        {
            var dst = rgbaBuf.AsSpan(0, rgbaByteLen);
            for (var p = 0; p < alphaSpan.Length; p++)
            {
                var a = alphaSpan[p];
                var di = p * 4;
                dst[di] = a;
                dst[di + 1] = a;
                dst[di + 2] = a;
                dst[di + 3] = a;
            }

            var syntheticKey = new ImageKey(ComputeSyntheticVectorImageKey(in maskKey));
            var handle = _textureCache.UploadRawPremultiplied(device, syntheticKey, maskW, maskH, dst, out var isTransient);
            if (isTransient && handle != 0UL)
            {
                _transientTextures.Add(handle);
            }
            if (device is { IsLiveHardware: true } && handle == 0UL)
            {
                return;
            }

            var inst = new GpuPrimitiveInstance
            {
                V0 = new Vector4(drawRect.X, drawRect.Y, drawRect.Width, drawRect.Height),
                V1 = Vector4.Zero,
                V2 = premulColor,
                V3 = Vector4.Zero,
                V4 = new Vector4(0f, 0f, 1f, 1f),
                V5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22),
                V6 = new Vector4(transform.M31, transform.M32, (float)GpuPrimitiveKind.RgbaTextureQuad, 0f),
                V7 = clip.PrimaryAabbPhys
            };

            var batchKey = CreateBatchKey(
                GpuBatchTextureKind.ExternalImage,
                handle,
                -1,
                useNearestSampling: false,
                in clip,
                isTransient ? ImageKey.None : syntheticKey);
            AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rgbaBuf);
        }
    }

    private void EmitText(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        IGpuTextEngine textEngine,
        in DisplayListCommand cmd,
        float opacity,
        in Matrix3x2 transform,
        in ClipState clip)
    {
        var hasSpans = cmd.TextStyle?.Spans is { Count: > 0 };
        if ((!hasSpans && string.IsNullOrEmpty(cmd.Text)) || opacity <= 0.001f || IsClipEmpty(in clip))
        {
            return;
        }

        var isAxisAligned = transform.M12 == 0f && transform.M21 == 0f && transform.M11 > 0f && transform.M22 > 0f;
        var effScale = isAxisAligned
            ? transform.M11
            : MathF.Max(0.5f, MathF.Sqrt((transform.M11 * transform.M11) + (transform.M12 * transform.M12)));

        LayoutRect drawBoxPhys;
        if (isAxisAligned)
        {
            var exactPhysX = (cmd.Rect.X * transform.M11) + transform.M31;
            var exactPhysY = (cmd.Rect.Y * transform.M22) + transform.M32;
            var boxPhysW = cmd.Rect.Width > 0f ? cmd.Rect.Width * transform.M11 : 0f;
            var boxPhysH = cmd.Rect.Height > 0f ? cmd.Rect.Height * transform.M22 : 0f;

            // Fast vertical AABB reject when an explicit clip is small and the text box is far off-screen.
            if (boxPhysH > 0f && (exactPhysY + boxPhysH + (cmd.FontSize * effScale) < clip.PrimaryAabbPhys.Y
                                  || exactPhysY - (cmd.FontSize * effScale) > clip.PrimaryAabbPhys.W))
            {
                return;
            }

            drawBoxPhys = new LayoutRect(exactPhysX, exactPhysY, boxPhysW, boxPhysH);
        }
        else
        {
            drawBoxPhys = new LayoutRect(
                0f,
                0f,
                cmd.Rect.Width > 0f ? cmd.Rect.Width * effScale : 0f,
                cmd.Rect.Height > 0f ? cmd.Rect.Height * effScale : 0f);
        }

        _glyphScratch.Clear();
        _decoScratch.Clear();

        var prevR8W = _atlas.R8Width;
        var prevR8H = _atlas.R8Height;
        var prevRgbaW = _atlas.RgbaWidth;
        var prevRgbaH = _atlas.RgbaHeight;

        lock (_typographyLock)
        {
            textEngine.LayoutAndRasterizeParagraph(
                cmd.Text ?? string.Empty,
                drawBoxPhys,
                cmd.FontSize > 0f ? cmd.FontSize : 14f,
                cmd.ColorRgba,
                effScale,
                cmd.TextStyle,
                _atlas,
                _glyphScratch,
                _decoScratch);
        }

        SyncMidFrameR8AtlasGrowth(prevR8W, prevR8H);
        SyncMidFrameRgbaAtlasGrowth(prevRgbaW, prevRgbaH);

        if (_glyphScratch.Count == 0 && _decoScratch.Count == 0)
        {
            return;
        }

        var batchKey = CreateBatchKey(GpuBatchTextureKind.AtlasOnly, 0UL, -1, useNearestSampling: false, in clip);
        var bgHeightThreshold = MathF.Max(4f, (cmd.FontSize > 0f ? cmd.FontSize : 14f) * effScale * 0.45f);
        var invScale = 1f / effScale;

        Vector4 matV5;
        float transX;
        float transY;
        if (isAxisAligned)
        {
            matV5 = new Vector4(1f, 0f, 0f, 1f);
            transX = 0f;
            transY = 0f;
        }
        else
        {
            matV5 = new Vector4(transform.M11, transform.M12, transform.M21, transform.M22);
            transX = transform.M31;
            transY = transform.M32;
        }

        // 1. Span background highlight boxes (behind glyphs)
        for (var d = 0; d < _decoScratch.Count; d++)
        {
            var deco = _decoScratch[d];
            if (deco.PhysWidth <= 0f || deco.PhysHeight <= bgHeightThreshold) continue;
            EmitTextDecorationQuad(targetPass, isOffscreenTarget, in batchKey, in deco, opacity, isAxisAligned, cmd.Rect.X, cmd.Rect.Y, invScale, matV5, transX, transY, clip.PrimaryAabbPhys);
        }

        // 2. Optional CSS text-shadow behind glyphs
        var textShadow = cmd.TextStyle?.TextShadow ?? TextShadowToken.None;
        if (textShadow.HasShadow && textShadow.Color.A > 0)
        {
            var shadowRgba = textShadow.Color.Packed;
            var offPhysX = textShadow.OffsetX * effScale;
            var offPhysY = textShadow.OffsetY * effScale;
            var blurPhys = MathF.Max(0f, textShadow.BlurRadius) * effScale;

            if (blurPhys > 0.75f)
            {
                var r = blurPhys * 0.38f;
                EmitShadowGlyphPass(targetPass, isOffscreenTarget, in batchKey, shadowRgba, opacity * 0.36f, offPhysX, offPhysY, isAxisAligned, cmd.Rect.X, cmd.Rect.Y, invScale, matV5, transX, transY, clip.PrimaryAabbPhys);
                EmitShadowGlyphPass(targetPass, isOffscreenTarget, in batchKey, shadowRgba, opacity * 0.16f, offPhysX - r, offPhysY - r, isAxisAligned, cmd.Rect.X, cmd.Rect.Y, invScale, matV5, transX, transY, clip.PrimaryAabbPhys);
                EmitShadowGlyphPass(targetPass, isOffscreenTarget, in batchKey, shadowRgba, opacity * 0.16f, offPhysX + r, offPhysY - r, isAxisAligned, cmd.Rect.X, cmd.Rect.Y, invScale, matV5, transX, transY, clip.PrimaryAabbPhys);
                EmitShadowGlyphPass(targetPass, isOffscreenTarget, in batchKey, shadowRgba, opacity * 0.16f, offPhysX - r, offPhysY + r, isAxisAligned, cmd.Rect.X, cmd.Rect.Y, invScale, matV5, transX, transY, clip.PrimaryAabbPhys);
                EmitShadowGlyphPass(targetPass, isOffscreenTarget, in batchKey, shadowRgba, opacity * 0.16f, offPhysX + r, offPhysY + r, isAxisAligned, cmd.Rect.X, cmd.Rect.Y, invScale, matV5, transX, transY, clip.PrimaryAabbPhys);
            }
            else
            {
                EmitShadowGlyphPass(targetPass, isOffscreenTarget, in batchKey, shadowRgba, opacity, offPhysX, offPhysY, isAxisAligned, cmd.Rect.X, cmd.Rect.Y, invScale, matV5, transX, transY, clip.PrimaryAabbPhys);
            }
        }

        // 3. Glyph quads (R8 alpha glyphs + RGBA8 color emoji)
        for (var g = 0; g < _glyphScratch.Count; g++)
        {
            var glyph = _glyphScratch[g];
            if (glyph.PhysWidth <= 0f || glyph.PhysHeight <= 0f) continue;

            float qx, qy, qw, qh;
            if (isAxisAligned)
            {
                if (glyph.PhysX + glyph.PhysWidth <= clip.PrimaryAabbPhys.X
                    || glyph.PhysX >= clip.PrimaryAabbPhys.Z
                    || glyph.PhysY + glyph.PhysHeight <= clip.PrimaryAabbPhys.Y
                    || glyph.PhysY >= clip.PrimaryAabbPhys.W)
                {
                    continue;
                }
                qx = glyph.PhysX;
                qy = glyph.PhysY;
                qw = glyph.PhysWidth;
                qh = glyph.PhysHeight;
            }
            else
            {
                qx = cmd.Rect.X + (glyph.PhysX * invScale);
                qy = cmd.Rect.Y + (glyph.PhysY * invScale);
                qw = glyph.PhysWidth * invScale;
                qh = glyph.PhysHeight * invScale;
            }

            Vector4 tint;
            GpuPrimitiveKind primKind;
            if (glyph.IsColorGlyph)
            {
                var glyphAlpha = (((glyph.ColorRgba >> 24) & 0xFFu) / 255f) * opacity;
                if (glyphAlpha <= 0.001f) continue;
                tint = new Vector4(glyphAlpha, glyphAlpha, glyphAlpha, glyphAlpha);
                primKind = GpuPrimitiveKind.RgbaTextureQuad;
            }
            else
            {
                tint = ToPremulVector4(glyph.ColorRgba, opacity);
                if (tint.W <= 0.0005f) continue;
                primKind = GpuPrimitiveKind.AlphaMaskQuad;
            }

            var inst = new GpuPrimitiveInstance
            {
                V0 = new Vector4(qx, qy, qw, qh),
                V1 = Vector4.Zero,
                V2 = tint,
                V3 = Vector4.Zero,
                V4 = new Vector4(glyph.U0, glyph.V0, glyph.U1, glyph.V1),
                V5 = matV5,
                V6 = new Vector4(transX, transY, (float)primKind, -1f),
                V7 = clip.PrimaryAabbPhys
            };

            AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
        }

        // 4. Foreground line decorations (underline, overline, line-through)
        for (var d = 0; d < _decoScratch.Count; d++)
        {
            var deco = _decoScratch[d];
            if (deco.PhysWidth <= 0f || deco.PhysHeight <= 0f || deco.PhysHeight > bgHeightThreshold) continue;
            EmitTextDecorationQuad(targetPass, isOffscreenTarget, in batchKey, in deco, opacity, isAxisAligned, cmd.Rect.X, cmd.Rect.Y, invScale, matV5, transX, transY, clip.PrimaryAabbPhys);
        }
    }

    private void EmitShadowGlyphPass(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        in BatchStateKey batchKey,
        uint shadowColorRgba,
        float passOpacity,
        float offPhysX,
        float offPhysY,
        bool isAxisAligned,
        float baseLocalX,
        float baseLocalY,
        float invScale,
        Vector4 matV5,
        float transX,
        float transY,
        Vector4 primaryClip)
    {
        var shadowPremul = ToPremulVector4(shadowColorRgba, passOpacity);
        if (shadowPremul.W <= 0.0005f) return;

        for (var g = 0; g < _glyphScratch.Count; g++)
        {
            var glyph = _glyphScratch[g];
            if (glyph.PhysWidth <= 0f || glyph.PhysHeight <= 0f || glyph.IsColorGlyph) continue;

            var px = glyph.PhysX + offPhysX;
            var py = glyph.PhysY + offPhysY;

            float qx, qy, qw, qh;
            if (isAxisAligned)
            {
                if (px + glyph.PhysWidth <= primaryClip.X
                    || px >= primaryClip.Z
                    || py + glyph.PhysHeight <= primaryClip.Y
                    || py >= primaryClip.W)
                {
                    continue;
                }
                qx = px;
                qy = py;
                qw = glyph.PhysWidth;
                qh = glyph.PhysHeight;
            }
            else
            {
                qx = baseLocalX + (px * invScale);
                qy = baseLocalY + (py * invScale);
                qw = glyph.PhysWidth * invScale;
                qh = glyph.PhysHeight * invScale;
            }

            var inst = new GpuPrimitiveInstance
            {
                V0 = new Vector4(qx, qy, qw, qh),
                V1 = Vector4.Zero,
                V2 = shadowPremul,
                V3 = Vector4.Zero,
                V4 = new Vector4(glyph.U0, glyph.V0, glyph.U1, glyph.V1),
                V5 = matV5,
                V6 = new Vector4(transX, transY, (float)GpuPrimitiveKind.AlphaMaskQuad, 0f),
                V7 = primaryClip
            };
            AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
        }
    }

    private void EmitTextDecorationQuad(
        PassAccumulationBuffer targetPass,
        bool isOffscreenTarget,
        in BatchStateKey batchKey,
        in PositionedDecorationRect deco,
        float opacity,
        bool isAxisAligned,
        float baseLocalX,
        float baseLocalY,
        float invScale,
        Vector4 matV5,
        float transX,
        float transY,
        Vector4 primaryClip)
    {
        var premul = ToPremulVector4(deco.ColorRgba, opacity);
        if (premul.W <= 0.0005f) return;

        float qx, qy, qw, qh;
        if (isAxisAligned)
        {
            qx = deco.PhysX;
            qy = deco.PhysY;
            qw = deco.PhysWidth;
            qh = deco.PhysHeight;
        }
        else
        {
            qx = baseLocalX + (deco.PhysX * invScale);
            qy = baseLocalY + (deco.PhysY * invScale);
            qw = deco.PhysWidth * invScale;
            qh = deco.PhysHeight * invScale;
        }

        var inst = new GpuPrimitiveInstance
        {
            V0 = new Vector4(qx, qy, qw, qh),
            V1 = Vector4.Zero,
            V2 = premul,
            V3 = Vector4.Zero,
            V4 = Vector4.Zero,
            V5 = matV5,
            V6 = new Vector4(transX, transY, (float)GpuPrimitiveKind.SolidRRect, 0f),
            V7 = primaryClip
        };
        AppendInstance(targetPass, isOffscreenTarget, in batchKey, in inst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendInstance(
        PassAccumulationBuffer pass,
        bool isOffscreenTarget,
        in BatchStateKey key,
        in GpuPrimitiveInstance instance)
    {
        int idx;
        if (isOffscreenTarget)
        {
            if (_offscreenInstanceCount == _offscreenInstances.Length)
            {
                var nextCap = _offscreenInstances.Length == 0 ? 64 : _offscreenInstances.Length * 2;
                Array.Resize(ref _offscreenInstances, nextCap);
            }
            idx = _offscreenInstanceCount++;
            _offscreenInstances[idx] = instance;
        }
        else
        {
            if (_rootInstanceCount == _rootInstances.Length)
            {
                Array.Resize(ref _rootInstances, _rootInstances.Length * 2);
            }
            idx = _rootInstanceCount++;
            _rootInstances[idx] = instance;
        }

        if (pass.HasOpenBatch
            && pass.OpenBatchKey == key
            && pass.OpenBatchStart + pass.OpenBatchCount == idx)
        {
            pass.OpenBatchCount++;
            return;
        }

        FlushOpenBatch(pass);
        pass.HasOpenBatch = true;
        pass.OpenBatchKey = key;
        pass.OpenBatchStart = idx;
        pass.OpenBatchCount = 1;
    }

    private static void FlushOpenBatch(PassAccumulationBuffer pass)
    {
        if (!pass.HasOpenBatch || pass.OpenBatchCount <= 0)
        {
            pass.HasOpenBatch = false;
            return;
        }

        var vw = MathF.Max(1f, pass.PhysWidth);
        var vh = MathF.Max(1f, pass.PhysHeight);
        var k = pass.OpenBatchKey;
        var uniforms = new GpuBatchUniforms
        {
            Viewport = new Vector4(vw, vh, 2f / vw, -2f / vh),
            SecondaryClipRect = k.SecondaryRectPhys,
            SecondaryClipRadii = k.SecondaryRadiiPhys,
            Options = new Vector4(
                k.ClipMode,
                k.UseNearestSampling ? 0f : 1f,
                pass.OpenBatchStart,
                k.TextureKind == GpuBatchTextureKind.OffscreenLayer ? 1f : 0f),
            TertiaryDiffRect = k.TertiaryDiffRectPhys
        };

        pass.Batches.Add(new GpuDrawBatch(
            InstanceStart: pass.OpenBatchStart,
            InstanceCount: pass.OpenBatchCount,
            TextureKind: k.TextureKind,
            TextureHandle: k.TextureHandle,
            OffscreenLayerIndex: k.OffscreenLayerIndex,
            UseNearestSampling: k.UseNearestSampling,
            Uniforms: uniforms));
        pass.BatchResidentKeys.Add(k.ResidentCacheKey);
        pass.HasOpenBatch = false;
        pass.OpenBatchCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static BatchStateKey CreateBatchKey(
        GpuBatchTextureKind textureKind,
        ulong textureHandle,
        int offscreenLayerIndex,
        bool useNearestSampling,
        in ClipState clip,
        ImageKey residentCacheKey = default)
        => new(
            TextureKind: textureKind,
            TextureHandle: textureHandle,
            OffscreenLayerIndex: offscreenLayerIndex,
            UseNearestSampling: useNearestSampling,
            ClipMode: clip.ClipMode,
            SecondaryRectPhys: clip.SecondaryRectPhys,
            SecondaryRadiiPhys: clip.SecondaryRadiiPhys,
            TertiaryDiffRectPhys: clip.TertiaryDiffRectPhys,
            ResidentCacheKey: residentCacheKey);

    private static ClipState ApplyClip(
        in ClipState current,
        LayoutRect localRect,
        float localRadius,
        ClipOperation op,
        in Matrix3x2 transform)
    {
        TransformRectToPhysAabb(localRect, in transform, out var minX, out var minY, out var maxX, out var maxY);
        var w = MathF.Max(0f, maxX - minX);
        var h = MathF.Max(0f, maxY - minY);
        var physScale = 0.5f * (MathF.Sqrt((transform.M11 * transform.M11) + (transform.M12 * transform.M12))
                              + MathF.Sqrt((transform.M21 * transform.M21) + (transform.M22 * transform.M22)));
        var physR = MathF.Min(localRadius * physScale, MathF.Min(w, h) * 0.5f);

        if (op == ClipOperation.Intersect)
        {
            var nextPrimary = new Vector4(
                MathF.Max(current.PrimaryAabbPhys.X, minX),
                MathF.Max(current.PrimaryAabbPhys.Y, minY),
                MathF.Min(current.PrimaryAabbPhys.Z, maxX),
                MathF.Min(current.PrimaryAabbPhys.W, maxY));

            if (physR <= 0.05f)
            {
                return current with { PrimaryAabbPhys = nextPrimary };
            }

            var physRect = new Vector4(minX, minY, w, h);
            var physRadii = new Vector4(physR, physR, physR, physR);

            if (current.ClipMode == 0)
            {
                return new ClipState(nextPrimary, 1, physRect, physRadii, Vector4.Zero);
            }

            if (current.ClipMode == 2)
            {
                return new ClipState(nextPrimary, 1, physRect, physRadii, current.SecondaryRectPhys);
            }

            // Both outer and inner rounded intersect active: tighten secondary rect to the intersection box.
            var ix0 = MathF.Max(current.SecondaryRectPhys.X, minX);
            var iy0 = MathF.Max(current.SecondaryRectPhys.Y, minY);
            var ix1 = MathF.Min(current.SecondaryRectPhys.X + current.SecondaryRectPhys.Z, maxX);
            var iy1 = MathF.Min(current.SecondaryRectPhys.Y + current.SecondaryRectPhys.W, maxY);
            var mergedRect = new Vector4(ix0, iy0, MathF.Max(0f, ix1 - ix0), MathF.Max(0f, iy1 - iy0));
            var mergedR = MathF.Max(physR, current.SecondaryRadiiPhys.X);
            return new ClipState(nextPrimary, 1, mergedRect, new Vector4(mergedR, mergedR, mergedR, mergedR), current.TertiaryDiffRectPhys);
        }
        else
        {
            var diffRect = new Vector4(minX, minY, w, h);
            var diffRadii = new Vector4(physR, physR, physR, physR);

            if (current.ClipMode == 0)
            {
                return current with
                {
                    ClipMode = 2,
                    SecondaryRectPhys = diffRect,
                    SecondaryRadiiPhys = diffRadii
                };
            }

            return current with { TertiaryDiffRectPhys = diffRect };
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsClipEmpty(in ClipState clip)
        => clip.PrimaryAabbPhys.Z <= clip.PrimaryAabbPhys.X || clip.PrimaryAabbPhys.W <= clip.PrimaryAabbPhys.Y;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IntersectsPrimaryClip(LayoutRect localRect, float padLocal, in Matrix3x2 transform, in ClipState clip)
    {
        var padded = new LayoutRect(
            localRect.X - padLocal,
            localRect.Y - padLocal,
            localRect.Width + (padLocal * 2f),
            localRect.Height + (padLocal * 2f));
        TransformRectToPhysAabb(padded, in transform, out var minX, out var minY, out var maxX, out var maxY);
        return maxX > clip.PrimaryAabbPhys.X
            && minX < clip.PrimaryAabbPhys.Z
            && maxY > clip.PrimaryAabbPhys.Y
            && minY < clip.PrimaryAabbPhys.W;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransformRectToPhysAabb(
        LayoutRect r,
        in Matrix3x2 m,
        out float minX,
        out float minY,
        out float maxX,
        out float maxY)
    {
        if (m.M12 == 0f && m.M21 == 0f)
        {
            var x0 = (r.X * m.M11) + m.M31;
            var x1 = ((r.X + r.Width) * m.M11) + m.M31;
            var y0 = (r.Y * m.M22) + m.M32;
            var y1 = ((r.Y + r.Height) * m.M22) + m.M32;
            minX = MathF.Min(x0, x1);
            maxX = MathF.Max(x0, x1);
            minY = MathF.Min(y0, y1);
            maxY = MathF.Max(y0, y1);
            return;
        }

        var p0 = Vector2.Transform(new Vector2(r.X, r.Y), m);
        var p1 = Vector2.Transform(new Vector2(r.X + r.Width, r.Y), m);
        var p2 = Vector2.Transform(new Vector2(r.X + r.Width, r.Y + r.Height), m);
        var p3 = Vector2.Transform(new Vector2(r.X, r.Y + r.Height), m);
        minX = MathF.Min(MathF.Min(p0.X, p1.X), MathF.Min(p2.X, p3.X));
        maxX = MathF.Max(MathF.Max(p0.X, p1.X), MathF.Max(p2.X, p3.X));
        minY = MathF.Min(MathF.Min(p0.Y, p1.Y), MathF.Min(p2.Y, p3.Y));
        maxY = MathF.Max(MathF.Max(p0.Y, p1.Y), MathF.Max(p2.Y, p3.Y));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 ResolveCornerRadii(float fallbackRadius, CornerRadii corners, float width, float height)
    {
        var baseR = MathF.Max(0f, fallbackRadius);
        float tl, tr, br, bl;
        if (!corners.HasAnyOverride)
        {
            var clamped = MathF.Min(baseR, MathF.Min(width, height) * 0.5f);
            return new Vector4(clamped, clamped, clamped, clamped);
        }

        tl = MathF.Max(0f, corners.ResolveTopLeft(baseR));
        tr = MathF.Max(0f, corners.ResolveTopRight(baseR));
        br = MathF.Max(0f, corners.ResolveBottomRight(baseR));
        bl = MathF.Max(0f, corners.ResolveBottomLeft(baseR));

        // W3C CSS Backgrounds & Borders L3 §5.5 proportional overlap reduction
        var factor = 1f;
        if (tl + tr > width && tl + tr > 1e-4f) factor = MathF.Min(factor, width / (tl + tr));
        if (bl + br > width && bl + br > 1e-4f) factor = MathF.Min(factor, width / (bl + br));
        if (tl + bl > height && tl + bl > 1e-4f) factor = MathF.Min(factor, height / (tl + bl));
        if (tr + br > height && tr + br > 1e-4f) factor = MathF.Min(factor, height / (tr + br));

        if (factor < 1f)
        {
            tl *= factor;
            tr *= factor;
            br *= factor;
            bl *= factor;
        }

        return new Vector4(tl, tr, br, bl);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 ToPremulVector4(uint argb, float opacity)
    {
        const float inv255 = 1f / 255f;
        var a = (((argb >> 24) & 0xFFu) * inv255) * Math.Clamp(opacity, 0f, 1f);
        if (a <= 0f) return Vector4.Zero;
        return new Vector4(
            ((argb >> 16) & 0xFFu) * inv255 * a,
            ((argb >> 8) & 0xFFu) * inv255 * a,
            (argb & 0xFFu) * inv255 * a,
            a);
    }

    private static DecodedImage? ResolveCommandImage(
        DisplayList rootFrameList,
        in DisplayListCommand cmd,
        bool isOnRasterThread,
        out uint version)
    {
        if (cmd.Image is not null)
        {
            version = cmd.ImageVersion == 0u ? 1u : cmd.ImageVersion;
            return cmd.Image;
        }

        if (!isOnRasterThread
            && rootFrameList.ImageRegistry is not null
            && rootFrameList.ImageRegistry.TryGet(cmd.ImageKey, out var registered, out var regVer)
            && registered is not null)
        {
            version = cmd.ImageVersion != 0u ? cmd.ImageVersion : regVer;
            return registered;
        }

        version = cmd.ImageVersion;
        return null;
    }

    private void SyncMidFrameR8AtlasGrowth(int prevWidth, int prevHeight)
    {
        if (prevWidth <= 0 || prevHeight <= 0)
        {
            return;
        }

        var curW = _atlas.R8Width;
        var curH = _atlas.R8Height;
        if (curW == prevWidth && curH == prevHeight)
        {
            return;
        }

        var scaleU = prevWidth / (float)curW;
        var scaleV = prevHeight / (float)curH;
        RescaleAlphaMaskUvs(_rootInstances.AsSpan(0, _rootInstanceCount), scaleU, scaleV);
        RescaleAlphaMaskUvs(_offscreenInstances.AsSpan(0, _offscreenInstanceCount), scaleU, scaleV);
        CheckLayerAtlasCompatibility();
    }

    private void SyncMidFrameRgbaAtlasGrowth(int prevWidth, int prevHeight)
    {
        if (prevWidth <= 0 || prevHeight <= 0)
        {
            return;
        }

        var curW = _atlas.RgbaWidth;
        var curH = _atlas.RgbaHeight;
        if (curW == prevWidth && curH == prevHeight)
        {
            return;
        }

        var scaleU = prevWidth / (float)curW;
        var scaleV = prevHeight / (float)curH;
        RescaleRgbaAtlasUvs(_rootInstances.AsSpan(0, _rootInstanceCount), scaleU, scaleV);
        RescaleRgbaAtlasUvs(_offscreenInstances.AsSpan(0, _offscreenInstanceCount), scaleU, scaleV);
        CheckLayerAtlasCompatibility();
    }

    private static void RescaleAlphaMaskUvs(Span<GpuPrimitiveInstance> instances, float scaleU, float scaleV)
    {
        var uvScale = new Vector4(scaleU, scaleV, scaleU, scaleV);
        for (var i = 0; i < instances.Length; i++)
        {
            ref var inst = ref instances[i];
            var kind = (GpuPrimitiveKind)(int)MathF.Round(inst.V6.Z);
            if (kind == GpuPrimitiveKind.AlphaMaskQuad)
            {
                inst.V4 *= uvScale;
            }
        }
    }

    private static void RescaleRgbaAtlasUvs(Span<GpuPrimitiveInstance> instances, float scaleU, float scaleV)
    {
        var uvScale = new Vector4(scaleU, scaleV, scaleU, scaleV);
        for (var i = 0; i < instances.Length; i++)
        {
            ref var inst = ref instances[i];
            var kind = (GpuPrimitiveKind)(int)MathF.Round(inst.V6.Z);
            if (kind == GpuPrimitiveKind.RgbaTextureQuad && inst.V6.W < 0f)
            {
                inst.V4 *= uvScale;
            }
            else if (kind is GpuPrimitiveKind.LinearGradientRRect or GpuPrimitiveKind.RadialGradientRRect
                     && inst.V6.W >= 0f)
            {
                inst.V3.X *= scaleU;
                inst.V3.Y *= scaleU;
                inst.V6.W *= scaleV;
            }
        }
    }

    private ClipState[] RentClipStack()
        => _clipStackPool.Count > 0 ? _clipStackPool.Pop() : new ClipState[MaxStackDepth];

    private void ReturnClipStack(ClipState[] clipStack) => _clipStackPool.Push(clipStack);

    private SaveLayerAnalysis GetSaveLayerAnalysis(DisplayList rootFrameList, DisplayList currentList)
    {
        if (_saveLayerAnalyses.TryGetValue(currentList, out var existing))
        {
            return existing;
        }

        var analysis = _saveLayerAnalysisPool.Count > 0
            ? _saveLayerAnalysisPool.Pop()
            : new SaveLayerAnalysis();
        var commands = currentList.Commands;
        analysis.Reset(commands.Count);
        _saveLayerAnalyses.Add(currentList, analysis);

        var unmatchedPopIndex = commands.Count - 1;
        Array.Fill(analysis.MatchingPopIndices, unmatchedPopIndex, 0, commands.Count);
        var saveLayerDepth = 0;
        for (var i = 0; i < commands.Count; i++)
        {
            switch (commands[i].Kind)
            {
                case DisplayListCommandKind.PushSaveLayer:
                    analysis.SaveLayerStack[saveLayerDepth++] = i;
                    break;
                case DisplayListCommandKind.PopSaveLayer when saveLayerDepth > 0:
                    analysis.MatchingPopIndices[analysis.SaveLayerStack[--saveLayerDepth]] = i;
                    break;
            }
        }

        analysis.VisibleDrawPrefixes[0] = 0;
        for (var i = 0; i < commands.Count; i++)
        {
            analysis.VisibleDrawPrefixes[i + 1] = analysis.VisibleDrawPrefixes[i]
                + GetVisibleDrawContribution(rootFrameList, commands[i], depth: 0);
        }

        analysis.IsBuilding = false;
        SaveLayerAnalysisBuildCount++;
        SaveLayerAnalysisCommandsScanned += commands.Count;
        return analysis;
    }

    private int GetVisibleDrawCount(DisplayList rootFrameList, DisplayList currentList, int depth)
    {
        if (depth >= 4)
        {
            return 2;
        }

        if (_saveLayerAnalyses.TryGetValue(currentList, out var existing))
        {
            return existing.IsBuilding ? 2 : existing.VisibleDrawPrefixes[existing.CommandCount];
        }

        // Most nested RepaintBoundary lists have no SaveLayer at all. Count those directly and cap at 2;
        // allocating matching/prefix/stack arrays for them only recreates the scan this optimization removes.
        if (TryCountVisibleDrawsWithoutSaveLayers(rootFrameList, currentList, out var directCount))
        {
            return directCount;
        }

        var analysis = GetSaveLayerAnalysis(rootFrameList, currentList);
        return analysis.IsBuilding ? 2 : analysis.VisibleDrawPrefixes[analysis.CommandCount];
    }

    private bool TryCountVisibleDrawsWithoutSaveLayers(
        DisplayList rootFrameList,
        DisplayList currentList,
        out int visibleDraws)
    {
        visibleDraws = 0;
        var commands = currentList.Commands;
        for (var i = 0; i < commands.Count; i++)
        {
            var command = commands[i];
            if (command.Kind == DisplayListCommandKind.PushSaveLayer)
            {
                return false;
            }

            visibleDraws += GetVisibleDrawContribution(rootFrameList, command, depth: 0);
            if (visibleDraws > 1)
            {
                visibleDraws = 2;
            }
        }

        return true;
    }

    private int GetVisibleDrawContribution(
        DisplayList rootFrameList,
        in DisplayListCommand command,
        int depth)
    {
        switch (command.Kind)
        {
            case DisplayListCommandKind.DrawRect:
            case DisplayListCommandKind.DrawRRect:
            case DisplayListCommandKind.DrawBorderRRect:
            case DisplayListCommandKind.DrawLine:
                return (command.ColorRgba >> 24) != 0 ? 1 : 0;
            case DisplayListCommandKind.DrawBoxShadow:
                return command.BoxShadow.IsVisible ? 1 : 0;
            case DisplayListCommandKind.DrawBackdropBlurRRect:
                return command.BlurRadius > 0.05f ? 2 : 0;
            case DisplayListCommandKind.DrawLinearGradientRRect:
            case DisplayListCommandKind.DrawRadialGradientRRect:
            case DisplayListCommandKind.DrawImage:
                return 1;
            case DisplayListCommandKind.DrawPath:
                return ((command.VectorPath.FillRgba >> 24) != 0 ? 1 : 0)
                     + ((command.VectorPath.StrokeRgba >> 24) != 0 && command.VectorPath.StrokeWidth > 0f ? 1 : 0);
            case DisplayListCommandKind.DrawText:
                if ((command.TextStyle?.Spans is not { Count: > 0 }) && string.IsNullOrEmpty(command.Text))
                {
                    return 0;
                }
                return command.TextStyle?.Spans is { Count: > 1 }
                    || command.TextStyle?.Decorations is not (null or TextDecorations.None)
                    || command.TextStyle?.TextShadow.HasShadow == true
                    ? 2
                    : 1;
            case DisplayListCommandKind.DrawLayer:
                if (depth >= 4)
                {
                    return 2;
                }

                if (_layerCache.TryGetValue(command.LayerId, out var cached)
                    && cached.Version == command.LayerVersion)
                {
                    return GetVisibleDrawCount(rootFrameList, cached.FrozenIr, depth + 1);
                }

                if (rootFrameList.TryGetLayer(command.LayerId, out var sub) && sub is not null)
                {
                    return GetVisibleDrawCount(rootFrameList, sub, depth + 1);
                }

                return 2;
            default:
                return 0;
        }
    }

    private void ResetSaveLayerAnalyses()
    {
        foreach (var analysis in _saveLayerAnalyses.Values)
        {
            _saveLayerAnalysisPool.Push(analysis);
        }
        _saveLayerAnalyses.Clear();
        RecycleRetiredSaveLayerAnalyses();
    }

    private void InvalidateSaveLayerAnalyses()
    {
        // Keep analyses held by recursive callers alive until Compile unwinds; ReleaseSaveLayerAnalysis
        // may run after this invalidation and must not leave their reusable arrays unrooted.
        foreach (var analysis in _saveLayerAnalyses.Values)
        {
            _retiredSaveLayerAnalyses.Push(analysis);
        }
        _saveLayerAnalyses.Clear();
    }

    private void RecycleRetiredSaveLayerAnalyses()
    {
        while (_retiredSaveLayerAnalyses.Count > 0)
        {
            _saveLayerAnalysisPool.Push(_retiredSaveLayerAnalyses.Pop());
        }
    }

    private void ReleaseSaveLayerAnalysis(DisplayList displayList)
    {
        if (_saveLayerAnalyses.Remove(displayList, out var analysis))
        {
            _saveLayerAnalysisPool.Push(analysis);
        }
    }

    private static ulong ComputeSyntheticVectorImageKey(in GpuVectorMaskKey key)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        var h = fnvOffset ^ key.PathId;
        h *= fnvPrime;
        h ^= (uint)key.PhysWidth; h *= fnvPrime;
        h ^= (uint)key.PhysHeight; h *= fnvPrime;
        h ^= (uint)key.MarginPx; h *= fnvPrime;
        h ^= (uint)key.StrokeQuarterPx; h *= fnvPrime;
        h ^= key.FillRule; h *= fnvPrime;
        h ^= key.StrokeCap; h *= fnvPrime;
        h ^= key.StrokeJoin; h *= fnvPrime;
        h ^= key.IsStroke; h *= fnvPrime;
        h ^= (uint)key.ViewBoxHash; h *= fnvPrime;
        var low = h & ~SyntheticVectorTextureTag;
        return SyntheticVectorTextureTag | (low == 0UL ? 1UL : low);
    }

    private static void CopySingleCommandTo(DisplayList dst, in DisplayListCommand cmd)
    {
        switch (cmd.Kind)
        {
            case DisplayListCommandKind.DrawRect:
                dst.DrawRect(cmd.Rect, cmd.ColorRgba);
                break;
            case DisplayListCommandKind.DrawRRect:
                dst.DrawRRect(cmd.Rect, cmd.Radius, cmd.ColorRgba, cmd.CornerRadii);
                break;
            case DisplayListCommandKind.DrawBorderRRect:
                dst.DrawBorderRRect(cmd.Rect, cmd.Radius, cmd.StrokeWidth, cmd.ColorRgba, cmd.BorderStyle, cmd.CornerRadii);
                break;
            case DisplayListCommandKind.DrawLine:
                dst.DrawLine(cmd.Rect.X, cmd.Rect.Y, cmd.Rect.X + cmd.Rect.Width, cmd.Rect.Y + cmd.Rect.Height, cmd.StrokeWidth, cmd.ColorRgba, cmd.BorderStyle);
                break;
            case DisplayListCommandKind.DrawText:
                dst.DrawText(cmd.Rect, cmd.Text ?? string.Empty, cmd.FontSize, cmd.ColorRgba, cmd.TextStyle);
                break;
            case DisplayListCommandKind.PushClipRect:
                dst.PushClipRect(cmd.Rect, cmd.ClipOp);
                break;
            case DisplayListCommandKind.PushClipRRect:
                dst.PushClipRRect(cmd.Rect, cmd.Radius, cmd.ClipOp);
                break;
            case DisplayListCommandKind.PopClip:
                dst.PopClip();
                break;
            case DisplayListCommandKind.PushTransform:
                dst.PushTransform(cmd.Rect.X, cmd.Rect.Y);
                break;
            case DisplayListCommandKind.PushTransformMatrix:
                dst.PushTransform(cmd.Transform);
                break;
            case DisplayListCommandKind.PopTransform:
                dst.PopTransform();
                break;
            case DisplayListCommandKind.DrawLayer:
                dst.DrawLayer(cmd.Rect, cmd.LayerId, cmd.LayerVersion, cmd.Opacity);
                break;
            case DisplayListCommandKind.PushSaveLayer:
                dst.PushSaveLayer(cmd.Rect, cmd.Opacity);
                break;
            case DisplayListCommandKind.PopSaveLayer:
                dst.PopSaveLayer();
                break;
            case DisplayListCommandKind.DrawBoxShadow:
                dst.DrawBoxShadow(cmd.Rect, cmd.Radius, cmd.BoxShadow);
                break;
            case DisplayListCommandKind.DrawBackdropBlurRRect:
                dst.DrawBackdropBlurRRect(cmd.Rect, cmd.CornerRadii, cmd.BlurRadius, cmd.Opacity);
                break;
            case DisplayListCommandKind.DrawLinearGradientRRect:
                if (cmd.Gradient is LinearGradientBrush lg) dst.DrawLinearGradientRRect(cmd.Rect, cmd.Radius, lg);
                break;
            case DisplayListCommandKind.DrawRadialGradientRRect:
                if (cmd.Gradient is RadialGradientBrush rg) dst.DrawRadialGradientRRect(cmd.Rect, cmd.Radius, rg);
                break;
            case DisplayListCommandKind.DrawImage:
                if (cmd.Image is not null)
                {
                    dst.DrawImage(cmd.Rect, cmd.ImageKey, cmd.Image, cmd.ImageFit, cmd.ImageSampling, cmd.Radius, cmd.Opacity, cmd.ImageVersion == 0u ? 1u : cmd.ImageVersion);
                }
                else
                {
                    dst.DrawImage(cmd.Rect, cmd.ImageKey, cmd.ImageFit, cmd.ImageSampling, cmd.Radius, cmd.Opacity, cmd.ImageVersion);
                }
                break;
            case DisplayListCommandKind.DrawPath:
                dst.DrawPath(cmd.Rect, cmd.VectorPath);
                break;
        }
    }
}
