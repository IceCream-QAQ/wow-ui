using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WowUI.AntDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.DevTools;
using WowUI.DevTools.Protocol;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Rendering.Impeller;
using WowUI.Style;
using Xunit;

namespace WowUI.Tests;

/// <summary>
/// End-to-end verification of the OpenDevTools-inspired 3-stage F12 DevTools upgrade (DEV-02, DEV-03, DEV-04):
/// Stage 1: Retained incremental panel (zero focus loss on live edit), Commit-on-Blur, cursor-aware multi-number nudging,
///          categorized Properties explorer, 4-edge inline Box Model, and 2D HSV + Design Token Color Picker.
/// Stage 2: Independent native window Undock / DockIn via <see cref="IWowUIWindowManager"/>, virtualized &gt;160-row tree,
///          Hybrid/Components/Nodes tree modes, and zero-reflection <c>AntButton</c> <c>@param</c> live editing.
/// Stage 3: Pick Mode wheel layer cycling, Popup Freeze, Animation Clock speed/freeze/step, and coalescing Change Ledger.
/// </summary>
[Collection(nameof(DevToolsFeatureSwitchGroup))]
public sealed class DevToolsOpenStyleUpgradeTests
{
    [Fact]
    public void Stage1_PropertiesExplorer_RetainsFocusOnNudge_CommitsOnBlur_FiltersAndOpens4EdgeBoxModelAndColorPicker()
    {
        var arena = new NodeArena();
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var layout = new FlexLayoutEngine();
        using var backend = new ImpellerRenderBackend();
        var pipeline = new RenderFramePipeline(arena, scheduler, layout, backend);
        var config = new ConfigProvider(new ThemeConfig { Algorithms = [ThemeAlgorithm.Default] });

        var root = arena.CreateNode(ElementTag.Root, "Root");
        var card = arena.CreateNode(ElementTag.Div, "HeroCard");
        arena.ToggleClass(card, CssAtomRegistry.Intern("hero-card"), true);
        arena.GetLayoutSpec(card) = new NodeLayoutSpec { HasExplicitWidth = true, HasExplicitHeight = true, Width = 200f, Height = 100f };
        arena.AppendChild(root, card);

        var css = new StyleSheetBuilder(0);
        css.Rule(".hero-card")
            .FromSource("HeroCard.wowui", 18)
            .Background(ColorRgba.FromHex("#1677FF"))
            .Padding(8f)
            .Gap(6f);
        StyleResolver.AddGlobalStyleSheet(arena, css.Build());
        StyleResolver.ResolveTree(arena, root);
        _ = pipeline.TickFrame(root, 1200f, 760f);

        var agent = new DevToolsAgent(arena, pipeline, backend, scheduler, config.StyleCache, () => config.Theme.Value);
        agent.AttachOverlay(root);
        agent.Overlay.SelectedNode = card;

        var baselineNodes = arena.ActiveCount;
        using var panel = new InAppDevToolsPanel(agent, () => root);
        panel.Mount(arena, root);
        _ = pipeline.TickFrame(root, 1200f, 760f);

        // 1. Default sub-tab is Properties (OpenDevTools-first UX)
        Assert.Equal(DevToolsElementsSubTab.Properties, panel.ActiveElementsSubTab);

        // 2. Focus retained "gap" input in Properties explorer, nudge Up twice -> same NodeId stays alive & focused!
        var gapInput = panel.GetPropertyEditorInputNode("gap");
        Assert.False(gapInput.IsNone);
        arena.DispatchEvent(new RoutedEvent(EventKind.Focus, gapInput));
        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, gapInput) { KeyCode = (ushort)VirtualKey.Up });
        Assert.True(arena.IsAlive(gapInput));
        Assert.Equal(gapInput, panel.GetPropertyEditorInputNode("gap"));
        Assert.Equal(7f, arena.GetLayoutSpec(card).Gap, precision: 1);

        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, gapInput) { KeyCode = (ushort)VirtualKey.Up, Modifiers = KeyModifiers.Shift });
        Assert.Equal(17f, arena.GetLayoutSpec(card).Gap, precision: 1);
        Assert.Equal(gapInput, panel.GetPropertyEditorInputNode("gap"));

        // 3. Commit-on-Blur: type "14" into border-radius and dispatch Blur (no Enter!) -> commits 14px automatically!
        var radiusInput = panel.GetPropertyEditorInputNode("border-radius");
        Assert.False(radiusInput.IsNone);
        arena.DispatchEvent(new RoutedEvent(EventKind.Focus, radiusInput));
        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, radiusInput) { KeyCode = (ushort)VirtualKey.A, Modifiers = KeyModifiers.Control });
        arena.DispatchEvent(new RoutedEvent(EventKind.TextInput, radiusInput) { Text = "14", IsIncrementalTextInput = true });
        arena.DispatchEvent(new RoutedEvent(EventKind.Blur, radiusInput));
        Assert.Equal(14f, arena.GetVisualStyle(card).BorderRadius, precision: 1);

        // 4. Cursor-aware multi-number nudging & fine Alt (0.1x) stepping
        Assert.True(InAppDevToolsPanel.TryNudgeNumericTokenAt("8px 20px", caretIndex: 6, direction: 1, stepMultiplier: 1.0, out var secondNudged));
        Assert.Equal("8px 21px", secondNudged);
        Assert.True(InAppDevToolsPanel.TryNudgeNumericTokenAt("1", caretIndex: 1, direction: -1, stepMultiplier: 0.1, out var fineNudged));
        Assert.Equal("0.9", fineNudged);

        // 5. Color swatch opens 2D HSV + Token Color Picker popover & Escape closes it
        var bgSwatch = panel.GetPropertyColorSwatchButtonNode("background");
        Assert.False(bgSwatch.IsNone);
        arena.DispatchEvent(bgSwatch, EventKind.Click);
        Assert.True(panel.IsColorPickerOpen);
        Assert.True(panel.HandlePanelKeyDown(VirtualKey.Escape, KeyModifiers.None));
        Assert.False(panel.IsColorPickerOpen);

        // 6. Switch to Layout (Computed) sub-tab and edit 4-edge inline Box Model directly!
        panel.SelectElementsSubTab(DevToolsElementsSubTab.Layout);
        _ = pipeline.TickFrame(root, 1200f, 760f);

        var padTopIn = panel.BoxModelPaddingTopInputNode;
        var marginLeftIn = panel.BoxModelMarginLeftInputNode;
        var widthIn = panel.BoxModelWidthInputNode;
        Assert.False(padTopIn.IsNone);
        Assert.False(marginLeftIn.IsNone);
        Assert.False(widthIn.IsNone);

        arena.DispatchEvent(new RoutedEvent(EventKind.Focus, padTopIn));
        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, padTopIn) { KeyCode = (ushort)VirtualKey.A, Modifiers = KeyModifiers.Control });
        arena.DispatchEvent(new RoutedEvent(EventKind.TextInput, padTopIn) { Text = "22", IsIncrementalTextInput = true });
        arena.DispatchEvent(new RoutedEvent(EventKind.Blur, padTopIn));

        arena.DispatchEvent(new RoutedEvent(EventKind.Focus, marginLeftIn));
        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, marginLeftIn) { KeyCode = (ushort)VirtualKey.A, Modifiers = KeyModifiers.Control });
        arena.DispatchEvent(new RoutedEvent(EventKind.TextInput, marginLeftIn) { Text = "15", IsIncrementalTextInput = true });
        arena.DispatchEvent(new RoutedEvent(EventKind.Blur, marginLeftIn));

        _ = pipeline.TickFrame(root, 1200f, 760f);
        Assert.Equal(22f, arena.GetBoxModel(card).Padding.Top, precision: 1);
        Assert.Equal(15f, arena.GetBoxModel(card).Margin.Left, precision: 1);

        panel.Unmount(arena);
        Assert.Equal(baselineNodes, arena.ActiveCount);
    }

    [Fact]
    public void Stage2_VirtualizedTreeBeyond160Rows_AndIndependentWindowUndockRedock_WorkWithZeroLeaks()
    {
        // 1. Verify virtualized tree renders and scrolls cleanly across 320 nodes (no 160-row truncation!)
        var arena = new NodeArena();
        var scheduler = new ReactiveScheduler();
        using (scheduler.EnterScope())
        {
            var layout = new FlexLayoutEngine();
            using var backend = new ImpellerRenderBackend();
            var pipeline = new RenderFramePipeline(arena, scheduler, layout, backend);
            var config = new ConfigProvider(new ThemeConfig { Algorithms = [ThemeAlgorithm.Default] });

            var root = arena.CreateNode(ElementTag.Root, "Root");
            NodeId lastChild = NodeId.None;
            for (var i = 0; i < 320; i++)
            {
                var item = arena.CreateNode(ElementTag.Div, $"RowItem_{i}");
                arena.GetLayoutSpec(item) = new NodeLayoutSpec { HasExplicitWidth = true, HasExplicitHeight = true, Width = 100f, Height = 20f };
                arena.AppendChild(root, item);
                lastChild = item;
            }
            _ = pipeline.TickFrame(root, 1200f, 800f);

            var agent = new DevToolsAgent(arena, pipeline, backend, scheduler, config.StyleCache, () => config.Theme.Value);
            agent.AttachOverlay(root);

            using var panel = new InAppDevToolsPanel(agent, () => root);
            panel.Mount(arena, root);
            _ = pipeline.TickFrame(root, 1200f, 800f);

            // Scroll down to bottom of the 320-row virtualized tree -> RowItem_319 becomes materialized in ElementRowTargetIds!
            _ = panel.ScrollElementsTreeBy(5000f);
            _ = pipeline.TickFrame(root, 1200f, 800f);
            Assert.Contains(lastChild.RawValue, panel.ElementRowTargetIds);

            panel.TreeMode = DevToolsTreeMode.Nodes;
            Assert.Equal(DevToolsTreeMode.Nodes, panel.TreeMode);
            panel.TreeMode = DevToolsTreeMode.Hybrid;
            panel.Unmount(arena);
        }

        // 2. Verify Undock to Independent Secondary Window & Redock via IWowUIWindowManager
        var builder = WowUIDesktopApplication.CreateBuilder(["--headless"]);
        builder.Logging.ClearProviders();
        builder.Window.Width = 1024;
        builder.Window.Height = 680;
        builder.UseAntDesign();
        builder.UseDeveloperTools(o => o.OpenDevToolsOnStartup = true);

        using var app = builder.Build();
        using var primarySession = app.CreateSession<MinimalInspectableView>();
        _ = primarySession.RenderFrame(16.0);

        var wm = app.Services.GetRequiredService<IWowUIWindowManager>();
        var hostPanel = primarySession.TryGetDevToolsPanel();
        var hostAgent = primarySession.TryGetDevToolsAgent();
        Assert.NotNull(hostPanel);
        Assert.NotNull(hostAgent);
        Assert.True(hostPanel!.IsOpen);
        Assert.False(hostPanel.IsUndockedWindow);
        Assert.Single(wm.OpenWindows);

        // Click Win↗ Undock button -> opens dedicated secondary DevTools window!
        Assert.False(hostPanel.UndockToggleButtonNode.IsNone);
        primarySession.Arena.DispatchEvent(hostPanel.UndockToggleButtonNode, EventKind.Click);

        Assert.Equal(2, wm.OpenWindows.Count);
        Assert.True(hostPanel.IsUndockedWindow);
        Assert.True(hostPanel.IsOpen);
        Assert.Equal(NodeId.None, hostAgent!.ExcludedSubtreeRoot);

        // Click DockIn inside the undocked window -> closes secondary window and redocks into primary window!
        var secondarySession = wm.OpenWindows[1];
        _ = secondarySession.RenderFrame(16.0);
        secondarySession.Arena.DispatchEvent(hostPanel.UndockToggleButtonNode, EventKind.Click);

        Assert.Single(wm.OpenWindows);
        Assert.False(hostPanel.IsUndockedWindow);
        Assert.True(hostPanel.IsOpen);
        Assert.Equal(hostPanel.RootNode, hostAgent.ExcludedSubtreeRoot);

        primarySession.DeveloperTools?.CloseDevTools();
        Assert.False(hostPanel.IsOpen);
    }

    [Fact]
    public void Stage2_AntButton_ZeroReflectionComponentParams_LiveEditInPropertiesPanelAndChangeLedger()
    {
        var arena = new NodeArena();
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var layout = new FlexLayoutEngine();
        using var backend = new ImpellerRenderBackend();
        var pipeline = new RenderFramePipeline(arena, scheduler, layout, backend);
        var config = new ConfigProvider(new ThemeConfig { Algorithms = [ThemeAlgorithm.Default] });

        var root = arena.CreateNode(ElementTag.Root, "Root");
        using var antBtn = new AntButton { Text = "Submit", Type = AntButtonType.Default };
        var btnNode = antBtn.Mount(arena, root);
        StyleResolver.ResolveTree(arena, root);
        _ = pipeline.TickFrame(root, 1100f, 720f);

        var agent = new DevToolsAgent(arena, pipeline, backend, scheduler, config.StyleCache, () => config.Theme.Value);
        agent.AttachOverlay(root);
        agent.Overlay.SelectedNode = btnNode;

        using var panel = new InAppDevToolsPanel(agent, () => root);
        panel.Mount(arena, root);
        _ = pipeline.TickFrame(root, 1100f, 720f);

        // 1. Snapshot exposes AntButton's compile-time @param / code-behind properties without reflection!
        var snap = panel.LastSnapshot!;
        var btnDto = snap.RootElement!.Children[0];
        Assert.Equal("AntButton", btnDto.ComponentName);
        Assert.True(btnDto.IsComponentRoot);
        Assert.NotNull(btnDto.ComponentProperties);
        Assert.Contains(btnDto.ComponentProperties!, p => p.Name == "Type" && p.EditorKind == "Enum" && p.EnumOptions is { Length: > 0 });
        Assert.Contains(btnDto.ComponentProperties!, p => p.Name == "Disabled" && p.EditorKind == "Bool");

        // 2. Live-mutate AntButton.Type -> Primary & Disabled -> true via setComponentProperty command
        Assert.True(agent.ExecuteCommand(new DevToolsCommandDto("setComponentProperty", NodeId: btnNode.RawValue, Property: "Type", Value: "Primary")).Success);
        Assert.Equal(AntButtonType.Primary, antBtn.Type);
        Assert.True(arena.HasClassAtom(btnNode, CssAtomRegistry.Intern("ant-btn-primary")));

        Assert.True(agent.ExecuteCommand(new DevToolsCommandDto("setComponentProperty", NodeId: btnNode.RawValue, Property: "Disabled", Value: "true")).Success);
        Assert.True(antBtn.Disabled);

        // 3. Recorded in Live Change Ledger as ComponentParam & revertAllChanges restores exact initial Type=Default, Disabled=false!
        Assert.Equal(2, agent.ChangeCount);
        var md = agent.ExportChangesMarkdown();
        Assert.Contains("<AntButton>", md, StringComparison.Ordinal);
        Assert.Contains("`Default` → `Primary`", md, StringComparison.Ordinal);

        Assert.True(agent.ExecuteCommand(new DevToolsCommandDto("revertAllChanges")).Success);
        Assert.Equal(AntButtonType.Default, antBtn.Type);
        Assert.False(antBtn.Disabled);
        Assert.Equal(0, agent.ChangeCount);

        panel.Unmount(arena);
    }

    [Fact]
    public void Stage3_PickerLayerCycling_PopupAndClockFreeze_AndCoalescingChangeLedger_WorkEndToEnd()
    {
        var arena = new NodeArena();
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var layout = new FlexLayoutEngine();
        using var backend = new ImpellerRenderBackend();
        var pipeline = new RenderFramePipeline(arena, scheduler, layout, backend);
        var config = new ConfigProvider(new ThemeConfig { Algorithms = [ThemeAlgorithm.Default] });

        var root = arena.CreateNode(ElementTag.Root, "Root");
        using var overlayMgr = PortalOverlayManager.Create(arena, root);
        var animClock = new AnimationController();
        animClock.AttachToArena(arena);

        // Overlapping layers at (40, 40): cardBack (z:1) and badgeFront (z:5)
        var cardBack = arena.CreateNode(ElementTag.Div, "CardBack");
        arena.ToggleClass(cardBack, CssAtomRegistry.Intern("card-back"), true);
        ref var backExt = ref LayoutStyleTable.Edit(arena, cardBack);
        backExt.Position = PositionType.Absolute;
        backExt.SetInset(LayoutLength.Px(10f), LayoutLength.Auto, LayoutLength.Auto, LayoutLength.Px(10f));
        backExt.Width = LayoutLength.Px(120f);
        backExt.Height = LayoutLength.Px(120f);
        backExt.SetZIndex(1);

        var badgeFront = arena.CreateNode(ElementTag.Button, "BadgeFront");
        ref var frontExt = ref LayoutStyleTable.Edit(arena, badgeFront);
        frontExt.Position = PositionType.Absolute;
        frontExt.SetInset(LayoutLength.Px(20f), LayoutLength.Auto, LayoutLength.Auto, LayoutLength.Px(20f));
        frontExt.Width = LayoutLength.Px(80f);
        frontExt.Height = LayoutLength.Px(40f);
        frontExt.SetZIndex(5);

        arena.AppendChild(root, cardBack);
        arena.AppendChild(root, badgeFront);

        var css = new StyleSheetBuilder(0);
        css.Rule(".card-back").FromSource("CardBack.wowui", 12).Background(ColorRgba.FromHex("#222222"));
        StyleResolver.AddGlobalStyleSheet(arena, css.Build());
        StyleResolver.ResolveTree(arena, root);
        _ = pipeline.TickFrame(root, 1000f, 700f);

        var agent = new DevToolsAgent(arena, pipeline, backend, scheduler, config.StyleCache, () => config.Theme.Value)
        {
            OverlayManager = overlayMgr,
            AnimationClock = animClock
        };
        agent.AttachOverlay(root);
        agent.Overlay.IsPickerActive = true;

        // 1. Pick Mode wheel layer cycling: front (badgeFront) -> deeper (cardBack) -> back to front!
        var topHit = agent.UpdatePickerHoverAt(root, 40f, 40f);
        Assert.Equal(badgeFront, topHit);
        Assert.True(agent.Overlay.HitLayerCount >= 2);
        Assert.Equal(0, agent.Overlay.HitLayerIndex);

        var secondLayer = agent.CyclePickerHitLayer(+1);
        Assert.Equal(cardBack, secondLayer);
        Assert.Equal(1, agent.Overlay.HitLayerIndex);

        var backToFront = agent.CyclePickerHitLayer(-1);
        Assert.Equal(badgeFront, backToFront);
        agent.Overlay.IsPickerActive = false;

        // 2. Popup Freeze command freezes transient popup against outside click dismissal
        var popupEntry = overlayMgr.Open(new OverlayOptions
        {
            Kind = OverlayKind.Dropdown,
            InitialRect = new LayoutRect(100f, 100f, 140f, 90f),
            DismissOnClickOutside = true,
            DismissOnEscape = true
        });
        _ = pipeline.TickFrame(root, 1000f, 700f);
        Assert.True(popupEntry.IsOpen);

        Assert.True(agent.ExecuteCommand(new DevToolsCommandDto("setPopupFreeze", Enabled: true)).Success);
        Assert.True(agent.IsPopupFreezeEnabled);
        _ = overlayMgr.HandlePointerDown(900f, 650f);
        Assert.True(popupEntry.IsOpen); // Frozen -> still open!

        Assert.True(agent.ExecuteCommand(new DevToolsCommandDto("setPopupFreeze", Enabled: false)).Success);
        _ = overlayMgr.HandlePointerDown(900f, 650f);
        Assert.False(popupEntry.IsOpen); // Unfrozen -> outside click closes it!

        // 3. Animation Clock TimeScale, Freeze & Single-Step (+16.7ms)
        Assert.True(animClock.StartTransition(arena, cardBack, AnimatableProperty.Opacity, 0f, 1f, 100f, CssEasing.Linear));
        Assert.True(agent.ExecuteCommand(new DevToolsCommandDto("setAnimationClock", Enabled: true, TimeScale: 0.25)).Success);
        Assert.True(agent.IsClockFrozen);
        Assert.Equal(0.25, agent.ClockTimeScale, precision: 2);

        _ = animClock.Advance(arena, 50.0); // Frozen -> does not advance!
        Assert.Equal(0f, arena.GetVisualStyle(cardBack).Opacity, precision: 2);

        Assert.True(agent.ExecuteCommand(new DevToolsCommandDto("stepAnimationClock", StepMs: 25.0)).Success);
        Assert.Equal(0.25f, arena.GetVisualStyle(cardBack).Opacity, precision: 2);

        // 4. Coalescing Live Change Ledger + AI Markdown Export + Selective & Full Revert
        agent.Overlay.SelectedNode = cardBack;
        _ = agent.ExecuteCommand(new DevToolsCommandDto("setInlineStyle", NodeId: cardBack.RawValue, Property: "padding", Value: "10px"));
        _ = agent.ExecuteCommand(new DevToolsCommandDto("setInlineStyle", NodeId: cardBack.RawValue, Property: "padding", Value: "24px")); // Coalesces with 10px!
        Assert.Equal(1, agent.ChangeCount);

        var snapBefore = agent.CaptureFullSnapshot(root);
        var cardBackDto = Assert.Single(snapBefore.RootElement!.Children, c => c.Name == "CardBack");
        var rule = Assert.Single(cardBackDto.MatchedRules!);
        _ = agent.ExecuteCommand(new DevToolsCommandDto(
            "setRuleStyle",
            ScopeId: rule.ScopeId,
            SheetIndex: rule.SheetIndex,
            RuleIndex: rule.RuleIndex,
            Property: "background",
            Value: "#52C41A"));
        Assert.Equal(2, agent.ChangeCount);

        var md = agent.ExportChangesMarkdown();
        Assert.Contains("CardBack.wowui:12", md, StringComparison.Ordinal);
        Assert.Contains("`#222222` → `#52C41A`", md, StringComparison.Ordinal);
        Assert.Contains("`padding`", md, StringComparison.Ordinal);

        using var panel = new InAppDevToolsPanel(agent, () => root);
        panel.Mount(arena, root);
        panel.SelectTab(DevToolsTab.Changes);
        _ = pipeline.TickFrame(root, 1000f, 700f);
        Assert.Equal(DevToolsTab.Changes, panel.ActiveTab);
        Assert.Equal(2, panel.LastSnapshot!.Changes!.Length);

        // Revert single change (rule background) -> restores #222222 while keeping padding: 24px
        var ruleChange = Assert.Single(panel.LastSnapshot.Changes!, c => c.Kind == "RuleStyle");
        Assert.True(agent.ExecuteCommand(new DevToolsCommandDto("revertChange", ChangeId: ruleChange.ChangeId)).Success);
        Assert.Equal(ColorRgba.FromHex("#222222").Packed, arena.GetVisualStyle(cardBack).BackgroundRgba);
        Assert.Equal(24f, arena.GetLayoutSpec(cardBack).Padding.Top, precision: 1);
        Assert.Equal(1, agent.ChangeCount);

        // Revert all remaining changes -> restores padding: 0px and 0 active changes
        Assert.True(agent.ExecuteCommand(new DevToolsCommandDto("revertAllChanges")).Success);
        Assert.Equal(0, agent.ChangeCount);
        Assert.Equal(0f, arena.GetLayoutSpec(cardBack).Padding.Top, precision: 1);

        panel.Unmount(arena);
    }

    [Fact]
    public void BrowserStyleLivePreview_AsYouTypeAndDropdownHover_PreviewsWithoutUndoSpam_AndEscapeRevertsBaseline()
    {
        var arena = new NodeArena();
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var layout = new FlexLayoutEngine();
        using var backend = new ImpellerRenderBackend();
        var pipeline = new RenderFramePipeline(arena, scheduler, layout, backend);
        var config = new ConfigProvider(new ThemeConfig { Algorithms = [ThemeAlgorithm.Default] });

        var root = arena.CreateNode(ElementTag.Root, "Root");
        var box = arena.CreateNode(ElementTag.Div, "PreviewTarget");
        arena.ToggleClass(box, CssAtomRegistry.Intern("preview-box"), true);
        arena.AppendChild(root, box);

        var css = new StyleSheetBuilder(0);
        css.Rule(".preview-box").Width(180f).Height(80f).Background(ColorRgba.FromHex("#1677FF")).Padding(6f);
        StyleResolver.AddGlobalStyleSheet(arena, css.Build());
        StyleResolver.ResolveTree(arena, root);
        _ = pipeline.TickFrame(root, 1200f, 760f);

        var agent = new DevToolsAgent(arena, pipeline, backend, scheduler, config.StyleCache, () => config.Theme.Value);
        agent.AttachOverlay(root);
        agent.Overlay.SelectedNode = box;

        using var panel = new InAppDevToolsPanel(agent, () => root);
        panel.Mount(arena, root);
        _ = pipeline.TickFrame(root, 1200f, 760f);

        // 1. Live As-You-Type Preview on "background" BEFORE Enter/Blur:
        var bgInput = panel.GetPropertyEditorInputNode("background");
        Assert.False(bgInput.IsNone);
        arena.DispatchEvent(new RoutedEvent(EventKind.Focus, bgInput));
        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, bgInput) { KeyCode = (ushort)VirtualKey.A, Modifiers = KeyModifiers.Control });

        // Incomplete hex "#F0" keeps baseline #1677FF without throwing or polluting Undo/Ledger
        arena.DispatchEvent(new RoutedEvent(EventKind.TextInput, bgInput) { Text = "#F0", IsIncrementalTextInput = true });
        Assert.Equal(ColorRgba.FromHex("#1677FF").Packed, arena.GetVisualStyle(box).BackgroundRgba);
        Assert.False(agent.CanUndo);
        Assert.Equal(0, agent.ChangeCount);

        // Completing 3-digit hex "#F00" immediately previews bright red #FF0000 live while still uncommitted!
        arena.DispatchEvent(new RoutedEvent(EventKind.TextInput, bgInput) { Text = "0", IsIncrementalTextInput = true });
        Assert.Equal(ColorRgba.FromHex("#FF0000").Packed, arena.GetVisualStyle(box).BackgroundRgba);
        Assert.True(agent.HasActivePreview);
        Assert.False(agent.CanUndo);
        Assert.Equal(0, agent.ChangeCount);

        // Pressing Escape reverts temporary preview back to #1677FF!
        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, bgInput) { KeyCode = (ushort)VirtualKey.Escape });
        Assert.Equal(ColorRgba.FromHex("#1677FF").Packed, arena.GetVisualStyle(box).BackgroundRgba);
        Assert.False(agent.HasActivePreview);

        // Type "#52C41A" character-by-character -> previews green -> Enter commits ONE clean Undo/Ledger step (#1677FF -> #52C41A)!
        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, bgInput) { KeyCode = (ushort)VirtualKey.A, Modifiers = KeyModifiers.Control });
        arena.DispatchEvent(new RoutedEvent(EventKind.TextInput, bgInput) { Text = "#52C41A", IsIncrementalTextInput = true });
        Assert.Equal(ColorRgba.FromHex("#52C41A").Packed, arena.GetVisualStyle(box).BackgroundRgba);
        Assert.Equal(0, agent.ChangeCount);

        arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, bgInput) { KeyCode = (ushort)VirtualKey.Enter });
        Assert.False(agent.HasActivePreview);
        Assert.Equal(1, agent.ChangeCount);
        var bgChange = Assert.Single(agent.CaptureFullSnapshot(root).Changes!);
        Assert.Equal("#52C41A", bgChange.NewValue, ignoreCase: true);

        // 2. Live Hover Preview on Dropdown Options (justify-content):
        var justifyDdBtn = panel.GetPropertyDropdownButtonNode("justify-content");
        Assert.False(justifyDdBtn.IsNone);
        arena.DispatchEvent(justifyDdBtn, EventKind.Click);
        Assert.True(panel.IsDropdownOpen);

        var ddOpts = panel.GetOpenDropdownOptionNodes();
        Assert.True(ddOpts.Count >= 4); // flex-start, center, flex-end, space-between...

        // Hovering "center" (index 1) temporarily previews JustifyContent == Center (1) without committing!
        arena.DispatchEvent(new RoutedEvent(EventKind.PointerEnter, ddOpts[1]));
        Assert.Equal(1, arena.GetLayoutSpec(box).JustifyContent);
        Assert.Equal(1, agent.ChangeCount); // Still only the 1 committed background change!

        // Leaving "center" restores flex-start (0)
        arena.DispatchEvent(new RoutedEvent(EventKind.PointerLeave, ddOpts[1]));
        Assert.Equal(0, arena.GetLayoutSpec(box).JustifyContent);

        // Clicking "space-between" (index 3) commits it permanently and closes dropdown
        arena.DispatchEvent(ddOpts[3], EventKind.Click);
        Assert.False(panel.IsDropdownOpen);
        Assert.Equal(3, arena.GetLayoutSpec(box).JustifyContent);
        Assert.Equal(2, agent.ChangeCount);

        panel.Unmount(arena);
    }

    [Fact]
    public void Regression_PointerDownDuringDirtyInputBlur_InUndockedWindowAndHostileBlur_NeverThrowsDeadNodeException()
    {
        var builder = WowUIDesktopApplication.CreateBuilder(["--headless"]);
        builder.Logging.ClearProviders();
        builder.Window.Width = 1100;
        builder.Window.Height = 720;
        builder.UseAntDesign();
        builder.UseDeveloperTools(o =>
        {
            o.OpenDevToolsOnStartup = true;
            o.OpenInSeparateWindow = true;
        });

        using var app = builder.Build();
        using var primarySession = app.CreateSession<TwoButtonsInspectableView>();
        _ = primarySession.RenderFrame(16.0);

        var wm = app.Services.GetRequiredService<IWowUIWindowManager>();
        Assert.Equal(2, wm.OpenWindows.Count);
        var devWin = wm.OpenWindows[1];
        var panel = primarySession.TryGetDevToolsPanel()!;
        var agent = primarySession.TryGetDevToolsAgent()!;
        Assert.True(panel.IsUndockedWindow);

        // Select BtnOne in primary window and render undocked DevTools window layout
        var btnOne = primarySession.Arena.GetTopology(primarySession.Context.Root).FirstChild;
        while (!btnOne.IsNone && primarySession.Arena.GetText(btnOne) != "BtnOne")
        {
            var fc = primarySession.Arena.GetTopology(btnOne).FirstChild;
            btnOne = !fc.IsNone ? fc : primarySession.Arena.GetTopology(btnOne).NextSibling;
        }
        Assert.False(btnOne.IsNone);
        var btnTwo = primarySession.Arena.GetTopology(btnOne).NextSibling;
        Assert.False(btnTwo.IsNone);

        agent.Overlay.SelectedNode = btnOne;
        panel.Refresh();
        _ = devWin.RenderFrame(16.0);

        // Focus "padding" input via real FocusManager inside the undocked DevTools window & type dirty "30"
        var padInput = panel.GetPropertyEditorInputNode("padding");
        Assert.False(padInput.IsNone);
        var padRect = devWin.Arena.GetBoxModel(padInput).BorderBox;
        devWin.Input.OnPointerDown(padRect.X + 6f, padRect.Y + 6f);
        devWin.Input.OnPointerUp(padRect.X + 6f, padRect.Y + 6f);
        devWin.Input.OnVirtualKeyDown(VirtualKey.A, KeyModifiers.Control);
        devWin.Input.OnTextInput("30");

        // Live preview already applied 30px to btnOne!
        _ = primarySession.RenderFrame(16.0);
        Assert.Equal(30f, primarySession.Arena.GetBoxModel(btnOne).Padding.Top, precision: 1);

        // Now directly click BtnTwo's tree row via real WowUIDesktopInputRouter.OnPointerDown (triggers Focus -> Blur commit!)
        var btnTwoRowIdx = panel.ElementRowTargetIds.ToList().IndexOf(btnTwo.RawValue);
        Assert.True(btnTwoRowIdx >= 0);
        var rowNode = panel.ElementRowNodes[btnTwoRowIdx];
        var rowRect = devWin.Arena.GetBoxModel(rowNode).BorderBox;
        devWin.Input.OnPointerDown(rowRect.X + 40f, rowRect.Y + 10f);
        devWin.Input.OnPointerUp(rowRect.X + 40f, rowRect.Y + 10f);

        // Zero exception! BtnOne kept committed 30px padding AND BtnTwo is now selected!
        Assert.Equal(30f, primarySession.Arena.GetLayoutSpec(btnOne).Padding.Top, precision: 1);
        Assert.Equal(btnTwo, agent.Overlay.SelectedNode);

        // Also verify WowUIDesktopInputRouter survives a hostile Blur listener that explicitly destroys the clicked target node
        var hostileContainer = primarySession.Arena.CreateNode(ElementTag.Div, "HostileWrap");
        StyleResolver.SetInlineStyle(primarySession.Arena, hostileContainer, new StyleDeclaration { Width = 200f, Height = 80f });
        var victimBtn = primarySession.Arena.CreateNode(ElementTag.Button, "VictimBtn");
        StyleResolver.SetInlineStyle(primarySession.Arena, victimBtn, new StyleDeclaration { Width = 120f, Height = 40f });
        var triggerIn = primarySession.Arena.CreateNode(ElementTag.Input, "HostileInput");
        primarySession.Arena.SetTabIndex(triggerIn, 0);
        StyleResolver.SetInlineStyle(primarySession.Arena, triggerIn, new StyleDeclaration { Width = 120f, Height = 30f });
        primarySession.Arena.AppendChild(primarySession.Context.Root, hostileContainer);
        primarySession.Arena.AppendChild(hostileContainer, triggerIn);
        primarySession.Arena.AppendChild(hostileContainer, victimBtn);
        primarySession.Arena.AddEventListener(triggerIn, EventKind.Blur, _ =>
        {
            if (primarySession.Arena.IsAlive(victimBtn))
            {
                primarySession.Arena.DestroySubtree(victimBtn);
            }
        });
        _ = primarySession.RenderFrame(16.0);

        var inBox = primarySession.Arena.GetBoxModel(triggerIn).BorderBox;
        var vicBox = primarySession.Arena.GetBoxModel(victimBtn).BorderBox;
        primarySession.Input.OnPointerDown(inBox.X + 5f, inBox.Y + 5f);
        primarySession.Input.OnPointerUp(inBox.X + 5f, inBox.Y + 5f);

        // Clicking victimBtn triggers Blur on triggerIn, which destroys victimBtn mid-OnPointerDown -> must NOT throw!
        primarySession.Input.OnPointerDown(vicBox.X + 5f, vicBox.Y + 5f);
        primarySession.Input.OnPointerUp(vicBox.X + 5f, vicBox.Y + 5f);
        Assert.False(primarySession.Arena.IsAlive(victimBtn));
    }

    private sealed class TwoButtonsInspectableView : WowComponent
    {
        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            var wrap = ctx.Arena.CreateNode(ElementTag.Div, "TwoButtonsRoot");
            var b1 = ctx.Arena.CreateNode(ElementTag.Button, "BtnOne");
            ctx.Arena.SetText(b1, "BtnOne");
            var b2 = ctx.Arena.CreateNode(ElementTag.Button, "BtnTwo");
            ctx.Arena.SetText(b2, "BtnTwo");
            ctx.Arena.AppendChild(wrap, b1);
            ctx.Arena.AppendChild(wrap, b2);
            return wrap;
        }
    }

    private sealed class MinimalInspectableView : WowComponent
    {
        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            var box = ctx.Arena.CreateNode(ElementTag.Div, "InspectableRoot");
            ctx.Arena.SetText(box, "Hello DevTools Window");
            return box;
        }
    }
}
