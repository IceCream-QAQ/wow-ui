using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WowUI.AntDesign.Mobile;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Mobile;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Mobile;
using WowUI.Platform.Mobile.Ios;
using WowUI.Rendering.Abstractions;
using WowUI.Router;
using WowUI.Style;
using Xunit;

namespace WowUI.Tests;

/// <summary>
/// Headless verification of MOB-10c mobile host &amp; UX enhancements:
/// dual-zone top gradient luminance conflict scrim, landscape Left/Right safe-area sampling &amp; HorizontalImmersive,
/// iOS Home Indicator auto-hide contracts, soft-keyboard ScrollIntoView &amp; smooth height interpolation,
/// parent-child nested scroll handoff, interactive predictive-back RouterOutlet preview (Cancel rebound &amp; Commit no-flash),
/// system accessibility FontScale clamping + foldable DisplayPosture contracts, and Android NativeAOT symbol archiving targets.
/// </summary>
public sealed class MobileAdvancedHostTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WowUI.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate WowUI.slnx above AppContext.BaseDirectory.");
    }

    [Fact]
    public void RenderRequestedDuringHostRenderPass_IsRetained_AndSchedulesFollowUpFrame()
    {
        // GitHub Issue #30: RequestRender() issued from the host frame-rendered callback must not be dropped.
        var builder = WowUIMobileApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ConfigureMobile(m => m.Platform = TargetPlatformKind.Android);

        using var app = builder.Build();
        using var session = app.CreateSession<DualZoneHeaderRoot>();
        session.Platform.OnAppLifecycleChanged(MobileAppLifecycleState.Resumed);
        session.Platform.OnSurfaceCreated(0x3001, physicalWidth: 1080, physicalHeight: 2400, scaleFactor: 2.75f);

        var gate = new MobileRenderRequestGate();
        var immediateSchedules = 0;
        session.RenderRequested += () =>
        {
            if (gate.OnRenderRequested())
            {
                immediateSchedules++;
            }
        };

        Assert.True(gate.TryEnter());
        Assert.False(gate.TryEnter());
        var first = session.RenderFrame(forceRender: true);
        Assert.False(first.Skipped);
        session.RequestRender();
        Assert.Equal(0, immediateSchedules);
        Assert.True(gate.HasDeferredRequest);
        Assert.False(session.NeedsContinuousFrames);
        Assert.True(gate.ExitAndConsumeDeferred());
        Assert.False(gate.HasDeferredRequest);

        Assert.True(gate.TryEnter());
        Assert.False(session.RenderFrame().Skipped);
        Assert.False(gate.ExitAndConsumeDeferred());
        Assert.True(session.RenderFrame().Skipped);

        session.RequestRender();
        Assert.Equal(1, immediateSchedules);

        var repoRoot = FindRepoRoot();
        var androidSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "WowUI.Mobile", "Android", "WowUiAndroidActivity.cs"));
        var iosSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "WowUI.Mobile", "Ios", "WowUiIosViewController.cs"));
        foreach (var src in new[] { androidSrc, iosSrc })
        {
            Assert.DoesNotContain("_isRendering", src, StringComparison.Ordinal);
            Assert.Contains("_renderGate.OnRenderRequested()", src, StringComparison.Ordinal);
            Assert.Contains("_renderGate.ExitAndConsumeDeferred()", src, StringComparison.Ordinal);
            Assert.Contains("ScheduleDeferredRender()", src, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DualZoneTopGradient_AutoTopScrim_DetectsLuminanceConflict_DrawsScrim_AndPinsWhiteStatusBarIcons()
    {
        var builder = WowUIMobileApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ConfigureMobile(m =>
        {
            m.Platform = TargetPlatformKind.IOS;
            m.InitialSafeArea = new SafeAreaInsets(Top: 47f, Right: 0f, Bottom: 34f, Left: 0f);
        });

        using var app = builder.Build();
        using var session = app.CreateSession<DualZoneHeaderRoot>();
        var root = Assert.IsType<DualZoneHeaderRoot>(session.RootComponent);

        session.Platform.OnAppLifecycleChanged(MobileAppLifecycleState.Resumed);
        session.Platform.OnSurfaceCreated(0x3101, physicalWidth: 1179, physicalHeight: 2556, scaleFactor: 3f);

        DisplayList? capturedDl = null;
        session.Pipeline.OverlayPaintHook = dl =>
        {
            var snap = new DisplayList();
            snap.CopyFrom(dl);
            capturedDl = snap;
        };

        // 1. Conflicting horizontal gradient (#FFFFFF on left 15%, #0F172A on right 85%) with default AutoTopScrim = true:
        //    draws both the horizontal header gradient and the vertical protective scrim (rgba(0,0,0,0.26) -> transparent),
        //    and pins status bar icons to crisp white (Light).
        _ = session.RenderFrame(forceRender: true);
        var conflictBars = session.ResolvedSystemBars;
        Assert.True(conflictBars.DrawTopBackdrop);
        Assert.True(conflictBars.DrawTopScrim);
        Assert.True(conflictBars.UseLightStatusBarIcons);
        Assert.NotNull(capturedDl);

        var topGradientCommandCount = 0;
        for (var i = 0; i < capturedDl!.Commands.Count; i++)
        {
            var cmd = capturedDl.Commands[i];
            if (cmd.Kind == DisplayListCommandKind.DrawLinearGradientRRect
                && MathF.Abs(cmd.Rect.Y) < 0.5f
                && MathF.Abs(cmd.Rect.Height - 47f) < 0.5f)
            {
                topGradientCommandCount++;
            }
        }
        Assert.Equal(2, topGradientCommandCount);

        // 2. Opting out via AutoTopScrim = false suppresses automatic scrim overlay.
        root.SystemBars.AutoTopScrim = false;
        _ = session.RenderFrame(forceRender: true);
        Assert.False(session.ResolvedSystemBars.DrawTopScrim);

        // 3. Explicit TopScrim = true forces protective scrim and white icons even over a solid white header.
        root.SetHeaderGradient("linear-gradient(90deg, #FFFFFF, #F8FAFC)");
        root.SystemBars.TopScrim = true;
        _ = session.RenderFrame(forceRender: true);
        Assert.True(session.ResolvedSystemBars.DrawTopScrim);
        Assert.True(session.ResolvedSystemBars.UseLightStatusBarIcons);

        // 4. Non-conflicting dark-to-dark horizontal gradient with AutoTopScrim = true & TopScrim = false needs no scrim.
        root.SetHeaderGradient("linear-gradient(90deg, #1E3A8A, #0F172A)");
        root.SystemBars.TopScrim = false;
        root.SystemBars.AutoTopScrim = true;
        _ = session.RenderFrame(forceRender: true);
        Assert.False(session.ResolvedSystemBars.DrawTopScrim);
        Assert.True(session.ResolvedSystemBars.UseLightStatusBarIcons);
    }

    [Fact]
    public void LandscapeSafeArea_LeftAndRightAutoSampling_CustomColors_AndHorizontalImmersive_WorkEndToEnd()
    {
        var landscapeSafeArea = IosSafeAreaObserver.DynamicIslandLandscape; // Top=0, Right=59, Bottom=21, Left=59
        var builder = WowUIMobileApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ConfigureMobile(m =>
        {
            m.Platform = TargetPlatformKind.IOS;
            m.InitialSafeArea = landscapeSafeArea;
        });

        using var app = builder.Build();
        using var session = app.CreateSession<LandscapeSplitRoot>();
        var root = Assert.IsType<LandscapeSplitRoot>(session.RootComponent);

        session.Platform.OnAppLifecycleChanged(MobileAppLifecycleState.Resumed);
        session.Platform.OnSurfaceCreated(0x3102, physicalWidth: 2556, physicalHeight: 1179, scaleFactor: 3f);

        // 1. Default Auto mode in landscape preserves Left=59 / Right=59 padding and samples left dark rail & right coral pane.
        _ = session.RenderFrame(forceRender: true);
        Assert.Equal(59f, session.RootPadding.Left, precision: 2);
        Assert.Equal(59f, session.RootPadding.Right, precision: 2);

        var autoBars = session.ResolvedSystemBars;
        Assert.Equal(new ColorRgba(0x1E, 0x29, 0x3B, 255), autoBars.EffectiveLeftColor);
        Assert.True(autoBars.DrawLeftBackdrop);
        Assert.Equal(new ColorRgba(0xFF, 0xF7, 0xED, 255), autoBars.EffectiveRightColor);
        Assert.True(autoBars.DrawRightBackdrop);

        // 2. Explicit LeftColor / RightColor overrides switch LeftMode & RightMode to Custom.
        root.SystemBars.LeftColor = "#0F766E";
        root.SystemBars.RightColor = "#312E81";
        _ = session.RenderFrame(forceRender: true);

        var customBars = session.ResolvedSystemBars;
        Assert.Equal(MobileSystemBarColorMode.Custom, session.EffectiveSystemBars.LeftMode);
        Assert.Equal(MobileSystemBarColorMode.Custom, session.EffectiveSystemBars.RightMode);
        Assert.Equal(new ColorRgba(0x0F, 0x76, 0x6E, 255), customBars.EffectiveLeftColor);
        Assert.Equal(new ColorRgba(0x31, 0x2E, 0x81, 255), customBars.EffectiveRightColor);
        Assert.True(customBars.DrawLeftBackdrop);
        Assert.True(customBars.DrawRightBackdrop);

        // 3. HorizontalImmersive = true zeroes both Left and Right root safe-area paddings and stops drawing side backdrops.
        root.SystemBars.HorizontalImmersive = true;
        _ = session.RenderFrame(forceRender: true);

        Assert.Equal(MobileSystemBarColorMode.Immersive, session.EffectiveSystemBars.LeftMode);
        Assert.Equal(MobileSystemBarColorMode.Immersive, session.EffectiveSystemBars.RightMode);
        Assert.Equal(0f, session.RootPadding.Left, precision: 2);
        Assert.Equal(0f, session.RootPadding.Right, precision: 2);
        Assert.False(session.ResolvedSystemBars.DrawLeftBackdrop);
        Assert.False(session.ResolvedSystemBars.DrawRightBackdrop);
    }

    [Fact]
    public void IosHomeIndicatorAndDeferredEdgeGestures_PropagateAndRestoreOnUnmount()
    {
        var builder = WowUIMobileApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ConfigureMobile(m =>
        {
            m.Platform = TargetPlatformKind.IOS;
            m.InitialSafeArea = IosSafeAreaObserver.DynamicIslandPortrait;
        });

        using var app = builder.Build();
        using var session = app.CreateSession();
        session.Platform.OnAppLifecycleChanged(MobileAppLifecycleState.Resumed);
        session.Platform.OnSurfaceCreated(0x3103, physicalWidth: 1179, physicalHeight: 2556, scaleFactor: 3f);

        var events = new List<ResolvedMobileSystemBars>();
        session.SystemBarsAppearanceChanged += events.Add;

        var admBars = new AdmSystemBars
        {
            AutoHideHomeIndicator = true,
            DeferSystemEdgeGestures = true
        };
        session.Mount(admBars, ownsComponent: false);
        _ = session.RenderFrame(forceRender: true);

        Assert.True(session.EffectiveSystemBars.AutoHideHomeIndicator);
        Assert.True(session.EffectiveSystemBars.DeferSystemEdgeGestures);
        Assert.True(session.ResolvedSystemBars.AutoHideHomeIndicator);
        Assert.True(session.ResolvedSystemBars.DeferSystemEdgeGestures);
        Assert.Contains(events, static e => e.AutoHideHomeIndicator && e.DeferSystemEdgeGestures);

        admBars.AutoHideHomeIndicator = false;
        Assert.False(session.EffectiveSystemBars.AutoHideHomeIndicator);
        Assert.False(session.ResolvedSystemBars.AutoHideHomeIndicator);

        admBars.Unmount(session.Arena);
        admBars.Dispose();
        _ = session.RenderFrame(forceRender: true);
        Assert.False(session.ResolvedSystemBars.AutoHideHomeIndicator);
        Assert.False(session.ResolvedSystemBars.DeferSystemEdgeGestures);
    }

    [Fact]
    public void FocusedBottomInput_SoftKeyboardRise_AndSmoothInterpolator_AutomaticallyScrollIntoView()
    {
        var initialSafe = new SafeAreaInsets(Top: 59f, Right: 0f, Bottom: 34f, Left: 0f, KeyboardHeight: 0f);
        var builder = WowUIMobileApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ConfigureMobile(m =>
        {
            m.Platform = TargetPlatformKind.IOS;
            m.InitialSafeArea = initialSafe;
        });

        using var app = builder.Build();
        using var session = app.CreateSession<BottomInputFormRoot>();
        var root = Assert.IsType<BottomInputFormRoot>(session.RootComponent);

        session.Platform.OnAppLifecycleChanged(MobileAppLifecycleState.Resumed);
        session.Platform.OnSurfaceCreated(0x3104, physicalWidth: 1179, physicalHeight: 2556, scaleFactor: 3f); // 393 x 852 logical
        _ = session.RenderFrame(forceRender: true);

        Assert.Equal(0f, LayoutStyleTable.GetScrollState(session.Arena, root.ScrollContainerNode).ScrollOffsetY, precision: 2);
        var initialInputBox = session.Arena.GetBoxModel(root.BottomInputNode).BorderBox;
        Assert.True(initialInputBox.Bottom > 650f, $"Expected bottom input below keyboard zone initially, got {initialInputBox.Bottom:F1}.");

        // Tap the bottom input to focus it before the soft keyboard rises.
        var tapX = initialInputBox.X + (initialInputBox.Width * 0.5f);
        var tapY = initialInputBox.Y + (initialInputBox.Height * 0.5f);
        session.DispatchTouch(new TouchPoint(1, tapX, tapY, 1f, TouchPhase.Began), timestampMs: 10);
        session.DispatchTouch(new TouchPoint(1, tapX, tapY, 1f, TouchPhase.Ended), timestampMs: 26);
        Assert.Equal(root.BottomInputNode, session.Context.Focus.FocusedNode);

        // Soft keyboard rises to 300pt -> visible bottom threshold is 852 - 34 - 300 - 16 = 502pt.
        session.Platform.OnSafeAreaChanged(initialSafe with { KeyboardHeight = 300f });
        _ = session.RenderFrame(forceRender: true);

        var scrollState = LayoutStyleTable.GetScrollState(session.Arena, root.ScrollContainerNode);
        Assert.True(scrollState.ScrollOffsetY > 180f, $"Expected ScrollY to advance automatically, got {scrollState.ScrollOffsetY:F1}.");

        var postLayoutInputBox = session.Arena.GetBoxModel(root.BottomInputNode).BorderBox;
        var screenInputBottom = postLayoutInputBox.Bottom - scrollState.ScrollOffsetY;
        var comfortCeiling = 852f - 34f - 300f - 16f;
        Assert.True(
            screenInputBottom <= comfortCeiling + 1.0f,
            $"Expected focused input screen bottom ({screenInputBottom:F1}) <= comfort ceiling ({comfortCeiling:F1}).");

        // Optional 120fps smooth keyboard height interpolator advances smoothly frame-by-frame to a taller 340pt IME height.
        session.AnimateKeyboardHeight(340f, durationMs: 120f);
        Assert.True(session.IsKeyboardAnimating);
        Assert.True(session.NeedsContinuousFrames);
        for (var frame = 0; frame < 18 && session.IsKeyboardAnimating; frame++)
        {
            _ = session.RenderFrame(forceRender: false, deltaMs: 8.333);
        }
        Assert.False(session.IsKeyboardAnimating);
        Assert.Equal(340f, session.EffectiveKeyboardHeight, precision: 1);
    }

    [Fact]
    public void NestedScrollHandoff_InnerScrollBoundary_BubblesRemainingDeltaToOuterContainerBeforeOverscroll()
    {
        var builder = WowUIMobileApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ConfigureMobile(m =>
        {
            m.Platform = TargetPlatformKind.Android;
            m.InitialSafeArea = new SafeAreaInsets(0f, 0f, 0f, 0f);
        });

        using var app = builder.Build();
        using var session = app.CreateSession<NestedScrollRoot>();
        var root = Assert.IsType<NestedScrollRoot>(session.RootComponent);

        session.Platform.OnAppLifecycleChanged(MobileAppLifecycleState.Resumed);
        session.Platform.OnSurfaceCreated(0x3105, physicalWidth: 1200, physicalHeight: 2400, scaleFactor: 3f); // 400 x 800 logical
        _ = session.RenderFrame(forceRender: true);

        var innerInit = LayoutStyleTable.GetScrollState(session.Arena, root.InnerScrollNode);
        var outerInit = LayoutStyleTable.GetScrollState(session.Arena, root.OuterScrollNode);
        Assert.Equal(150f, innerInit.MaxScrollY, precision: 1); // 350 content - 200 viewport
        Assert.True(outerInit.MaxScrollY >= 400f);

        var innerBox = session.Arena.GetBoxModel(root.InnerItemTarget).BorderBox;
        var startX = innerBox.X + 40f;
        var curY = innerBox.Y + 40f;

        // Begin touch gesture inside the inner scroll container (exceed pan slop cleanly first, then measure exact deltas).
        session.DispatchTouch(new TouchPoint(7, startX, curY, 1f, TouchPhase.Began), timestampMs: 0);
        curY -= 12f; // crosses touch pan slop threshold
        session.DispatchTouch(new TouchPoint(7, startX, curY, 1f, TouchPhase.Moved), timestampMs: 8);

        var innerAfterSlop = LayoutStyleTable.GetScrollState(session.Arena, root.InnerScrollNode).ScrollOffsetY;
        var remainingInnerRoom = innerInit.MaxScrollY - innerAfterSlop;
        Assert.True(remainingInnerRoom > 100f);

        // 1. Move upward by (remainingInnerRoom - 50): strictly inner scroll container moves; outer stays at 0.
        curY -= remainingInnerRoom - 50f;
        session.DispatchTouch(new TouchPoint(7, startX, curY, 1f, TouchPhase.Moved), timestampMs: 16);

        Assert.Equal(100f, LayoutStyleTable.GetScrollState(session.Arena, root.InnerScrollNode).ScrollOffsetY, 1.5f);
        Assert.Equal(0f, LayoutStyleTable.GetScrollState(session.Arena, root.OuterScrollNode).ScrollOffsetY, 0.5f);
        Assert.Equal(0f, session.ActiveOverscrollOffsetY, 0.5f);

        // 2. Single 90px upward pan frame: inner consumes its final 50px to reach MaxScrollY (150),
        //    and hands off the unconsumed 40px remainder to outerScroll in the SAME frame (zero premature overscroll!).
        curY -= 90f;
        session.DispatchTouch(new TouchPoint(7, startX, curY, 1f, TouchPhase.Moved), timestampMs: 24);

        Assert.Equal(150f, LayoutStyleTable.GetScrollState(session.Arena, root.InnerScrollNode).ScrollOffsetY, 1.0f);
        Assert.Equal(40f, LayoutStyleTable.GetScrollState(session.Arena, root.OuterScrollNode).ScrollOffsetY, 1.5f);
        Assert.Equal(0f, session.ActiveOverscrollOffsetY, 0.5f);

        // 3. Subsequent 60px upward pan frame continues scrolling outerScroll directly (40 -> 100).
        curY -= 60f;
        session.DispatchTouch(new TouchPoint(7, startX, curY, 1f, TouchPhase.Moved), timestampMs: 32);

        Assert.Equal(150f, LayoutStyleTable.GetScrollState(session.Arena, root.InnerScrollNode).ScrollOffsetY, 1.0f);
        Assert.Equal(100f, LayoutStyleTable.GetScrollState(session.Arena, root.OuterScrollNode).ScrollOffsetY, 1.5f);

        session.DispatchTouch(new TouchPoint(7, startX, curY, 0f, TouchPhase.Ended), timestampMs: 40);
    }

    [Fact]
    public void Issue35_MidScrollUpwardSwipe_WithTouchReleasePeelRecoil_ContinuesUpwardWithoutBackwardRebound()
    {
        var builder = WowUIMobileApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ConfigureMobile(m =>
        {
            m.Platform = TargetPlatformKind.Android;
            m.InitialSafeArea = new SafeAreaInsets(0f, 0f, 0f, 0f);
            m.EnableFlingMomentum = true;
            m.EnableOverscrollBounce = true;
        });

        using var app = builder.Build();
        using var session = app.CreateSession<MidScrollStageRoot>();
        var root = Assert.IsType<MidScrollStageRoot>(session.RootComponent);

        session.Platform.OnAppLifecycleChanged(MobileAppLifecycleState.Resumed);
        session.Platform.OnSurfaceCreated(0x3501, physicalWidth: 1440, physicalHeight: 3200, scaleFactor: 3.5f);
        _ = session.RenderFrame(forceRender: true);

        var initialBounds = LayoutStyleTable.GetScrollState(session.Arena, root.StageNode);
        Assert.True(initialBounds.MaxScrollY > 1000f, $"Expected tall scrollable stage, got MaxScrollY={initialBounds.MaxScrollY:F1}.");

        // Position scroll offset squarely in the middle of the page.
        Assert.True(LayoutStyleTable.SetScrollOffset(session.Arena, root.StageNode, 0f, 420f));
        _ = session.RenderFrame(forceRender: true);

        // Case A: 120Hz upward swipe in mid-page with ACTION_UP (+6.5dp downward contact-collapse centroid jump in 3ms).
        var t = 1000.0;
        var y = 520f;
        session.DispatchTouch(new TouchPoint(0, 200f, y, 1f, TouchPhase.Began), timestampMs: t);
        for (var step = 0; step < 6; step++)
        {
            t += 8.333;
            y -= 22f;
            session.DispatchTouch(new TouchPoint(0, 200f, y, 1f, TouchPhase.Moved), timestampMs: t);
        }

        var offsetAtSwipeEndA = LayoutStyleTable.GetScrollState(session.Arena, root.StageNode).ScrollOffsetY;
        Assert.True(offsetAtSwipeEndA > 520f && offsetAtSwipeEndA < initialBounds.MaxScrollY - 300f);

        // Finger lifts off with a +6.5dp downward shift on TouchPhase.Ended (ACTION_UP).
        session.DispatchTouch(new TouchPoint(0, 200f, y + 6.5f, 0f, TouchPhase.Ended), timestampMs: t + 3.0);

        Assert.Equal(0f, session.ActiveOverscrollOffsetY, precision: 3);
        Assert.False(session.IsOverscrollRebounding);
        Assert.True(session.IsFlingActive);

        var prevOffsetA = offsetAtSwipeEndA;
        for (var frame = 0; frame < 15; frame++)
        {
            _ = session.RenderFrame(forceRender: false, deltaMs: 8.333);
            var curOffset = LayoutStyleTable.GetScrollState(session.Arena, root.StageNode).ScrollOffsetY;
            Assert.True(curOffset >= prevOffsetA - 0.01f, $"Expected monotonic upward coasting (no backward rebound), got {prevOffsetA:F2} -> {curOffset:F2}.");
            Assert.Equal(0f, session.ActiveOverscrollOffsetY, precision: 3);
            prevOffsetA = curOffset;
        }
        Assert.True(prevOffsetA > offsetAtSwipeEndA + 40f);

        // Case B: Reset to mid-page; 120Hz upward swipe where final 2 ACTION_MOVE samples exhibit +3.8dp and +2.6dp thumb-pad peel recoil.
        session.CancelFlingMomentum();
        Assert.True(LayoutStyleTable.SetScrollOffset(session.Arena, root.StageNode, 0f, 400f));
        _ = session.RenderFrame(forceRender: true);

        t = 2000.0;
        y = 540f;
        session.DispatchTouch(new TouchPoint(0, 200f, y, 1f, TouchPhase.Began), timestampMs: t);
        for (var step = 0; step < 6; step++)
        {
            t += 8.333;
            y -= 24f;
            session.DispatchTouch(new TouchPoint(0, 200f, y, 1f, TouchPhase.Moved), timestampMs: t);
        }
        // Final two ACTION_MOVE peel samples (+3.8dp, +2.6dp = +6.4dp <= 8dp over ~14ms) right before lift.
        t += 7.0;
        y += 3.8f;
        session.DispatchTouch(new TouchPoint(0, 200f, y, 0.4f, TouchPhase.Moved), timestampMs: t);
        t += 7.0;
        y += 2.6f;
        session.DispatchTouch(new TouchPoint(0, 200f, y, 0.2f, TouchPhase.Moved), timestampMs: t);
        var offsetBeforeReleaseB = LayoutStyleTable.GetScrollState(session.Arena, root.StageNode).ScrollOffsetY;
        session.DispatchTouch(new TouchPoint(0, 200f, y + 2.0f, 0f, TouchPhase.Ended), timestampMs: t + 2.5);

        Assert.False(session.IsOverscrollRebounding);
        Assert.Equal(0f, session.ActiveOverscrollOffsetY, precision: 3);
        Assert.True(session.IsFlingActive);

        var prevOffsetB = offsetBeforeReleaseB;
        for (var frame = 0; frame < 15; frame++)
        {
            _ = session.RenderFrame(forceRender: false, deltaMs: 8.333);
            var curOffset = LayoutStyleTable.GetScrollState(session.Arena, root.StageNode).ScrollOffsetY;
            Assert.True(curOffset >= prevOffsetB - 0.01f, $"Expected upward fling recovery instead of downward rebound, got {prevOffsetB:F2} -> {curOffset:F2}.");
            prevOffsetB = curOffset;
        }
        Assert.True(prevOffsetB > offsetBeforeReleaseB + 30f);

        // Case C: 480Hz high-sampling digitizer upward swipe followed by 8 peel micro-samples (+0.8dp each = +6.4dp) wrapping the 8-slot ring buffer.
        var highRate = default(TouchVelocityTracker);
        var ht = 3000.0;
        var hy = 600f;
        highRate.AddSample(180f, hy, ht);
        for (var i = 0; i < 20; i++)
        {
            ht += 2.08;
            hy -= 6.5f;
            highRate.AddSample(180f, hy, ht);
        }
        for (var i = 0; i < 8; i++)
        {
            ht += 2.08;
            hy += 0.8f;
            highRate.AddSample(180f, hy, ht);
        }
        var (_, highRateVy) = highRate.GetVelocity(ht + 1.5);
        Assert.True(highRateVy < -1200f, $"Expected preserved negative (upward) velocity after 480Hz peel wraparound, got {highRateVy:F1}.");

        // Case D: Mid-page upward drag -> stationary pause (> 45ms) -> thumb peel on lift (+5.5dp Moved + +3.5dp Ended) must stay still (0 fling).
        session.CancelFlingMomentum();
        Assert.True(LayoutStyleTable.SetScrollOffset(session.Arena, root.StageNode, 0f, 450f));
        _ = session.RenderFrame(forceRender: true);

        t = 4000.0;
        y = 500f;
        session.DispatchTouch(new TouchPoint(0, 200f, y, 1f, TouchPhase.Began), timestampMs: t);
        for (var step = 0; step < 5; step++)
        {
            t += 8.333;
            y -= 20f;
            session.DispatchTouch(new TouchPoint(0, 200f, y, 1f, TouchPhase.Moved), timestampMs: t);
        }
        // Hold stationary for 65ms (> 45ms), then peel off (+5.5dp < 8dp slop).
        t += 65.0;
        y += 5.5f;
        session.DispatchTouch(new TouchPoint(0, 200f, y, 0.3f, TouchPhase.Moved), timestampMs: t);
        var settledOffsetD = LayoutStyleTable.GetScrollState(session.Arena, root.StageNode).ScrollOffsetY;
        session.DispatchTouch(new TouchPoint(0, 200f, y + 3.5f, 0f, TouchPhase.Ended), timestampMs: t + 3.0);

        Assert.False(session.IsFlingActive);
        Assert.False(session.IsOverscrollRebounding);
        _ = session.RenderFrame(forceRender: false, deltaMs: 8.333);
        Assert.Equal(settledOffsetD, LayoutStyleTable.GetScrollState(session.Arena, root.StageNode).ScrollOffsetY, precision: 2);

        // Case E: Medium unconfirmed recoil (+11dp, between 8dp peel cap and 16dp confirmed reversal) brakes cleanly to 0 (never flings backward).
        var mediumBrake = default(TouchVelocityTracker);
        mediumBrake.AddSample(180f, 500f, 5000.0);
        mediumBrake.AddSample(180f, 470f, 5010.0);
        mediumBrake.AddSample(180f, 435f, 5020.0);
        mediumBrake.AddSample(180f, 400f, 5030.0);
        mediumBrake.AddSample(180f, 411f, 5038.0); // +11dp (< 16dp confirmed reversal)
        var (_, brakeVy) = mediumBrake.GetVelocity(5040.0);
        Assert.Equal(0f, brakeVy, precision: 3);
    }

    [Fact]
    public void Issue35_MidScrollOverscrollGuards_ClearStaleOverscrollOnDynamicGrowth_AndPreventInnerBoundaryOverscrollWhenOuterCanScroll()
    {
        var builder = WowUIMobileApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ConfigureMobile(m =>
        {
            m.Platform = TargetPlatformKind.Android;
            m.InitialSafeArea = new SafeAreaInsets(0f, 0f, 0f, 0f);
            m.EnableFlingMomentum = true;
            m.EnableOverscrollBounce = true;
        });

        using var app = builder.Build();
        using var session = app.CreateSession<NestedScrollRoot>();
        var root = Assert.IsType<NestedScrollRoot>(session.RootComponent);

        session.Platform.OnAppLifecycleChanged(MobileAppLifecycleState.Resumed);
        session.Platform.OnSurfaceCreated(0x3502, physicalWidth: 1200, physicalHeight: 2400, scaleFactor: 3f); // 400 x 800 logical
        _ = session.RenderFrame(forceRender: true);

        // 1. Sub-epsilon upward delta when inner container is at bottom boundary but outer container is in mid-range
        //    must NEVER engage overscroll on the inner container.
        Assert.True(LayoutStyleTable.SetScrollOffset(session.Arena, root.InnerScrollNode, 0f, 150f));
        Assert.True(LayoutStyleTable.SetScrollOffset(session.Arena, root.OuterScrollNode, 0f, 200f));
        _ = session.RenderFrame(forceRender: true);

        var hitBox = session.Arena.GetBoxModel(root.InnerItemTarget).BorderBox;
        var tx = hitBox.X + 30f;
        var ty = 180f; // viewport Y inside scrolled inner box (320 layout bottom - 200 outer scroll = 120..320? header=120, inner=120..320 -> screen -80..120 -> set outer=100 so inner is at 20..220!)
        Assert.True(LayoutStyleTable.SetScrollOffset(session.Arena, root.OuterScrollNode, 0f, 100f));
        _ = session.RenderFrame(forceRender: true);
        ty = 120f;

        session.DispatchTouch(new TouchPoint(3, tx, ty, 1f, TouchPhase.Began), timestampMs: 100);
        ty -= 12f; // cross pan slop upward (outer scrolls 100 -> 112)
        session.DispatchTouch(new TouchPoint(3, tx, ty, 1f, TouchPhase.Moved), timestampMs: 108);
        ty -= 0.0005f; // sub-epsilon move (> 0.0001f, <= ScrollChangeEpsilon 0.001f)
        session.DispatchTouch(new TouchPoint(3, tx, ty, 1f, TouchPhase.Moved), timestampMs: 116);
        Assert.Equal(0f, session.ActiveOverscrollOffsetY, precision: 4);
        session.DispatchTouch(new TouchPoint(3, tx, ty, 0f, TouchPhase.Ended), timestampMs: 180);
        Assert.False(session.IsOverscrollRebounding);

        // 2. Catching a bottom overscroll rebound on PointerDown, followed by dynamic content expansion (placing ScrollOffsetY in mid-page),
        //    must immediately clear the stale overscroll instead of cancelling upward fling and rebounding mid-page.
        session.CancelFlingMomentum();
        var outerMax = LayoutStyleTable.GetScrollState(session.Arena, root.OuterScrollNode).MaxScrollY;
        Assert.True(LayoutStyleTable.SetScrollOffset(session.Arena, root.OuterScrollNode, 0f, outerMax));
        _ = session.RenderFrame(forceRender: true);

        session.DispatchTouch(new TouchPoint(4, 200f, 400f, 1f, TouchPhase.Began), timestampMs: 300);
        session.DispatchTouch(new TouchPoint(4, 200f, 340f, 1f, TouchPhase.Moved), timestampMs: 316);
        Assert.True(session.ActiveOverscrollOffsetY < -5f);
        session.DispatchTouch(new TouchPoint(4, 200f, 340f, 0f, TouchPhase.Ended), timestampMs: 332);
        Assert.True(session.IsOverscrollRebounding);

        // Touch down mid-rebound (pauses IsOverscrollRebounding while ActiveOverscrollOffsetY < 0), then dynamically grow content height.
        session.DispatchTouch(new TouchPoint(5, 200f, 400f, 1f, TouchPhase.Began), timestampMs: 340);
        var extraBlock = session.Arena.CreateNode(ElementTag.Div, "dynamic-extra-content");
        StyleResolver.SetInlineStyle(session.Arena, extraBlock, new StyleDeclaration
        {
            WidthLength = CssLength.Percent(100f),
            Height = 800f
        });
        ref var extraExt = ref LayoutStyleTable.Edit(session.Arena, extraBlock);
        extraExt.HasFlexShrink = true;
        extraExt.FlexShrink = 0f;
        session.Arena.AppendChild(root.OuterScrollNode, extraBlock);
        _ = session.RenderFrame(forceRender: true);

        // Now ScrollOffsetY (~outerMax) is in the middle of the expanded page; swipe upward and release.
        session.DispatchTouch(new TouchPoint(5, 200f, 370f, 1f, TouchPhase.Moved), timestampMs: 348);
        session.DispatchTouch(new TouchPoint(5, 200f, 330f, 1f, TouchPhase.Moved), timestampMs: 356);
        var midExpandedOffset = LayoutStyleTable.GetScrollState(session.Arena, root.OuterScrollNode).ScrollOffsetY;
        session.DispatchTouch(new TouchPoint(5, 200f, 330f, 0f, TouchPhase.Ended), timestampMs: 360);

        Assert.Equal(0f, session.ActiveOverscrollOffsetY, precision: 3);
        Assert.False(session.IsOverscrollRebounding);
        Assert.True(session.IsFlingActive);
        _ = session.RenderFrame(forceRender: false, deltaMs: 16.0);
        Assert.True(LayoutStyleTable.GetScrollState(session.Arena, root.OuterScrollNode).ScrollOffsetY > midExpandedOffset);
    }

    [Fact]
    public void Issue35_MultiTouchPinchReleaseToSingleFinger_ResetsBaselineWithoutSpuriousBackwardFling()
    {
        var arena = new NodeArena();
        var root = arena.CreateNode(ElementTag.Root, "Root");
        var router = new TouchInputRouter(arena, root);
        var flings = new List<TouchScrollImpulse>();
        router.ScrollImpulseGenerated += imp =>
        {
            if (imp.IsFling)
            {
                flings.Add(imp);
            }
        };

        // Primary finger (id=0) swipes upward, then palm edge (id=1) touches down and primary finger lifts first.
        router.ProcessTouch(new TouchPoint(0, 180f, 500f, 1f, TouchPhase.Began), timestampMs: 100);
        router.ProcessTouch(new TouchPoint(0, 180f, 460f, 1f, TouchPhase.Moved), timestampMs: 110);
        router.ProcessTouch(new TouchPoint(0, 180f, 410f, 1f, TouchPhase.Moved), timestampMs: 120);
        router.ProcessTouch(new TouchPoint(1, 380f, 700f, 1f, TouchPhase.Began), timestampMs: 125);
        Assert.Equal(TouchGestureState.Pinching, router.GestureState);

        router.ProcessTouch(new TouchPoint(0, 180f, 410f, 0f, TouchPhase.Ended), timestampMs: 130);
        Assert.Equal(1, router.ActiveTouchCount);
        Assert.NotEqual(TouchGestureState.Panning, router.GestureState);

        // Palm shifts +5dp downward (< 8dp TouchSlopLogicalPx) and lifts -> must NOT pan or emit a downward fling.
        router.ProcessTouch(new TouchPoint(1, 380f, 705f, 0.5f, TouchPhase.Moved), timestampMs: 136);
        router.ProcessTouch(new TouchPoint(1, 380f, 706f, 0f, TouchPhase.Ended), timestampMs: 140);

        Assert.Empty(flings);
    }

    [Fact]
    public async Task RouterOutlet_InteractivePredictiveBack_ReboundsOnCancel_AndCommitsWithoutEnterFlash()
    {
        var builder = WowUIMobileApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ConfigureMobile(m =>
        {
            m.Platform = TargetPlatformKind.Android;
            m.InitialSafeArea = new SafeAreaInsets(0f, 0f, 0f, 0f);
        });
        builder.UseRouter(routes => routes
            .Map("/", static _ => new InteractiveRoutePage("Home"))
            .Map("/details", static _ => new InteractiveRoutePage("Details")));

        using var app = builder.Build();
        using var session = app.CreateSession();
        var router = app.Services.GetRequiredService<WowRouter>();
        var root = new InteractiveRouterHostRoot(transitionDurationMs: 200f);
        session.Mount(root, ownsComponent: false);

        session.Platform.OnAppLifecycleChanged(MobileAppLifecycleState.Resumed);
        session.Platform.OnSurfaceCreated(0x3106, physicalWidth: 1200, physicalHeight: 2400, scaleFactor: 3f); // 400 x 800 logical
        _ = session.RenderFrame(forceRender: true);

        // Navigate / -> /details and settle the forward enter transition.
        var nav = await router.NavigateAsync("/details");
        Assert.Equal(NavigationStatus.Succeeded, nav.Status);
        for (var i = 0; i < 6; i++)
        {
            _ = session.RenderFrame(forceRender: false, deltaMs: 50.0);
        }
        Assert.Equal("/details", router.CurrentLocation.Value.Path);
        Assert.Equal(0, session.Context.Animations.ActiveTransitionCount);

        var detailsNode = root.Outlet.ActiveChild!.RootNode;
        Assert.Equal(0f, session.Arena.GetVisualStyle(detailsNode).TranslateX, precision: 2);

        // 1. Interactive predictive back 0 -> 0.45 -> Cancel: translates live with viewportWidth (400px), then rebounds smoothly to 0.
        Assert.True(session.BeginInteractiveBack());
        Assert.True(session.IsInteractiveBackActive);
        session.UpdateInteractiveBack(0.45f);
        _ = session.RenderFrame(forceRender: false, deltaMs: 16.0);

        Assert.Equal(0.45f, session.InteractiveBackProgress, precision: 3);
        Assert.Equal(0.45f * 400f, session.Arena.GetVisualStyle(detailsNode).TranslateX, precision: 1);
        Assert.True(session.Arena.GetVisualStyle(detailsNode).Opacity < 0.98f);

        session.CancelInteractiveBack();
        Assert.False(session.IsInteractiveBackActive);
        Assert.Equal("/details", router.CurrentLocation.Value.Path);
        Assert.True(session.Context.Animations.HasActiveTransition(detailsNode, AnimatableProperty.TranslateX));

        for (var i = 0; i < 5; i++)
        {
            _ = session.RenderFrame(forceRender: false, deltaMs: 50.0);
        }
        Assert.Equal(0, session.Context.Animations.ActiveTransitionCount);
        Assert.Equal(0f, session.Arena.GetVisualStyle(detailsNode).TranslateX, precision: 2);
        Assert.Equal(1f, session.Arena.GetVisualStyle(detailsNode).Opacity, precision: 2);

        // 2. Interactive predictive back 0 -> 0.8 -> Commit: navigates back to "/" immediately with ZERO duplicate enter transition flash!
        Assert.True(session.BeginInteractiveBack(fromRightEdge: true));
        session.UpdateInteractiveBack(0.8f);
        _ = session.RenderFrame(forceRender: false, deltaMs: 16.0);
        Assert.Equal(0.8f * 400f, session.Arena.GetVisualStyle(detailsNode).TranslateX, precision: 1);

        Assert.True(session.CommitInteractiveBack());
        _ = session.RenderFrame(forceRender: false, deltaMs: 16.0);

        Assert.False(session.IsInteractiveBackActive);
        Assert.Equal("/", router.CurrentLocation.Value.Path);
        Assert.False(session.CanHandleBack);
        Assert.Equal(0, session.Context.Animations.ActiveTransitionCount);

        var homeNode = root.Outlet.ActiveChild!.RootNode;
        Assert.Equal(0f, session.Arena.GetVisualStyle(homeNode).TranslateX, precision: 2);
        Assert.Equal(1f, session.Arena.GetVisualStyle(homeNode).Opacity, precision: 2);
    }

    [Fact]
    public void SystemFontScale_AndFoldableDisplayPosture_ClampToMaxFontScale_ScaleRemLayout_AndVerifySymbolArchiveTargets()
    {
        var builder = WowUIMobileApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ConfigureMobile(m =>
        {
            m.Platform = TargetPlatformKind.Android;
            m.InitialSafeArea = new SafeAreaInsets(0f, 0f, 0f, 0f);
            m.EnableSystemFontScale = true;
            m.MaxFontScale = 1.35f;
        });

        using var app = builder.Build();
        using var session = app.CreateSession<RemScaledPostureRoot>();
        var root = Assert.IsType<RemScaledPostureRoot>(session.RootComponent);

        session.Platform.OnAppLifecycleChanged(MobileAppLifecycleState.Resumed);
        session.Platform.OnSurfaceCreated(0x3107, physicalWidth: 2400, physicalHeight: 2000, scaleFactor: 2f); // 1200 x 1000 logical
        _ = session.RenderFrame(forceRender: true);

        // 1. Default 1.0x FontScale -> root font-size = 16px -> 10rem x 2.5rem box measures 160 x 40.
        Assert.Equal(1f, session.EffectiveFontScale, precision: 3);
        Assert.Equal(16f, StyleResolver.GetRootFontSize(session.Arena), precision: 2);
        var boxAt1x = session.Arena.GetBoxModel(root.RemCardNode).BorderBox;
        Assert.Equal(160f, boxAt1x.Width, precision: 1);
        Assert.Equal(40f, boxAt1x.Height, precision: 1);

        // 2. Foldable HalfOpenedBook posture + 1.25x accessibility FontScale -> root font-size = 20px -> 200 x 50.
        var bookPosture = new MobileDisplayPosture(
            MobilePostureKind.HalfOpenedBook,
            MobileFoldOrientation.Vertical,
            new LayoutRect(594f, 0f, 12f, 1000f),
            FontScale: 1.25f);
        session.Platform.SetDisplayPosture(bookPosture);
        _ = session.RenderFrame(forceRender: true);

        Assert.Equal(MobilePostureKind.HalfOpenedBook, session.DisplayPosture.Posture);
        Assert.Equal(MobileFoldOrientation.Vertical, session.DisplayPosture.FoldOrientation);
        Assert.True(session.DisplayPosture.IsHalfOpened);
        Assert.True(session.DisplayPosture.HasFold);
        Assert.Equal(1.25f, session.EffectiveFontScale, precision: 3);
        Assert.Equal(1.25f, session.Context.FontScale, precision: 3);
        Assert.Equal(20f, StyleResolver.GetRootFontSize(session.Arena), precision: 2);

        var boxAt125x = session.Arena.GetBoxModel(root.RemCardNode).BorderBox;
        Assert.Equal(200f, boxAt125x.Width, precision: 1);
        Assert.Equal(50f, boxAt125x.Height, precision: 1);

        // 3. Extreme OS FontScale (1.90x) clamps to MaxFontScale (1.35x -> 21.6px root -> 216 x 54).
        session.Platform.SetFontScale(1.90f);
        _ = session.RenderFrame(forceRender: true);

        Assert.Equal(1.35f, session.EffectiveFontScale, precision: 3);
        Assert.Equal(1.35f, session.Context.FontScale, precision: 3);
        Assert.Equal(21.6f, StyleResolver.GetRootFontSize(session.Arena), precision: 2);

        var boxAtClamped = session.Arena.GetBoxModel(root.RemCardNode).BorderBox;
        Assert.Equal(216f, boxAtClamped.Width, precision: 1);
        Assert.Equal(54f, boxAtClamped.Height, precision: 1);

        // 4. Verify Android NativeAOT debug symbol archiving MSBuild targets contract.
        var repoRoot = FindRepoRoot();
        var targetsPath = Path.Combine(repoRoot, "src", "WowUI.Mobile", "buildTransitive", "WowUI.Mobile.targets");
        Assert.True(File.Exists(targetsPath));
        var targetsXml = File.ReadAllText(targetsPath);
        Assert.Contains("WowUIArchiveNativeSymbols", targetsXml, StringComparison.Ordinal);
        Assert.Contains("*.so.dbg", targetsXml, StringComparison.Ordinal);
        Assert.Contains("symbols", targetsXml, StringComparison.Ordinal);

        var mobileCsproj = File.ReadAllText(Path.Combine(repoRoot, "src", "WowUI.Mobile", "WowUI.Mobile.csproj"));
        Assert.Contains("buildTransitive\\WowUI.Mobile.targets", mobileCsproj, StringComparison.Ordinal);
    }

    private sealed class DualZoneHeaderRoot : WowComponent
    {
        private NodeId _headerNode = NodeId.None;
        private NodeArena? _arena;

        public AdmSystemBars SystemBars { get; } = new();

        public void SetHeaderGradient(string cssGradient)
        {
            if (_arena is null || _headerNode.IsNone || !_arena.IsAlive(_headerNode))
            {
                return;
            }

            var decl = StyleResolver.GetInlineStyle(_arena, _headerNode) ?? new StyleDeclaration();
            decl.BackgroundGradientCss = cssGradient;
            StyleResolver.SetInlineStyle(_arena, _headerNode, decl);
        }

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            _arena = ctx.Arena;
            var root = ctx.CreateElement(ElementTag.Div, "dual-zone-root");
            StyleResolver.SetInlineStyle(ctx.Arena, root, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                HeightLength = CssLength.Percent(100f)
            });

            ctx.MountChild(SystemBars, root, ref disposables);

            var header = ctx.CreateElement(ElementTag.Div, "dual-zone-header");
            _headerNode = header;
            StyleResolver.SetInlineStyle(ctx.Arena, header, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 52f,
                BackgroundGradientCss = "linear-gradient(90deg, #FFFFFF, #0F172A)"
            });
            ctx.AttachChild(root, header);
            return root;
        }
    }

    private sealed class LandscapeSplitRoot : WowComponent
    {
        public AdmSystemBars SystemBars { get; } = new();

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            var root = ctx.CreateElement(ElementTag.Div, "landscape-split-root");
            ref var rootSpec = ref ctx.Arena.GetLayoutSpec(root);
            rootSpec.IsFlexRow = true;
            StyleResolver.SetInlineStyle(ctx.Arena, root, new StyleDeclaration
            {
                IsFlexRow = true,
                WidthLength = CssLength.Percent(100f),
                HeightLength = CssLength.Percent(100f)
            });

            ctx.MountChild(SystemBars, root, ref disposables);

            var leftRail = ctx.CreateElement(ElementTag.Div, "landscape-left-rail");
            StyleResolver.SetInlineStyle(ctx.Arena, leftRail, new StyleDeclaration
            {
                Width = 220f,
                HeightLength = CssLength.Percent(100f),
                Background = new ColorRgba(0x1E, 0x29, 0x3B, 255)
            });
            ctx.AttachChild(root, leftRail);

            var rightMain = ctx.CreateElement(ElementTag.Div, "landscape-right-main");
            StyleResolver.SetInlineStyle(ctx.Arena, rightMain, new StyleDeclaration
            {
                FlexGrow = 1f,
                HeightLength = CssLength.Percent(100f),
                Background = new ColorRgba(0xFF, 0xF7, 0xED, 255)
            });
            ctx.AttachChild(root, rightMain);
            return root;
        }
    }

    private sealed class BottomInputFormRoot : WowComponent
    {
        public NodeId ScrollContainerNode { get; private set; } = NodeId.None;
        public NodeId BottomInputNode { get; private set; } = NodeId.None;

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            var scroll = ctx.CreateElement(ElementTag.Div, "form-scroll-container");
            ScrollContainerNode = scroll;
            StyleResolver.SetInlineStyle(ctx.Arena, scroll, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                FlexGrow = 1f
            });
            ref var scrollExt = ref LayoutStyleTable.Edit(ctx.Arena, scroll);
            scrollExt.OverflowY = OverflowMode.Scroll;
            scrollExt.HasFlexShrink = true;
            scrollExt.FlexShrink = 1f;

            var topSpacer = ctx.CreateElement(ElementTag.Div, "form-top-spacer");
            StyleResolver.SetInlineStyle(ctx.Arena, topSpacer, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 640f
            });
            ref var topExt = ref LayoutStyleTable.Edit(ctx.Arena, topSpacer);
            topExt.HasFlexShrink = true;
            topExt.FlexShrink = 0f;
            ctx.AttachChild(scroll, topSpacer);

            var input = ctx.CreateElement(ElementTag.Input, "form-bottom-input");
            BottomInputNode = input;
            ctx.Arena.SetTabIndex(input, 0);
            StyleResolver.SetInlineStyle(ctx.Arena, input, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 44f,
                Background = new ColorRgba(255, 255, 255, 255)
            });
            ref var inputExt = ref LayoutStyleTable.Edit(ctx.Arena, input);
            inputExt.HasFlexShrink = true;
            inputExt.FlexShrink = 0f;
            ctx.AttachChild(scroll, input);

            var tailSpacer = ctx.CreateElement(ElementTag.Div, "form-tail-spacer");
            StyleResolver.SetInlineStyle(ctx.Arena, tailSpacer, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 360f
            });
            ref var tailExt = ref LayoutStyleTable.Edit(ctx.Arena, tailSpacer);
            tailExt.HasFlexShrink = true;
            tailExt.FlexShrink = 0f;
            ctx.AttachChild(scroll, tailSpacer);

            return scroll;
        }
    }

    private sealed class NestedScrollRoot : WowComponent
    {
        public NodeId OuterScrollNode { get; private set; } = NodeId.None;
        public NodeId InnerScrollNode { get; private set; } = NodeId.None;
        public NodeId InnerItemTarget { get; private set; } = NodeId.None;

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            var outer = ctx.CreateElement(ElementTag.Div, "outer-scroll");
            OuterScrollNode = outer;
            StyleResolver.SetInlineStyle(ctx.Arena, outer, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 500f
            });
            LayoutStyleTable.Edit(ctx.Arena, outer).OverflowY = OverflowMode.Scroll;

            var headerBlock = ctx.CreateElement(ElementTag.Div, "outer-header-block");
            StyleResolver.SetInlineStyle(ctx.Arena, headerBlock, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 120f
            });
            ref var headerExt = ref LayoutStyleTable.Edit(ctx.Arena, headerBlock);
            headerExt.HasFlexShrink = true;
            headerExt.FlexShrink = 0f;
            ctx.AttachChild(outer, headerBlock);

            var inner = ctx.CreateElement(ElementTag.Div, "inner-scroll");
            InnerScrollNode = inner;
            StyleResolver.SetInlineStyle(ctx.Arena, inner, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 200f
            });
            ref var innerExt = ref LayoutStyleTable.Edit(ctx.Arena, inner);
            innerExt.OverflowY = OverflowMode.Scroll;
            innerExt.HasFlexShrink = true;
            innerExt.FlexShrink = 0f;
            ctx.AttachChild(outer, inner);

            var innerContent = ctx.CreateElement(ElementTag.Div, "inner-scroll-content");
            InnerItemTarget = innerContent;
            StyleResolver.SetInlineStyle(ctx.Arena, innerContent, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 350f
            });
            ref var innerContentExt = ref LayoutStyleTable.Edit(ctx.Arena, innerContent);
            innerContentExt.HasFlexShrink = true;
            innerContentExt.FlexShrink = 0f;
            ctx.AttachChild(inner, innerContent);

            var outerFooter = ctx.CreateElement(ElementTag.Div, "outer-footer-block");
            StyleResolver.SetInlineStyle(ctx.Arena, outerFooter, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 750f
            });
            ref var footerExt = ref LayoutStyleTable.Edit(ctx.Arena, outerFooter);
            footerExt.HasFlexShrink = true;
            footerExt.FlexShrink = 0f;
            ctx.AttachChild(outer, outerFooter);

            return outer;
        }
    }

    private sealed class InteractiveRouterHostRoot(float transitionDurationMs) : WowComponent
    {
        public RouterOutlet Outlet { get; } = new() { TransitionDurationMs = transitionDurationMs };

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            var root = ctx.CreateElement(ElementTag.Div, "interactive-router-root");
            StyleResolver.SetInlineStyle(ctx.Arena, root, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                HeightLength = CssLength.Percent(100f)
            });
            ctx.MountChild(Outlet, root, ref disposables);
            return root;
        }
    }

    private sealed class InteractiveRoutePage(string label) : WowComponent
    {
        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            var card = ctx.CreateElement(ElementTag.Div, $"route-page-{label}");
            StyleResolver.SetInlineStyle(ctx.Arena, card, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 300f,
                Background = new ColorRgba(255, 255, 255, 255)
            });
            var text = ctx.CreateElement(ElementTag.Text, "route-page-label");
            ctx.Arena.SetText(text, label);
            ctx.AttachChild(card, text);
            return card;
        }
    }

    private sealed class MidScrollStageRoot : WowComponent
    {
        public NodeId StageNode { get; private set; } = NodeId.None;

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            var shell = ctx.CreateElement(ElementTag.Div, "app-shell");
            StyleResolver.SetInlineStyle(ctx.Arena, shell, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                HeightLength = CssLength.Percent(100f),
                IsFlexRow = false
            });

            var topBar = ctx.CreateElement(ElementTag.Div, "top-bar");
            StyleResolver.SetInlineStyle(ctx.Arena, topBar, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 68f
            });
            ref var topExt = ref LayoutStyleTable.Edit(ctx.Arena, topBar);
            topExt.HasFlexShrink = true;
            topExt.FlexShrink = 0f;
            ctx.AttachChild(shell, topBar);

            var stage = ctx.CreateElement(ElementTag.Div, "stage");
            StageNode = stage;
            StyleResolver.SetInlineStyle(ctx.Arena, stage, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                FlexGrow = 1f,
                IsFlexRow = false
            });
            ref var stageExt = ref LayoutStyleTable.Edit(ctx.Arena, stage);
            stageExt.MinHeight = LayoutLength.Px(0f);
            stageExt.OverflowX = OverflowMode.Hidden;
            stageExt.OverflowY = OverflowMode.Scroll;
            ctx.AttachChild(shell, stage);

            var body = ctx.CreateElement(ElementTag.Div, "stage-body");
            StyleResolver.SetInlineStyle(ctx.Arena, body, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 2400f
            });
            ref var bodyExt = ref LayoutStyleTable.Edit(ctx.Arena, body);
            bodyExt.HasFlexShrink = true;
            bodyExt.FlexShrink = 0f;
            ctx.AttachChild(stage, body);

            var bottomNav = ctx.CreateElement(ElementTag.Div, "bottom-nav");
            StyleResolver.SetInlineStyle(ctx.Arena, bottomNav, new StyleDeclaration
            {
                WidthLength = CssLength.Percent(100f),
                Height = 56f
            });
            ref var navExt = ref LayoutStyleTable.Edit(ctx.Arena, bottomNav);
            navExt.HasFlexShrink = true;
            navExt.FlexShrink = 0f;
            ctx.AttachChild(shell, bottomNav);

            return shell;
        }
    }

    private sealed class RemScaledPostureRoot : WowComponent
    {
        public NodeId RemCardNode { get; private set; } = NodeId.None;

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            var root = ctx.CreateElement(ElementTag.Div, "rem-posture-root");
            var card = ctx.CreateElement(ElementTag.Div, "rem-card");
            RemCardNode = card;
            ref var ext = ref LayoutStyleTable.Edit(ctx.Arena, card);
            ext.Width = LayoutLength.FromCss(CssLength.Rem(10f));
            ext.Height = LayoutLength.FromCss(CssLength.Rem(2.5f));
            ctx.AttachChild(root, card);
            return root;
        }
    }
}
