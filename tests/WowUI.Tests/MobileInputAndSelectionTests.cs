using WowUI.AntDesign.Mobile;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Mobile;
using WowUI.Platform.Mobile.Android;
using WowUI.Platform.Mobile.Ios;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Rendering.Impeller;
using WowUI.Style;
using Xunit;

namespace WowUI.Tests;

/// <summary>
/// Deterministic cross-platform unit tests for MOB-10b:
/// 8-sample <see cref="TouchVelocityTracker"/>, 500ms <see cref="TouchInputRouter"/> long-press recognition,
/// <see cref="TextInputOptions"/> / <see cref="NodeTextInputOptionsTable"/> Android &amp; iOS keyboard/IME action mapping,
/// and <see cref="MobileTouchSelectionController"/> word selection, GPU teardrop handle dragging,
/// dark capsule Cut/Copy/Paste/SelectAll menu, password privacy protection, and zero node leaks.
/// </summary>
public sealed class MobileInputAndSelectionTests
{
    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks = 1_000_000;

        public override long TimestampFrequency => 1_000_000; // 1 tick = 1 microsecond

        public override long GetTimestamp() => _ticks;

        public void AdvanceMs(double ms)
            => _ticks += (long)(ms * 1000.0);
    }

    private sealed class RecordingAndroidImeAdapter : IAndroidImePlatformAdapter
    {
        public int ShowCalls { get; private set; }
        public int HideCalls { get; private set; }
        public int RestartCalls { get; private set; }
        public int CursorAnchorCalls { get; private set; }
        public LayoutRect LastCaretRect { get; private set; }

        public void RequestShowSoftInput() => ShowCalls++;
        public void RequestHideSoftInput() => HideCalls++;
        public void RestartInput() => RestartCalls++;

        public void UpdateCursorAnchor(LayoutRect caretRect)
        {
            CursorAnchorCalls++;
            LastCaretRect = caretRect;
        }
    }

    private sealed class RecordingIosResponderAdapter : IIosTextInputResponderAdapter
    {
        public int BecomeCalls { get; private set; }
        public int ResignCalls { get; private set; }
        public int ReloadInputViewsCalls { get; private set; }
        public int CaretCalls { get; private set; }

        public void BecomeFirstResponder() => BecomeCalls++;
        public void ResignFirstResponder() => ResignCalls++;
        public void ReloadInputViews() => ReloadInputViewsCalls++;
        public void NotifyCaretRectChanged(IosCgRect caretRect) => CaretCalls++;
    }

    // =========================================================================
    // 1. TouchVelocityTracker: Multi-Sample Fitting, Pre-Lift Stop, 45ms Decay,
    //    Single-Frame Spike Dampening, Direction Reversal, & 1-Sample Compat
    // =========================================================================

    [Fact]
    public void TouchVelocityTracker_FitsMultiSampleSwipe_PreservesBriefPreLiftStop_AndDecaysAfter45MsHold()
    {
        // A. 120Hz steady upward swipe (-2000 px/s) followed by a 10ms 0px pre-lift micro-stop right before lift
        var tracker = default(TouchVelocityTracker);
        tracker.AddSample(180f, 500f, timestampMs: 1000.0);
        tracker.AddSample(180f, 484f, timestampMs: 1008.0);
        tracker.AddSample(180f, 468f, timestampMs: 1016.0);
        tracker.AddSample(180f, 452f, timestampMs: 1024.0);
        tracker.AddSample(180f, 436f, timestampMs: 1032.0);
        tracker.AddSample(180f, 420f, timestampMs: 1040.0);
        // Finger slows to 0px for 10ms while thumb detaches from glass (<= 45ms threshold)
        tracker.AddSample(180f, 420f, timestampMs: 1050.0);

        var (_, preLiftVelY) = tracker.GetVelocity(evaluationTimeMs: 1054.0);
        Assert.InRange(preLiftVelY, -2100f, -1350f);

        // B. Holding finger stationary > 45ms decays release velocity cleanly to 0
        var (pausedVelX, pausedVelY) = tracker.GetVelocity(evaluationTimeMs: 1090.0); // 1090 - 1040 = 50ms > 45ms
        Assert.Equal(0f, pausedVelX);
        Assert.Equal(0f, pausedVelY);

        // C. NotifyStationary past 45ms also clears historical momentum
        tracker.NotifyStationary(1095.0);
        Assert.Equal((0f, 0f), tracker.GetVelocity(1096.0));
    }

    [Fact]
    public void TouchVelocityTracker_DampensSingleFrameSpike_HandlesReversal_AndMatchesSingleSampleExactVelocity()
    {
        // A. Single synthetic Moved sample -> exact deterministic 2-point velocity
        var oneMove = default(TouchVelocityTracker);
        oneMove.AddSample(100f, 300f, 500.0);
        oneMove.AddSample(100f, 240f, 520.0); // -60px in 20ms = -3000 px/s
        var (oneVx, oneVy) = oneMove.GetVelocity(520.0);
        Assert.Equal(0f, oneVx, precision: 2);
        Assert.Equal(-3000f, oneVy, precision: 1);

        // B. Single-frame 2ms jitter spike (-15,000 px/s instantaneous) inside a calm -625 px/s drag
        var spiky = default(TouchVelocityTracker);
        spiky.AddSample(50f, 400f, 100.0);
        spiky.AddSample(50f, 390f, 116.0);
        spiky.AddSample(50f, 380f, 132.0);
        spiky.AddSample(50f, 350f, 134.0); // 2ms -30px spike!
        spiky.AddSample(50f, 340f, 150.0);
        spiky.AddSample(50f, 330f, 166.0);

        var (_, dampedVy) = spiky.GetVelocity(166.0);
        Assert.True(MathF.Abs(dampedVy) < 2000f, $"Expected single-frame spike to be damped below 2000 px/s, got {dampedVy:F1}.");
        Assert.True(dampedVy < -600f);

        // C. Mid-gesture direction reversal (fast upward drag immediately reversed into downward drag)
        var rev = default(TouchVelocityTracker);
        rev.AddSample(50f, 300f, 200.0);
        rev.AddSample(50f, 240f, 220.0);
        rev.AddSample(50f, 180f, 240.0); // upward
        rev.AddSample(50f, 210f, 256.0); // reversed downward!
        rev.AddSample(50f, 242f, 272.0);

        var (_, revVy) = rev.GetVelocity(272.0);
        Assert.True(revVy > 1500f, $"Expected positive downward velocity after direction reversal, got {revVy:F1}.");

        // D. Ring-buffer wraparound (> 8 samples) discards samples outside 90ms horizon cleanly
        var ring = default(TouchVelocityTracker);
        for (var i = 0; i < 14; i++)
        {
            ring.AddSample(i * 12f, 100f, i * 10.0);
        }
        Assert.Equal(TouchVelocityTracker.Capacity, ring.SampleCount);
        var (ringVx, _) = ring.GetVelocity(130.0);
        Assert.Equal(1200f, ringVx, precision: 1);
    }

    // =========================================================================
    // 2. TouchInputRouter: 500ms LongPress (ContextMenu + Click Suppression)
    // =========================================================================

    [Fact]
    public void TouchInputRouter_LongPressAt500Ms_FiresContextMenuAndSuppressesClick_WhileSlopCancels()
    {
        var clock = new ManualTimeProvider();
        var arena = new NodeArena();
        var root = arena.CreateNode(ElementTag.Root, "Root");
        var target = arena.CreateNode(ElementTag.Button, "Card");
        arena.AppendChild(root, target);

        arena.GetBoxModel(root).BorderBox = new LayoutRect(0, 0, 400, 800);
        arena.GetBoxModel(target).BorderBox = new LayoutRect(20, 40, 200, 80);

        var clicks = 0;
        var contextMenus = 0;
        var pointerUps = 0;
        var longPressEvents = new List<TouchLongPressEvent>();

        arena.AddEventListener(target, EventKind.Click, _ => clicks++);
        arena.AddEventListener(target, EventKind.ContextMenu, _ => contextMenus++);
        arena.AddEventListener(target, EventKind.PointerUp, _ => pointerUps++);

        var router = new TouchInputRouter(arena, root, clock);
        router.LongPressDetected += longPressEvents.Add;

        Assert.False(router.HasPendingLongPress);
        Assert.Null(router.NextLongPressCheckDelayMs);

        // 1. Stationary finger press -> CheckPendingLongPress at 490ms (false), then 500ms (true!)
        router.ProcessTouch(new TouchPoint(1, 80f, 70f, 1f, TouchPhase.Began));
        Assert.True(router.HasPendingLongPress);
        Assert.Equal(500.0, router.NextLongPressCheckDelayMs!.Value, precision: 1);

        clock.AdvanceMs(490.0);
        Assert.Equal(10.0, router.NextLongPressCheckDelayMs!.Value, precision: 1);
        Assert.False(router.CheckPendingLongPress());
        Assert.Equal(0, contextMenus);

        clock.AdvanceMs(15.0); // Total 505ms >= 500ms
        Assert.True(router.CheckPendingLongPress());
        Assert.False(router.HasPendingLongPress);
        Assert.Null(router.NextLongPressCheckDelayMs);
        Assert.Equal(1, contextMenus);
        Assert.Single(longPressEvents);
        Assert.Equal(target, longPressEvents[0].Target);
        Assert.True((arena.GetState(target) & ElementStateFlags.Active) == 0);

        // Releasing after long-press dispatches PointerUp but MUST NOT synthesize Click!
        clock.AdvanceMs(80.0);
        router.ProcessTouch(new TouchPoint(1, 81f, 71f, 1f, TouchPhase.Ended));
        Assert.Equal(1, pointerUps);
        Assert.Equal(0, clicks);

        // 2. Dragging beyond TouchSlopLogicalPx (8px) before 500ms enters Panning and cancels pending LongPress
        var flings = new List<TouchScrollImpulse>();
        router.ScrollImpulseGenerated += flings.Add;

        router.ProcessTouch(new TouchPoint(2, 80f, 200f, 1f, TouchPhase.Began));
        Assert.True(router.HasPendingLongPress);
        clock.AdvanceMs(120.0);
        router.ProcessTouch(new TouchPoint(2, 80f, 175f, 1f, TouchPhase.Moved)); // 25px > 8px slop
        Assert.False(router.HasPendingLongPress);
        Assert.Null(router.NextLongPressCheckDelayMs);

        // Hold stationary for 500ms after panning -> neither LongPress nor Fling (>45ms pause!) should trigger on release
        clock.AdvanceMs(500.0);
        Assert.False(router.CheckPendingLongPress());
        router.ProcessTouch(new TouchPoint(2, 80f, 175f, 1f, TouchPhase.Ended));

        Assert.Equal(1, contextMenus);
        Assert.Equal(0, clicks);
        Assert.DoesNotContain(flings, f => f.IsFling);
    }

    // =========================================================================
    // 3. AndroidImeBridge, IosImeBridge, & AdmInput/AdmTextArea Keyboard Mapping
    // =========================================================================

    [Fact]
    public void AndroidAndIosImeBridges_AndAdmControls_MapKeyboardTypesActionsAndPasswordPrivacy()
    {
        var rect = new LayoutRect(16, 120, 2, 24);

        // 1. AndroidImeBridge EditorInfo bitflag mapping & dynamic RestartInput
        var androidAdapter = new RecordingAndroidImeAdapter();
        using var androidIme = new AndroidImeBridge(androidAdapter);

        androidIme.BeginTextInput(rect, "secret", caretIndex: 6, TextInputOptions.Password);
        Assert.True(androidIme.IsTextInputActive);
        Assert.Equal(TextInputOptions.Password, androidIme.ActiveOptions);
        Assert.Equal(6, androidIme.SelectionStart);
        var pwCfg = androidIme.GetActiveEditorConfiguration();
        Assert.Equal(
            AndroidEditorConfiguration.TypeClassText
            | AndroidEditorConfiguration.TypeTextVariationPassword
            | AndroidEditorConfiguration.TypeTextFlagNoSuggestions,
            pwCfg.InputTypeFlags);
        Assert.True(pwCfg.NoPersonalizedLearning);
        Assert.NotEqual(0, pwCfg.ImeOptionFlags & AndroidEditorConfiguration.ImeFlagNoPersonalizedLearning);
        Assert.Equal(AndroidEditorConfiguration.ImeActionDone, pwCfg.ImeActionCode);

        // Switch dynamically to VisiblePassword while focused -> triggers RestartInput
        androidIme.UpdateOptions(TextInputOptions.VisiblePassword);
        Assert.Equal(1, androidIme.RestartInputRequestCount);
        Assert.Equal(1, androidAdapter.RestartCalls);
        var visPwCfg = androidIme.GetActiveEditorConfiguration();
        Assert.Equal(
            AndroidEditorConfiguration.TypeClassText
            | AndroidEditorConfiguration.TypeTextVariationVisiblePassword
            | AndroidEditorConfiguration.TypeTextFlagNoSuggestions,
            visPwCfg.InputTypeFlags);
        Assert.True(visPwCfg.NoPersonalizedLearning);

        // Verify Decimal, Phone, Email, Url, Search, Multiline mappings
        Assert.Equal(
            AndroidEditorConfiguration.TypeClassNumber
            | AndroidEditorConfiguration.TypeNumberFlagDecimal
            | AndroidEditorConfiguration.TypeNumberFlagSigned,
            AndroidImeBridge.ResolveEditorConfiguration(TextInputOptions.Decimal).InputTypeFlags);
        Assert.Equal(
            AndroidEditorConfiguration.TypeClassPhone,
            AndroidImeBridge.ResolveEditorConfiguration(TextInputOptions.Phone).InputTypeFlags);
        Assert.Equal(
            AndroidEditorConfiguration.TypeClassText
            | AndroidEditorConfiguration.TypeTextVariationEmailAddress
            | AndroidEditorConfiguration.TypeTextFlagNoSuggestions,
            AndroidImeBridge.ResolveEditorConfiguration(TextInputOptions.Email).InputTypeFlags);
        var urlCfg = AndroidImeBridge.ResolveEditorConfiguration(TextInputOptions.Url);
        Assert.Equal(
            AndroidEditorConfiguration.TypeClassText
            | AndroidEditorConfiguration.TypeTextVariationUri
            | AndroidEditorConfiguration.TypeTextFlagNoSuggestions,
            urlCfg.InputTypeFlags);
        Assert.Equal(AndroidEditorConfiguration.ImeActionGo, urlCfg.ImeActionCode);
        Assert.Equal(
            AndroidEditorConfiguration.ImeActionSearch,
            AndroidImeBridge.ResolveEditorConfiguration(TextInputOptions.Search).ImeActionCode);
        var multiCfg = AndroidImeBridge.ResolveEditorConfiguration(TextInputOptions.Multiline);
        Assert.True(multiCfg.IsMultiline);
        Assert.NotEqual(0, multiCfg.InputTypeFlags & AndroidEditorConfiguration.TypeTextFlagMultiLine);
        Assert.NotEqual(0, multiCfg.ImeOptionFlags & AndroidEditorConfiguration.ImeFlagNoEnterAction);

        // 2. IosImeBridge UITextInputTraits mapping & dynamic ReloadInputViews
        var iosAdapter = new RecordingIosResponderAdapter();
        using var iosIme = new IosImeBridge(responderAdapter: iosAdapter);
        iosIme.BeginTextInput(rect, "user@wowui.dev", caretIndex: 14, TextInputOptions.Email);
        var emailTraits = iosIme.GetActiveTextInputTraits();
        Assert.Equal(IosUiKeyboardType.EmailAddress, emailTraits.KeyboardType);
        Assert.Equal(IosUiReturnKeyType.Done, emailTraits.ReturnKeyType);
        Assert.False(emailTraits.SecureTextEntry);
        Assert.Equal(IosUiTextAutocapitalizationType.None, emailTraits.AutocapitalizationType);
        Assert.Equal(IosUiTextAutocorrectionType.No, emailTraits.AutocorrectionType);

        iosIme.UpdateOptions(TextInputOptions.Password);
        Assert.Equal(1, iosIme.ReloadInputViewsRequestCount);
        Assert.Equal(1, iosAdapter.ReloadInputViewsCalls);
        var iosPwTraits = iosIme.GetActiveTextInputTraits();
        Assert.True(iosPwTraits.SecureTextEntry);
        Assert.Equal(IosUiTextAutocorrectionType.No, iosPwTraits.AutocorrectionType);

        var iosSearchTraits = IosImeBridge.ResolveTextInputTraits(TextInputOptions.Search);
        Assert.Equal(IosUiKeyboardType.WebSearch, iosSearchTraits.KeyboardType);
        Assert.Equal(IosUiReturnKeyType.Search, iosSearchTraits.ReturnKeyType);

        // 3. AdmInput (Password=true, KeyboardType, ImeAction) & AdmTextArea (Multiline) -> NodeTextInputOptionsTable
        var arena = new NodeArena();
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var root = arena.CreateNode(ElementTag.Root, "root");
        var baselineNodes = arena.ActiveCount;

        var pwInput = new AdmInput
        {
            Password = true,
            Value = "A🚀B"
        };
        pwInput.Mount(arena, root);
        scheduler.FlushFrame();

        // Grapheme-aware bullet masking: "A🚀B" has 3 graphemes (4 UTF-16 chars) -> 3 bullets!
        Assert.Equal("\u2022\u2022\u2022", arena.GetText(pwInput.InputNode));
        Assert.True(NodeTextInputOptionsTable.TryGetOptions(arena, pwInput.InputNode, out var pwNodeOpts));
        Assert.Equal(TextInputKeyboardType.Password, pwNodeOpts.KeyboardType);
        Assert.False(pwNodeOpts.AutoCapitalize);
        Assert.False(pwNodeOpts.AutoCorrect);

        // Dynamic prop change to Search + Send
        pwInput.Password = false;
        pwInput.KeyboardType = TextInputKeyboardType.Search;
        pwInput.ImeAction = TextInputActionKind.Send;
        scheduler.FlushFrame();

        var updatedOpts = NodeTextInputOptionsTable.ResolveOrDefault(arena, pwInput.RootNode.IsNone ? pwInput.InputNode : pwInput.InputNode);
        Assert.Equal(TextInputKeyboardType.Search, updatedOpts.KeyboardType);
        Assert.Equal(TextInputActionKind.Send, updatedOpts.Action);
        Assert.Equal("A🚀B", arena.GetText(pwInput.InputNode));

        var textArea = new AdmTextArea { Value = "Line 1\nLine 2" };
        textArea.Mount(arena, root);
        scheduler.FlushFrame();
        Assert.False(textArea.InputNode.IsNone);
        Assert.True(NodeTextInputOptionsTable.TryGetOptions(arena, textArea.InputNode, out var areaOpts));
        Assert.Equal(TextInputKeyboardType.Multiline, areaOpts.KeyboardType);
        Assert.Equal(TextInputActionKind.NewLine, areaOpts.Action);

        pwInput.Unmount(arena);
        pwInput.Dispose();
        textArea.Unmount(arena);
        textArea.Dispose();
        scheduler.FlushFrame();

        Assert.Equal(baselineNodes, arena.ActiveCount);
        Assert.Equal(0, NodeTextInputOptionsTable.TryGetFor(arena)?.Count ?? 0);
    }

    // =========================================================================
    // 4. MobileTouchSelectionController: LongPress Word Selection, GPU Teardrop
    //    Handle Dragging, Cut/Copy/Paste/SelectAll, Password Privacy & 0 Leaks
    // =========================================================================

    [Fact]
    public void MobileTouchSelectionController_LongPressSelectsWord_DragsTeardropHandles_ExecutesClipboardActions_AndZeroLeaks()
    {
        var clock = new ManualTimeProvider();
        var arena = new NodeArena();
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();

        var clipboard = new InMemoryClipboard();
        var haptics = new HeadlessMobileHapticsService();
        using var backend = new ImpellerRenderBackend();
        var layout = new FlexLayoutEngine(backend.TextMeasurer);
        var pipeline = new RenderFramePipeline(arena, scheduler, layout, backend);

        using var inputAmb = InputServicesAmbient.Register(arena, clipboard: clipboard, textMeasurer: backend.TextMeasurer);
        using var caretAmb = TextCaretMeasurerAmbient.Register(arena, backend.CaretMeasurer);
        using var hapticAmb = MobileHapticsAmbient.Register(arena, haptics);

        var root = arena.CreateNode(ElementTag.Root, "MobileRoot");
        StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration
        {
            Width = 390f,
            Height = 844f,
            Padding = new EdgeInsets(60f, 16f, 24f, 16f)
        });
        var focus = new FocusManager(arena);
        using var overlays = PortalOverlayManager.Create(arena, root, focus);
        pipeline.StyleRecalcHook = () => StyleResolver.ResolveDirtyTree(arena, root);

        var baselineBeforeInput = arena.ActiveCount;

        var admInput = new AdmInput
        {
            Value = "Hello WowUI Mobile"
        };
        admInput.Mount(arena, root);

        var theme = ThemeEngine.Resolve();
        var styleCache = new StyleSheetCache();
        admInput.ApplyTheme(arena, in theme, styleCache);
        _ = pipeline.TickFrame(root, 390f, 844f, 3f, 16.0);

        var activeWithMountedInput = arena.ActiveCount;
        var router = new TouchInputRouter(
            arena,
            root,
            clock,
            hitTester: (x, y) => layout.HitTest(arena, root, x, y));

        // Compute viewport X inside "WowUI" (indices [6..11))
        var inputBox = arena.GetBoxModel(admInput.InputNode).ContentBox;
        var fontSize = arena.GetVisualStyle(admInput.InputNode).FontSize;
        if (fontSize <= 0f) fontSize = 17f;
        var wowCenterOffset = backend.CaretMeasurer.MeasureCaret("Hello WowUI Mobile", 8, fontSize, float.PositiveInfinity, style: null).X;
        var pressX = inputBox.X + wowCenterOffset;
        var pressY = inputBox.Y + (inputBox.Height * 0.5f);

        // 1. 500ms LongPress on "WowUI" -> selects "WowUI", triggers haptic, mounts Left/Right teardrops + Dark Capsule Menu!
        router.ProcessTouch(new TouchPoint(1, pressX, pressY, 1f, TouchPhase.Began));
        clock.AdvanceMs(520.0);
        Assert.True(router.CheckPendingLongPress());
        router.ProcessTouch(new TouchPoint(1, pressX, pressY, 1f, TouchPhase.Ended));

        var ctrl = admInput.SelectionController!;
        Assert.NotNull(ctrl);
        Assert.True(ctrl.IsActive);
        Assert.True(ctrl.IsMenuVisible);
        Assert.True(ctrl.AreHandlesVisible);
        Assert.Equal("WowUI", admInput.EditModel.SelectedText);
        Assert.Equal(6, admInput.EditModel.SelectionStart);
        Assert.Equal(11, admInput.EditModel.SelectionEnd);
        Assert.True(haptics.TriggerCount >= 1);
        Assert.True(ctrl.CanCut);
        Assert.True(ctrl.CanCopy);
        Assert.False(ctrl.CanPaste); // Clipboard is currently empty
        Assert.True(ctrl.CanSelectAll);

        // Render a frame and verify GPU DisplayList (including nested RepaintBoundary Portal layers registered on root DisplayList)
        // contains teardrop vector paths + dark capsule rounded rect & action text!
        var vectorCmds = 0;
        var capsuleRRects = 0;
        var sawCopyText = false;
        void InspectDisplayList(DisplayList rootList, DisplayList currentList)
        {
            for (var i = 0; i < currentList.Commands.Count; i++)
            {
                var cmd = currentList.Commands[i];
                if (cmd.Kind == DisplayListCommandKind.DrawPath) vectorCmds++;
                if (cmd.Kind == DisplayListCommandKind.DrawRRect && cmd.Radius >= 15f) capsuleRRects++;
                if (cmd.Kind == DisplayListCommandKind.DrawText && cmd.Text == "Copy") sawCopyText = true;
                if (cmd.Kind == DisplayListCommandKind.DrawLayer
                    && (currentList.TryGetLayer(cmd.LayerId, out var subLayer) || rootList.TryGetLayer(cmd.LayerId, out subLayer))
                    && subLayer is not null)
                {
                    InspectDisplayList(rootList, subLayer);
                }
            }
        }

        void OnRasterFrame(DisplayList rootList) => InspectDisplayList(rootList, rootList);
        backend.RasterFrameExecuting += OnRasterFrame;
        try
        {
            pipeline.RequestFrame();
            _ = pipeline.TickFrame(root, 390f, 844f, 3f, 16.0);
            backend.Flush();
        }
        finally
        {
            backend.RasterFrameExecuting -= OnRasterFrame;
        }
        Assert.True(vectorCmds >= 2, $"Expected >= 2 GPU DrawPath commands for Left/Right teardrops, got {vectorCmds}.");
        Assert.True(capsuleRRects >= 1, $"Expected dark capsule DrawRRect command, got {capsuleRRects}.");
        Assert.True(sawCopyText, "Expected 'Copy' action rendered inside floating dark capsule menu.");

        // 2. Drag Right Teardrop Handle rightward via TouchInputRouter (with PointerCapture) to include " Mobile"!
        var rightRect = ctrl.RightHandleRect;
        var dragStartX = rightRect.X + (rightRect.Width * 0.5f);
        var dragStartY = rightRect.Y + (rightRect.Height * 0.5f);
        var endOfLineX = inputBox.X + backend.CaretMeasurer.MeasureCaret("Hello WowUI Mobile", 18, fontSize, float.PositiveInfinity, style: null).X + 8f;

        router.ProcessTouch(new TouchPoint(2, dragStartX, dragStartY, 1f, TouchPhase.Began));
        Assert.Equal(MobileSelectionHandleKind.Right, ctrl.ActiveDraggingHandle);
        clock.AdvanceMs(16.0);
        router.ProcessTouch(new TouchPoint(2, endOfLineX, dragStartY, 1f, TouchPhase.Moved));
        clock.AdvanceMs(16.0);
        router.ProcessTouch(new TouchPoint(2, endOfLineX, dragStartY, 1f, TouchPhase.Ended));
        Assert.Equal(MobileSelectionHandleKind.None, ctrl.ActiveDraggingHandle);
        Assert.Equal("WowUI Mobile", admInput.EditModel.SelectedText);

        // Drag Left Teardrop Handle leftward to index 0 ("Hello WowUI Mobile")
        var leftRect = ctrl.LeftHandleRect;
        var leftStartX = leftRect.X + (leftRect.Width * 0.5f);
        var leftStartY = leftRect.Y + (leftRect.Height * 0.5f);
        router.ProcessTouch(new TouchPoint(3, leftStartX, leftStartY, 1f, TouchPhase.Began));
        clock.AdvanceMs(16.0);
        router.ProcessTouch(new TouchPoint(3, inputBox.X - 16f, leftStartY, 1f, TouchPhase.Moved));
        clock.AdvanceMs(16.0);
        router.ProcessTouch(new TouchPoint(3, inputBox.X - 16f, leftStartY, 1f, TouchPhase.Ended));
        Assert.Equal("Hello WowUI Mobile", admInput.EditModel.SelectedText);

        // 3. Tap "Cut" button inside the floating dark capsule -> writes to clipboard, clears AdmInput, and dismisses menu!
        pipeline.RequestFrame();
        _ = pipeline.TickFrame(root, 390f, 844f, 3f, 16.0);
        Assert.False(ctrl.CutButtonNode.IsNone);
        var cutBox = arena.GetBoxModel(ctrl.CutButtonNode).BorderBox;
        router.ProcessTouch(new TouchPoint(4, cutBox.X + (cutBox.Width * 0.5f), cutBox.Y + (cutBox.Height * 0.5f), 1f, TouchPhase.Began));
        clock.AdvanceMs(25.0);
        router.ProcessTouch(new TouchPoint(4, cutBox.X + (cutBox.Width * 0.5f), cutBox.Y + (cutBox.Height * 0.5f), 1f, TouchPhase.Ended));

        Assert.False(ctrl.IsActive);
        Assert.Equal(string.Empty, admInput.Value);
        Assert.True(clipboard.TryGetText(out var cutClip));
        Assert.Equal("Hello WowUI Mobile", cutClip);
        Assert.Equal(0, overlays.Count);

        // 4. LongPress on now-empty AdmInput -> pops up Paste menu at caret (no teardrop handles since selection is empty)
        router.ProcessTouch(new TouchPoint(5, inputBox.X + 8f, pressY, 1f, TouchPhase.Began));
        clock.AdvanceMs(510.0);
        Assert.True(router.CheckPendingLongPress());
        router.ProcessTouch(new TouchPoint(5, inputBox.X + 8f, pressY, 1f, TouchPhase.Ended));

        Assert.True(ctrl.IsActive);
        Assert.True(ctrl.IsMenuVisible);
        Assert.False(ctrl.AreHandlesVisible);
        Assert.False(ctrl.PasteButtonNode.IsNone);

        pipeline.RequestFrame();
        _ = pipeline.TickFrame(root, 390f, 844f, 3f, 16.0);
        var pasteBox = arena.GetBoxModel(ctrl.PasteButtonNode).BorderBox;
        router.ProcessTouch(new TouchPoint(6, pasteBox.X + (pasteBox.Width * 0.5f), pasteBox.Y + (pasteBox.Height * 0.5f), 1f, TouchPhase.Began));
        clock.AdvanceMs(25.0);
        router.ProcessTouch(new TouchPoint(6, pasteBox.X + (pasteBox.Width * 0.5f), pasteBox.Y + (pasteBox.Height * 0.5f), 1f, TouchPhase.Ended));

        Assert.False(ctrl.IsActive);
        Assert.Equal("Hello WowUI Mobile", admInput.Value);
        Assert.Equal(activeWithMountedInput, arena.ActiveCount);

        // 5. Unmount & Dispose -> 0 leaked nodes or side-table entries
        admInput.Unmount(arena);
        admInput.Dispose();
        scheduler.FlushFrame();

        Assert.Equal(baselineBeforeInput, arena.ActiveCount);
        Assert.Equal(0, VectorPathTable.TryGetFor(arena)?.Count ?? 0);
    }

    [Fact]
    public void MobileTouchSelectionController_EnforcesPasswordAndReadOnlyPrivacy_BlocksPasswordCopyAndCut()
    {
        var arena = new NodeArena();
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();

        var clipboard = new InMemoryClipboard();
        clipboard.SetText("ExistingClipboardData");
        using var inputAmb = InputServicesAmbient.Register(arena, clipboard: clipboard);

        var root = arena.CreateNode(ElementTag.Root, "Root");
        arena.GetBoxModel(root).BorderBox = new LayoutRect(0, 0, 390, 844);
        using var overlays = PortalOverlayManager.Create(arena, root);
        var baseline = arena.ActiveCount;

        // 1. Password AdmInput: LongPress selects masked buffer, disables Cut & Copy, permits Paste
        var pwInput = new AdmInput
        {
            Password = true,
            Value = "SuperSecretToken!"
        };
        pwInput.Mount(arena, root);
        scheduler.FlushFrame();
        arena.GetBoxModel(pwInput.InputNode).BorderBox = new LayoutRect(16, 100, 300, 28);

        var pwCtrl = pwInput.SelectionController!;
        Assert.True(pwCtrl.HandleLongPress(40f, 114f));
        Assert.True(pwCtrl.IsActive);
        Assert.False(pwCtrl.CanCut);
        Assert.False(pwCtrl.CanCopy);
        Assert.True(pwCtrl.CanPaste);
        Assert.True(pwCtrl.CutButtonNode.IsNone);
        Assert.True(pwCtrl.CopyButtonNode.IsNone);
        Assert.False(pwCtrl.PasteButtonNode.IsNone);

        // Programmatic Copy / Cut attempts MUST be rejected and never overwrite clipboard with password!
        Assert.False(pwCtrl.ExecuteCopy());
        Assert.False(pwCtrl.ExecuteCut());
        Assert.True(clipboard.TryGetText(out var clipAfterBlockedCopy));
        Assert.Equal("ExistingClipboardData", clipAfterBlockedCopy);

        pwCtrl.Hide();

        // 2. ReadOnly AdmInput: permits Copy & SelectAll, disables Cut & Paste
        var roInput = new AdmInput
        {
            ReadOnly = true,
            Value = "Order #98412"
        };
        roInput.Mount(arena, root);
        scheduler.FlushFrame();
        arena.GetBoxModel(roInput.InputNode).BorderBox = new LayoutRect(16, 160, 300, 28);

        var roCtrl = roInput.SelectionController!;
        Assert.True(roCtrl.HandleDoubleTap(30f, 174f));
        Assert.Equal("Order", roInput.EditModel.SelectedText);
        Assert.False(roCtrl.CanCut);
        Assert.False(roCtrl.CanPaste);
        Assert.True(roCtrl.CanCopy);
        Assert.True(roCtrl.CanSelectAll);
        Assert.True(roCtrl.CutButtonNode.IsNone);
        Assert.True(roCtrl.PasteButtonNode.IsNone);
        Assert.False(roCtrl.CopyButtonNode.IsNone);

        Assert.True(roCtrl.ExecuteCopy());
        Assert.True(clipboard.TryGetText(out var copiedOrderWord));
        Assert.Equal("Order", copiedOrderWord);

        pwInput.Unmount(arena);
        pwInput.Dispose();
        roInput.Unmount(arena);
        roInput.Dispose();
        scheduler.FlushFrame();

        Assert.Equal(baseline, arena.ActiveCount);
    }
}
