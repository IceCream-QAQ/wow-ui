using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Style;
using Xunit;

namespace WowUI.Tests;

/// <summary>
/// Unit tests for DevTools runtime inspection controls:
/// <see cref="LayoutStacking.HitTestStack"/>, <see cref="PortalOverlayManager.IsPopupFreezeEnabled"/>,
/// and <see cref="AnimationController"/> controllable animation clock (<see cref="AnimationController.TimeScale"/>,
/// <see cref="AnimationController.IsClockFrozen"/>, <see cref="AnimationController.StepClock"/>, and
/// <see cref="AnimationController.TryGetForArena"/>).
/// </summary>
public sealed class DevToolsRuntimeControlsTests
{
    [Fact]
    public void HitTestStack_OrdersFrontToBack_AcrossPositiveZeroNegativeZIndex_NestedHierarchy_AndMatchesHitTest()
    {
        var arena = new NodeArena(64);
        var layout = new FlexLayoutEngine();

        var root = arena.CreateNode(ElementTag.Root, "Root");
        LayoutStyleTable.Edit(arena, root).Position = PositionType.Relative;
        StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration { Width = 400f, Height = 300f });

        // Stage container covering (0, 0, 300, 240)
        var stage = arena.CreateNode(ElementTag.Div, "Stage");
        LayoutStyleTable.Edit(arena, stage).Position = PositionType.Relative;
        StyleResolver.SetInlineStyle(arena, stage, new StyleDeclaration { Width = 300f, Height = 240f });
        arena.AppendChild(root, stage);

        // Negative z-index background badge (-5)
        var negSibling = arena.CreateNode(ElementTag.Div, "NegZ");
        ref var negExt = ref LayoutStyleTable.Edit(arena, negSibling);
        negExt.Position = PositionType.Absolute;
        negExt.InsetLeft = LayoutLength.Px(20f);
        negExt.InsetTop = LayoutLength.Px(20f);
        negExt.Width = LayoutLength.Px(160f);
        negExt.Height = LayoutLength.Px(160f);
        negExt.SetZIndex(-5);
        arena.AppendChild(stage, negSibling);

        // Normal-flow parent card + nested child at (20..180, 20..180)
        var normalParent = arena.CreateNode(ElementTag.Div, "NormalParent");
        StyleResolver.SetInlineStyle(arena, normalParent, new StyleDeclaration
        {
            Width = 200f,
            Height = 200f,
            Padding = EdgeInsets.All(20f)
        });
        arena.AppendChild(stage, normalParent);

        var normalChild = arena.CreateNode(ElementTag.Button, "NormalChild");
        StyleResolver.SetInlineStyle(arena, normalChild, new StyleDeclaration { Width = 140f, Height = 140f });
        arena.AppendChild(normalParent, normalChild);

        // Positioned z-index: 0 sibling
        var zeroSibling = arena.CreateNode(ElementTag.Div, "ZeroZ");
        ref var zeroExt = ref LayoutStyleTable.Edit(arena, zeroSibling);
        zeroExt.Position = PositionType.Absolute;
        zeroExt.InsetLeft = LayoutLength.Px(20f);
        zeroExt.InsetTop = LayoutLength.Px(20f);
        zeroExt.Width = LayoutLength.Px(160f);
        zeroExt.Height = LayoutLength.Px(160f);
        zeroExt.SetZIndex(0);
        arena.AppendChild(stage, zeroSibling);

        // Positive z-index siblings (z-index: 10 and z-index: 25)
        var posLow = arena.CreateNode(ElementTag.Div, "PosLow10");
        ref var posLowExt = ref LayoutStyleTable.Edit(arena, posLow);
        posLowExt.Position = PositionType.Absolute;
        posLowExt.InsetLeft = LayoutLength.Px(20f);
        posLowExt.InsetTop = LayoutLength.Px(20f);
        posLowExt.Width = LayoutLength.Px(160f);
        posLowExt.Height = LayoutLength.Px(160f);
        posLowExt.SetZIndex(10);
        arena.AppendChild(stage, posLow);

        var posHigh = arena.CreateNode(ElementTag.Div, "PosHigh25");
        ref var posHighExt = ref LayoutStyleTable.Edit(arena, posHigh);
        posHighExt.Position = PositionType.Absolute;
        posHighExt.InsetLeft = LayoutLength.Px(20f);
        posHighExt.InsetTop = LayoutLength.Px(20f);
        posHighExt.Width = LayoutLength.Px(160f);
        posHighExt.Height = LayoutLength.Px(160f);
        posHighExt.SetZIndex(25);
        arena.AppendChild(stage, posHigh);

        var posHighChild = arena.CreateNode(ElementTag.Span, "PosHigh25Child");
        StyleResolver.SetInlineStyle(arena, posHighChild, new StyleDeclaration { Width = 100f, Height = 100f });
        arena.AppendChild(posHigh, posHighChild);

        layout.ComputeLayout(arena, root, 400f, 300f);

        // Pre-populate with stale entry to verify HitTestStack clears results first.
        var results = new List<NodeId> { root };
        LayoutStacking.HitTestStack(arena, root, 60f, 60f, results);

        var topHit = LayoutStacking.HitTest(arena, root, 60f, 60f);
        Assert.Equal(posHighChild, topHit);
        Assert.Equal(topHit, results[0]);

        // Strict front-to-back order without duplicates:
        // posHighChild -> posHigh (z:25) -> posLow (z:10) -> zeroSibling (z:0)
        // -> normalChild -> normalParent -> stage -> negSibling (z:-5, inside root stacking context because stage has no z-index) -> root.
        Assert.Equal(
            [posHighChild, posHigh, posLow, zeroSibling, normalChild, normalParent, stage, negSibling, root],
            results);
        Assert.Equal(results.Count, new HashSet<NodeId>(results).Count);

        // Outside root bounds clears results to empty.
        LayoutStacking.HitTestStack(arena, root, 500f, 500f, results);
        Assert.Empty(results);
    }

    [Fact]
    public void HitTestStack_FiltersExcludedSubtreeRoot_AndTogglesIncludeHitTestInvisible()
    {
        var arena = new NodeArena(64);
        var layout = new FlexLayoutEngine();

        var root = arena.CreateNode(ElementTag.Root, "Root");
        LayoutStyleTable.Edit(arena, root).Position = PositionType.Relative;
        StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration { Width = 500f, Height = 400f });

        var appButton = arena.CreateNode(ElementTag.Button, "AppButton");
        StyleResolver.SetInlineStyle(arena, appButton, new StyleDeclaration { Width = 240f, Height = 160f });
        arena.AppendChild(root, appButton);

        // Watermark / badge overlay marked IgnoreHitTest above appButton
        var watermarkOverlay = arena.CreateNode(ElementTag.Div, "WatermarkIgnoreHitTest");
        arena.SetBoundaries(watermarkOverlay, NodeBoundaryFlags.IgnoreHitTest);
        ref var wmExt = ref LayoutStyleTable.Edit(arena, watermarkOverlay);
        wmExt.Position = PositionType.Absolute;
        wmExt.InsetLeft = LayoutLength.Px(0f);
        wmExt.InsetTop = LayoutLength.Px(0f);
        wmExt.Width = LayoutLength.Px(240f);
        wmExt.Height = LayoutLength.Px(160f);
        wmExt.SetZIndex(50);
        arena.AppendChild(root, watermarkOverlay);

        var watermarkLabel = arena.CreateNode(ElementTag.Span, "WatermarkLabel");
        StyleResolver.SetInlineStyle(arena, watermarkLabel, new StyleDeclaration { Width = 120f, Height = 40f });
        arena.AppendChild(watermarkOverlay, watermarkLabel);

        // Display:none overlay must NEVER be included even when includeHitTestInvisible == true
        var displayNoneNode = arena.CreateNode(ElementTag.Div, "DisplayNoneOverlay");
        arena.SetBoundaries(displayNoneNode, NodeBoundaryFlags.IgnoreHitTest);
        ref var noneExt = ref LayoutStyleTable.Edit(arena, displayNoneNode);
        noneExt.Display = LayoutDisplayMode.None;
        noneExt.Position = PositionType.Absolute;
        noneExt.InsetLeft = LayoutLength.Px(0f);
        noneExt.InsetTop = LayoutLength.Px(0f);
        noneExt.Width = LayoutLength.Px(240f);
        noneExt.Height = LayoutLength.Px(160f);
        noneExt.SetZIndex(80);
        arena.AppendChild(root, displayNoneNode);

        // Docked DevTools chrome overlay sitting at z-index 9999 over the same region
        var devToolsDock = arena.CreateNode(ElementTag.Overlay, "DevToolsDock");
        ref var dockExt = ref LayoutStyleTable.Edit(arena, devToolsDock);
        dockExt.Position = PositionType.Fixed;
        dockExt.InsetLeft = LayoutLength.Px(0f);
        dockExt.InsetTop = LayoutLength.Px(0f);
        dockExt.Width = LayoutLength.Px(500f);
        dockExt.Height = LayoutLength.Px(400f);
        dockExt.SetZIndex(9999);
        arena.AppendChild(root, devToolsDock);

        var devToolsInspectorRow = arena.CreateNode(ElementTag.Div, "DevToolsInspectorRow");
        StyleResolver.SetInlineStyle(arena, devToolsInspectorRow, new StyleDeclaration { Width = 200f, Height = 100f });
        arena.AppendChild(devToolsDock, devToolsInspectorRow);

        layout.ComputeLayout(arena, root, 500f, 400f);

        var results = new List<NodeId>();

        // 1. Default (no exclusion, includeHitTestInvisible: false): DevTools dock is topmost, IgnoreHitTest is skipped.
        LayoutStacking.HitTestStack(arena, root, 40f, 20f, results);
        Assert.Equal(LayoutStacking.HitTest(arena, root, 40f, 20f), results[0]);
        Assert.Equal([devToolsInspectorRow, devToolsDock, appButton, root], results);

        // 2. Excluding DevTools dock subtree + includeHitTestInvisible: false -> appButton is topmost!
        LayoutStacking.HitTestStack(
            arena,
            root,
            40f,
            20f,
            results,
            includeHitTestInvisible: false,
            excludedSubtreeRoot: devToolsDock);
        Assert.Equal([appButton, root], results);
        Assert.DoesNotContain(devToolsDock, results);
        Assert.DoesNotContain(devToolsInspectorRow, results);
        Assert.DoesNotContain(watermarkOverlay, results);
        Assert.DoesNotContain(watermarkLabel, results);
        Assert.DoesNotContain(displayNoneNode, results);

        // 3. Excluding DevTools dock subtree + includeHitTestInvisible: true -> includes IgnoreHitTest subtree, still skips Display:None and DevTools!
        LayoutStacking.HitTestStack(
            arena,
            root,
            40f,
            20f,
            results,
            includeHitTestInvisible: true,
            excludedSubtreeRoot: devToolsDock);
        Assert.Equal([watermarkLabel, watermarkOverlay, appButton, root], results);
        Assert.DoesNotContain(displayNoneNode, results);
        Assert.DoesNotContain(devToolsDock, results);

        // 4. Passing root itself as excludedSubtreeRoot returns empty immediately.
        LayoutStacking.HitTestStack(arena, root, 40f, 20f, results, excludedSubtreeRoot: root);
        Assert.Empty(results);
    }

    [Fact]
    public void HitTestStack_HonorsScrolledAndClippedOverflowContainers_AndMatchesHitTestAcrossGrid()
    {
        var arena = new NodeArena(64);
        var layout = new FlexLayoutEngine();

        var root = arena.CreateNode(ElementTag.Root, "Root");
        LayoutStyleTable.Edit(arena, root).Position = PositionType.Relative;
        StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration { Width = 300f, Height = 240f });

        var scroller = arena.CreateNode(ElementTag.Div, "Scroller");
        LayoutStyleTable.Edit(arena, scroller).SetOverflow(OverflowMode.Scroll);
        StyleResolver.SetInlineStyle(arena, scroller, new StyleDeclaration
        {
            Width = 200f,
            Height = 100f,
            BorderRadius = 20f
        });
        arena.AppendChild(root, scroller);

        var item0 = arena.CreateNode(ElementTag.Div, "Item0");
        StyleResolver.SetInlineStyle(arena, item0, new StyleDeclaration { Width = 180f, Height = 80f });
        arena.AppendChild(scroller, item0);

        var item1 = arena.CreateNode(ElementTag.Div, "Item1");
        StyleResolver.SetInlineStyle(arena, item1, new StyleDeclaration { Width = 180f, Height = 80f });
        arena.AppendChild(scroller, item1);

        var item2 = arena.CreateNode(ElementTag.Div, "Item2");
        StyleResolver.SetInlineStyle(arena, item2, new StyleDeclaration { Width = 180f, Height = 80f });
        arena.AppendChild(scroller, item2);

        layout.ComputeLayout(arena, root, 300f, 240f);
        layout.SetScrollOffset(arena, scroller, 0f, 80f);

        var results = new List<NodeId>();

        // Viewport (50, 40) inside scroller maps to content Y = 40 + 80 = 120 -> hits item1 (80..160), not item0!
        LayoutStacking.HitTestStack(arena, root, 50f, 40f, results);
        Assert.Equal(LayoutStacking.HitTest(arena, root, 50f, 40f), results[0]);
        Assert.Equal([item1, scroller, root], results);

        // Viewport (50, 130) is below scroller's 100px clip height: item1/item2 overflow is clipped out, leaving only root!
        LayoutStacking.HitTestStack(arena, root, 50f, 130f, results);
        Assert.Equal(LayoutStacking.HitTest(arena, root, 50f, 130f), results[0]);
        Assert.Equal([root], results);

        // Viewport (2, 2) is outside the 20px rounded top-left corner of scroller's clip rect: child item1 is clipped out!
        for (var y = 2f; y < 220f; y += 25f)
        {
            for (var x = 2f; x < 280f; x += 27f)
            {
                LayoutStacking.HitTestStack(arena, root, x, y, results);
                var expectedTop = LayoutStacking.HitTest(arena, root, x, y);
                var actualTop = results.Count > 0 ? results[0] : NodeId.None;
                Assert.Equal(expectedTop, actualTop);
            }
        }
    }

    [Fact]
    public void PortalOverlayManager_IsPopupFreezeEnabled_SuppressesOutsideClickBackdropAndEscape_WhileAllowingProgrammaticClose()
    {
        var arena = new NodeArena(64);
        var layout = new FlexLayoutEngine();
        var root = arena.CreateNode(ElementTag.Root, "Root");
        using var overlays = PortalOverlayManager.Create(arena, root);

        var closedEvents = new List<(OverlayEntry Entry, OverlayDismissReason Reason)>();

        var dropdown = overlays.Open(new OverlayOptions
        {
            Kind = OverlayKind.Dropdown,
            InitialRect = new LayoutRect(100f, 100f, 160f, 120f),
            DismissOnClickOutside = true,
            DismissOnEscape = true,
            OnClosed = (e, r) => closedEvents.Add((e, r))
        });

        layout.ComputeLayout(arena, root, 600f, 400f);

        overlays.IsPopupFreezeEnabled = true;

        // 1. Inside-popup hit-testing still returns ContentHit while frozen.
        Assert.Equal(OverlayPointerOutcome.ContentHit, overlays.ProcessPointerDown(140f, 140f, out var hitInside));
        Assert.Same(dropdown, hitInside);
        Assert.False(overlays.HandlePointerDown(140f, 140f));
        Assert.True(dropdown.IsOpen);

        // 2. Outside pointer-down does NOT dismiss while frozen.
        Assert.Equal(OverlayPointerOutcome.PassThrough, overlays.ProcessPointerDown(20f, 20f, out _));
        Assert.False(overlays.HandlePointerDown(20f, 20f));
        Assert.True(dropdown.IsOpen);
        Assert.Empty(closedEvents);

        // 3. Escape key (both VirtualKey and RoutedEvent overloads) does NOT dismiss while frozen.
        Assert.False(overlays.HandleKeyDown(VirtualKey.Escape));
        var escRouted = new RoutedEvent(EventKind.KeyDown, dropdown.ContentNode) { KeyCode = (ushort)VirtualKey.Escape };
        Assert.False(overlays.HandleKeyDown(escRouted));
        Assert.False(escRouted.IsDefaultPrevented);
        Assert.True(dropdown.IsOpen);
        Assert.Empty(closedEvents);

        // 4. Backdrop-backed modal also resists backdrop click and Escape while frozen, while still blocking backdrop clicks.
        var modal = overlays.Open(new OverlayOptions
        {
            Kind = OverlayKind.Modal,
            ShowBackdrop = true,
            InitialRect = new LayoutRect(200f, 120f, 240f, 160f),
            DismissOnClickOutside = true,
            DismissOnEscape = true,
            OnClosed = (e, r) => closedEvents.Add((e, r))
        });
        layout.ComputeLayout(arena, root, 600f, 400f);

        Assert.Equal(OverlayPointerOutcome.Blocked, overlays.ProcessPointerDown(10f, 10f, out var blockedModal));
        Assert.Same(modal, blockedModal);
        Assert.True(overlays.HandlePointerDown(10f, 10f));
        Assert.False(overlays.HandleKeyDown(VirtualKey.Escape));
        Assert.True(modal.IsOpen);
        Assert.Equal(2, overlays.Count);

        // 5. Explicit programmatic Close ALWAYS succeeds even while IsPopupFreezeEnabled == true!
        Assert.True(overlays.Close(modal));
        Assert.False(modal.IsOpen);
        Assert.Single(closedEvents);
        Assert.Equal((modal, OverlayDismissReason.Programmatic), closedEvents[0]);
        Assert.True(dropdown.IsOpen);

        // 6. Disabling IsPopupFreezeEnabled restores normal Escape and outside-click light-dismissal.
        overlays.IsPopupFreezeEnabled = false;
        Assert.True(overlays.HandlePointerDown(20f, 20f));
        Assert.False(dropdown.IsOpen);
        Assert.Equal(2, closedEvents.Count);
        Assert.Equal((dropdown, OverlayDismissReason.ClickOutside), closedEvents[1]);

        var secondDropdown = overlays.Open(new OverlayOptions
        {
            Kind = OverlayKind.Dropdown,
            InitialRect = new LayoutRect(100f, 100f, 160f, 120f),
            DismissOnClickOutside = true,
            DismissOnEscape = true,
            OnClosed = (e, r) => closedEvents.Add((e, r))
        });
        Assert.True(overlays.HandleKeyDown(VirtualKey.Escape));
        Assert.False(secondDropdown.IsOpen);
        Assert.Equal((secondDropdown, OverlayDismissReason.EscapeKey), closedEvents[2]);
    }

    [Fact]
    public void AnimationController_TimeScale_FrozenClock_StepClock_AndTryGetForArena_WorkDeterministically()
    {
        var arena = new NodeArena(16);
        var root = arena.CreateNode(ElementTag.Root, "Root");
        var nodeSlow = arena.CreateNode(ElementTag.Div, "SlowBox");
        var nodeFast = arena.CreateNode(ElementTag.Div, "FastBox");
        var nodeStep = arena.CreateNode(ElementTag.Div, "StepBox");
        arena.AppendChild(root, nodeSlow);
        arena.AppendChild(root, nodeFast);
        arena.AppendChild(root, nodeStep);

        Assert.Null(AnimationController.TryGetForArena(arena));

        var controller = new AnimationController();
        controller.AttachToArena(arena);
        Assert.Same(controller, AnimationController.TryGetForArena(arena));

        // TimeScale defaults to 1.0, clamps to [0.0, 10.0], and resets NaN/Infinity to 1.0.
        Assert.Equal(1.0, controller.TimeScale);
        controller.TimeScale = -3.0;
        Assert.Equal(0.0, controller.TimeScale);
        controller.TimeScale = 42.0;
        Assert.Equal(10.0, controller.TimeScale);
        controller.TimeScale = double.NaN;
        Assert.Equal(1.0, controller.TimeScale);
        controller.TimeScale = double.PositiveInfinity;
        Assert.Equal(1.0, controller.TimeScale);
        controller.TimeScale = double.NegativeInfinity;
        Assert.Equal(1.0, controller.TimeScale);

        // 1. TimeScale = 0.25 advances 1/4 distance (100ms frame * 0.25 = 25ms out of 100ms -> 0.25)
        Assert.True(controller.StartTransition(arena, nodeSlow, AnimatableProperty.TranslateX, 0f, 100f, durationMs: 100f, easing: CssEasing.Linear));
        controller.TimeScale = 0.25;
        Assert.True(controller.Advance(arena, 100.0));
        Assert.Equal(25f, arena.GetVisualStyle(nodeSlow).TranslateX, precision: 3);
        controller.CancelAll(nodeSlow);

        // 2. TimeScale = 2.0 advances 2x distance (25ms frame * 2.0 = 50ms out of 100ms -> 50f)
        Assert.True(controller.StartTransition(arena, nodeFast, AnimatableProperty.TranslateX, 0f, 100f, durationMs: 100f, easing: CssEasing.Linear));
        controller.TimeScale = 2.0;
        Assert.True(controller.Advance(arena, 25.0));
        Assert.Equal(50f, arena.GetVisualStyle(nodeFast).TranslateX, precision: 3);
        controller.CancelAll(nodeFast);

        // 3. IsClockFrozen = true pauses Advance(...) (returning false and holding values steady),
        //    while StepClock(arena, 16.6667) advances exact unscaled frame steps!
        controller.Registry.Register(new KeyframeAnimation(
            "linearSlide",
            [
                new KeyframeStop(0f) { TranslateY = 0f },
                new KeyframeStop(1f) { TranslateY = 100f }
            ]));

        Assert.True(controller.StartTransition(arena, nodeStep, AnimatableProperty.Opacity, 0f, 1f, durationMs: 100f, easing: CssEasing.Linear));
        Assert.True(controller.StartAnimation(arena, nodeStep, new AnimationSpec("linearSlide", durationMs: 100f, easing: CssEasing.Linear, fillMode: AnimationFillMode.Forwards)));

        controller.TimeScale = 2.0;
        controller.IsClockFrozen = true;

        // Advance while frozen returns false and holds both transition and keyframe values steady at 0.
        bool advancedWhileFrozen = controller.Advance(arena, 50.0);
        Assert.False(advancedWhileFrozen);
        Assert.Equal(0f, arena.GetVisualStyle(nodeStep).Opacity, precision: 4);
        Assert.Equal(0f, arena.GetVisualStyle(nodeStep).TranslateY, precision: 4);

        // StepClock advances by exact unscaled 16.6667ms (ignoring TimeScale = 2.0!) even while frozen.
        Assert.True(controller.StepClock(arena, 16.6667));
        Assert.Equal(0.166667f, arena.GetVisualStyle(nodeStep).Opacity, precision: 4);
        Assert.Equal(16.6667f, arena.GetVisualStyle(nodeStep).TranslateY, precision: 3);

        // Second manual step reaches 33.3334ms -> 0.333334 opacity, 33.3334px translateY.
        Assert.True(controller.StepClock(arena, 16.6667));
        Assert.Equal(0.333334f, arena.GetVisualStyle(nodeStep).Opacity, precision: 4);
        Assert.Equal(33.3334f, arena.GetVisualStyle(nodeStep).TranslateY, precision: 3);

        // Advance while still frozen remains a no-op returning false.
        Assert.False(controller.Advance(arena, 40.0));
        Assert.Equal(0.333334f, arena.GetVisualStyle(nodeStep).Opacity, precision: 4);

        // Unfreezing resumes scaled automatic progression (20ms * 2.0 = +40ms -> total 73.3334ms).
        controller.IsClockFrozen = false;
        Assert.True(controller.Advance(arena, 20.0));
        Assert.Equal(0.733334f, arena.GetVisualStyle(nodeStep).Opacity, precision: 4);
        Assert.Equal(73.3334f, arena.GetVisualStyle(nodeStep).TranslateY, precision: 3);

        // Step remaining time to completion and verify StepClock returns false once idle.
        controller.IsClockFrozen = true;
        Assert.True(controller.StepClock(arena, 30.0));
        Assert.Equal(1f, arena.GetVisualStyle(nodeStep).Opacity, precision: 4);
        Assert.Equal(100f, arena.GetVisualStyle(nodeStep).TranslateY, precision: 3);
        Assert.False(controller.HasActiveAnimations);
        Assert.False(controller.StepClock(arena, 16.6667));
    }
}
