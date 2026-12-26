using System.Globalization;
using WowUI.Controls;
using WowUI.Core;
using WowUI.DevTools.Protocol;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace WowUI.DevTools;

/// <summary>
/// Native GPU 2D HSV Spectrum + Hue/Alpha channel sliders + Before/After comparison swatch + HEX/RGBA inputs
/// + active <c>AliasToken</c> semantic swatch picker inspired by <c>OpenDevTools.Avalonia.DevColorPicker</c>.
/// Supports browser-style live temporary preview during spectrum/slider drags, swatch hovers, and HEX/RGB typing,
/// committing a single clean Undo/ChangeLedger entry on release or click. Zero node destruction on open/sync.
/// </summary>
internal sealed class DevToolsColorPickerPopup
{
    private const float SpectrumWidth = 224f;
    private const float SpectrumHeight = 116f;
    private const float SliderWidth = 178f;

    private static readonly string[] PresetHexes =
    [
        "#FFFFFF", "#D9D9D9", "#8C8C8C", "#262626", "#000000", "#1677FF",
        "#722ED1", "#13C2C2", "#52C41A", "#FAAD14", "#FA541C", "#FF4D4F"
    ];

    private static readonly string[] TokenShortNames = ["Primary", "BgCont", "BgLay", "Text", "Border"];

    private readonly RenderFramePipeline _pipeline;
    private readonly ushort _scopeId;
    private readonly ushort _inputClassAtom;
    private readonly ushort _placeholderClassAtom;
    private readonly ushort _focusedClassAtom;
    private readonly ushort _miniBtnClassAtom;
    private readonly NodeId[] _tokenButtons = new NodeId[5];
    private readonly string[] _tokenHexes = new string[5];

    private NodeArena? _arena;
    private IClipboard _clipboard = new InMemoryClipboard();
    private NodeId _popupRoot = NodeId.None;
    private NodeId _titleNode = NodeId.None;
    private NodeId _svBaseNode = NodeId.None;
    private NodeId _svThumbNode = NodeId.None;
    private NodeId _hueTrackNode = NodeId.None;
    private NodeId _hueThumbNode = NodeId.None;
    private NodeId _alphaTrackNode = NodeId.None;
    private NodeId _alphaThumbNode = NodeId.None;
    private NodeId _origSwatchBtn = NodeId.None;
    private NodeId _currSwatchNode = NodeId.None;
    private NodeId _tokenRowNode = NodeId.None;

    private DevToolsInlineInput? _hexInput;
    private DevToolsInlineInput? _rInput;
    private DevToolsInlineInput? _gInput;
    private DevToolsInlineInput? _bInput;
    private DevToolsInlineInput? _aInput;

    private ColorRgba _originalColor = new(22, 119, 255, 255);
    private ColorRgba _currentColor = new(22, 119, 255, 255);
    private float _hue;        // 0..360
    private float _saturation; // 0..1
    private float _value;      // 0..1
    private byte _alpha = 255;

    private bool _draggingSv;
    private bool _draggingHue;
    private bool _draggingAlpha;
    private Func<string, bool>? _onColorPreview;
    private Action? _onPreviewCancel;
    private Action<string>? _onColorCommitted;

    public DevToolsColorPickerPopup(
        RenderFramePipeline pipeline,
        ushort scopeId,
        ushort inputClassAtom,
        ushort placeholderClassAtom,
        ushort focusedClassAtom,
        ushort miniBtnClassAtom)
    {
        _pipeline = pipeline;
        _scopeId = scopeId;
        _inputClassAtom = inputClassAtom;
        _placeholderClassAtom = placeholderClassAtom;
        _focusedClassAtom = focusedClassAtom;
        _miniBtnClassAtom = miniBtnClassAtom;
    }

    public bool IsOpen => _arena is not null && !_popupRoot.IsNone && _arena.IsAlive(_popupRoot)
        && LayoutStyleTable.GetStyle(_arena, _popupRoot).Display != LayoutDisplayMode.None;

    public NodeId PopupNode => _popupRoot;

    public bool IsAnyInputFocused =>
        (_hexInput?.IsActivelyEditing ?? false)
        || (_rInput?.IsActivelyEditing ?? false)
        || (_gInput?.IsActivelyEditing ?? false)
        || (_bInput?.IsActivelyEditing ?? false)
        || (_aInput?.IsActivelyEditing ?? false);

    public NodeId Mount(NodeArena arena, NodeId parent, IClipboard clipboard)
    {
        _arena = arena;
        _clipboard = clipboard;

        _popupRoot = CreateNode(arena, ElementTag.Div, "DevToolsColorPickerPopup");
        ref var popExt = ref LayoutStyleTable.Edit(arena, _popupRoot);
        popExt.Display = LayoutDisplayMode.None;
        popExt.HasFlexShrink = true;
        popExt.FlexShrink = 0f;

        StyleResolver.SetInlineStyle(arena, _popupRoot, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn()
            .Padding(8f)
            .Gap(6f)
            .Background(new ColorRgba(20, 25, 36, 252))
            .Border(1f, new ColorRgba(64, 150, 255, 220))
            .BorderRadius(6f)
            .Declaration);
        arena.AppendChild(parent, _popupRoot);

        // Header: Title + Transparent + Revert + Done
        var hdr = CreateRow(arena, _popupRoot, "ColorPickerHdr", 4f);
        _titleNode = CreateNode(arena, ElementTag.Text, "ColorPickerTitle");
        StyleResolver.SetInlineStyle(arena, _titleNode, new InlineStyleBuilder(new StyleDeclaration())
            .FlexGrow(1f)
            .FontSize(11f)
            .FontWeight(600)
            .Color(new ColorRgba(145, 202, 255, 255))
            .Declaration);
        arena.SetText(_titleNode, "Color Picker");
        arena.AppendChild(hdr, _titleNode);

        var transBtn = CreateMiniButton(arena, hdr, "ColorPickerTransparent", "Transparent", () =>
        {
            ApplyRgba(new ColorRgba(0, 0, 0, 0), commit: true, previewOnly: false);
        });
        AttachSwatchHoverPreview(arena, transBtn, () => "rgba(0, 0, 0, 0)");

        CreateMiniButton(arena, hdr, "ColorPickerRevert", "Revert", () =>
        {
            ApplyRgba(_originalColor, commit: true, previewOnly: false);
        });

        CreateMiniButton(arena, hdr, "ColorPickerClose", "Done", () => Close(cancelPreview: false));

        // 2D HSV Saturation x Value Canvas
        _svBaseNode = CreateNode(arena, ElementTag.Div, "ColorPickerSvCanvas");
        ref var svExt = ref LayoutStyleTable.Edit(arena, _svBaseNode);
        svExt.Position = PositionType.Relative;
        svExt.HasFlexShrink = true;
        svExt.FlexShrink = 0f;
        svExt.SetOverflow(OverflowMode.Hidden, OverflowMode.Hidden);
        StyleResolver.SetInlineStyle(arena, _svBaseNode, new InlineStyleBuilder(new StyleDeclaration())
            .Width(SpectrumWidth)
            .Height(SpectrumHeight)
            .BorderRadius(4f)
            .Border(1f, new ColorRgba(56, 68, 92, 255))
            .Declaration);
        arena.AppendChild(_popupRoot, _svBaseNode);

        var svDarkOverlay = CreateNode(arena, ElementTag.Div, "ColorPickerSvDark");
        arena.SetBoundaries(svDarkOverlay, NodeBoundaryFlags.IgnoreHitTest);
        ref var darkExt = ref LayoutStyleTable.Edit(arena, svDarkOverlay);
        darkExt.Position = PositionType.Absolute;
        darkExt.SetInset(LayoutLength.Px(0f), LayoutLength.Px(0f), LayoutLength.Px(0f), LayoutLength.Px(0f));
        StyleResolver.SetInlineStyle(arena, svDarkOverlay, new StyleDeclaration
        {
            BackgroundGradientCss = "linear-gradient(180deg, rgba(0, 0, 0, 0), #000000)"
        });
        arena.AppendChild(_svBaseNode, svDarkOverlay);

        _svThumbNode = CreateNode(arena, ElementTag.Div, "ColorPickerSvThumb");
        arena.SetBoundaries(_svThumbNode, NodeBoundaryFlags.IgnoreHitTest);
        ref var thumbExt = ref LayoutStyleTable.Edit(arena, _svThumbNode);
        thumbExt.Position = PositionType.Absolute;
        StyleResolver.SetInlineStyle(arena, _svThumbNode, new InlineStyleBuilder(new StyleDeclaration())
            .Width(12f)
            .Height(12f)
            .BorderRadius(6f)
            .Border(2f, ColorRgba.FromHex("#FFFFFF"))
            .Background(new ColorRgba(0, 0, 0, 60))
            .Declaration);
        arena.AppendChild(_svBaseNode, _svThumbNode);

        arena.AddEventListener(_svBaseNode, EventKind.PointerDown, evt =>
        {
            _draggingSv = true;
            UpdateSvFromPointer(evt.PointerX, evt.PointerY, commitFinal: false);
            evt.StopPropagation();
        });
        arena.AddEventListener(_svBaseNode, EventKind.PointerMove, evt =>
        {
            if (!_draggingSv) return;
            UpdateSvFromPointer(evt.PointerX, evt.PointerY, commitFinal: false);
            evt.StopPropagation();
        });
        arena.AddEventListener(_svBaseNode, EventKind.PointerUp, evt =>
        {
            if (!_draggingSv) return;
            _draggingSv = false;
            UpdateSvFromPointer(evt.PointerX, evt.PointerY, commitFinal: true);
            evt.StopPropagation();
        });

        // Before/After split swatch + Hue & Alpha sliders
        var slidersRow = CreateRow(arena, _popupRoot, "ColorPickerSlidersRow", 8f);

        var compareBox = CreateNode(arena, ElementTag.Div, "ColorPickerCompare");
        ref var cmpExt = ref LayoutStyleTable.Edit(arena, compareBox);
        cmpExt.HasFlexShrink = true;
        cmpExt.FlexShrink = 0f;
        cmpExt.SetOverflow(OverflowMode.Hidden, OverflowMode.Hidden);
        StyleResolver.SetInlineStyle(arena, compareBox, new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow()
            .Width(36f)
            .Height(32f)
            .BorderRadius(4f)
            .Border(1f, new ColorRgba(72, 86, 112, 255))
            .Declaration);
        arena.AppendChild(slidersRow, compareBox);

        _origSwatchBtn = CreateNode(arena, ElementTag.Button, "ColorPickerOrigHalf");
        StyleResolver.SetInlineStyle(arena, _origSwatchBtn, new InlineStyleBuilder(new StyleDeclaration())
            .FlexGrow(1f)
            .Height(30f)
            .Border(0f, new ColorRgba(0, 0, 0, 0))
            .Declaration);
        arena.BindEvent(_origSwatchBtn, EventKind.Click, () => ApplyRgba(_originalColor, commit: true, previewOnly: false));
        arena.AppendChild(compareBox, _origSwatchBtn);

        _currSwatchNode = CreateNode(arena, ElementTag.Div, "ColorPickerCurrHalf");
        StyleResolver.SetInlineStyle(arena, _currSwatchNode, new InlineStyleBuilder(new StyleDeclaration())
            .FlexGrow(1f)
            .Height(30f)
            .Declaration);
        arena.AppendChild(compareBox, _currSwatchNode);

        var tracksCol = CreateNode(arena, ElementTag.Div, "ColorPickerTracksCol");
        StyleResolver.SetInlineStyle(arena, tracksCol, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn()
            .FlexGrow(1f)
            .Gap(6f)
            .Declaration);
        arena.AppendChild(slidersRow, tracksCol);

        // Hue slider
        _hueTrackNode = CreateSliderTrack(
            arena,
            tracksCol,
            "ColorPickerHueTrack",
            "linear-gradient(90deg, #FF0000, #FFFF00, #00FF00, #00FFFF, #0000FF, #FF00FF, #FF0000)",
            out _hueThumbNode);
        arena.AddEventListener(_hueTrackNode, EventKind.PointerDown, evt =>
        {
            _draggingHue = true;
            UpdateHueFromPointer(evt.PointerX, commitFinal: false);
            evt.StopPropagation();
        });
        arena.AddEventListener(_hueTrackNode, EventKind.PointerMove, evt =>
        {
            if (!_draggingHue) return;
            UpdateHueFromPointer(evt.PointerX, commitFinal: false);
            evt.StopPropagation();
        });
        arena.AddEventListener(_hueTrackNode, EventKind.PointerUp, evt =>
        {
            if (!_draggingHue) return;
            _draggingHue = false;
            UpdateHueFromPointer(evt.PointerX, commitFinal: true);
            evt.StopPropagation();
        });

        // Alpha slider
        _alphaTrackNode = CreateSliderTrack(
            arena,
            tracksCol,
            "ColorPickerAlphaTrack",
            "linear-gradient(90deg, rgba(22, 119, 255, 0), #1677FF)",
            out _alphaThumbNode);
        arena.AddEventListener(_alphaTrackNode, EventKind.PointerDown, evt =>
        {
            _draggingAlpha = true;
            UpdateAlphaFromPointer(evt.PointerX, commitFinal: false);
            evt.StopPropagation();
        });
        arena.AddEventListener(_alphaTrackNode, EventKind.PointerMove, evt =>
        {
            if (!_draggingAlpha) return;
            UpdateAlphaFromPointer(evt.PointerX, commitFinal: false);
            evt.StopPropagation();
        });
        arena.AddEventListener(_alphaTrackNode, EventKind.PointerUp, evt =>
        {
            if (!_draggingAlpha) return;
            _draggingAlpha = false;
            UpdateAlphaFromPointer(evt.PointerX, commitFinal: true);
            evt.StopPropagation();
        });

        // HEX + RGBA numeric inputs row (live as-you-type preview!)
        var inputsRow = CreateRow(arena, _popupRoot, "ColorPickerInputsRow", 3f);
        _hexInput = CreateChannelInput(
            arena, inputsRow, "ColorPickerHex", "#1677FF", "HEX", flexGrow: 1.55f, nudge: false,
            onPreview: raw =>
            {
                if (!ColorRgba.TryParse(raw.Trim(), out var parsed)) return false;
                ApplyRgba(parsed, commit: false, previewOnly: true);
                return true;
            },
            onCommit: raw =>
            {
                if (!ColorRgba.TryParse(raw.Trim(), out var parsed)) return false;
                ApplyRgba(parsed, commit: true, previewOnly: false);
                return true;
            });
        _rInput = CreateChannelInput(arena, inputsRow, "ColorPickerR", "22", "R", flexGrow: 0.7f, nudge: true,
            onPreview: _ => PreviewOrCommitRgbaChannels(commit: false),
            onCommit: _ => PreviewOrCommitRgbaChannels(commit: true));
        _gInput = CreateChannelInput(arena, inputsRow, "ColorPickerG", "119", "G", flexGrow: 0.7f, nudge: true,
            onPreview: _ => PreviewOrCommitRgbaChannels(commit: false),
            onCommit: _ => PreviewOrCommitRgbaChannels(commit: true));
        _bInput = CreateChannelInput(arena, inputsRow, "ColorPickerB", "255", "B", flexGrow: 0.7f, nudge: true,
            onPreview: _ => PreviewOrCommitRgbaChannels(commit: false),
            onCommit: _ => PreviewOrCommitRgbaChannels(commit: true));
        _aInput = CreateChannelInput(arena, inputsRow, "ColorPickerA", "255", "A", flexGrow: 0.7f, nudge: true,
            onPreview: _ => PreviewOrCommitRgbaChannels(commit: false),
            onCommit: _ => PreviewOrCommitRgbaChannels(commit: true));

        // Retained 5 Active Theme AliasToken Semantic Swatches row (NEVER destroyed on sync!)
        _tokenRowNode = CreateRow(arena, _popupRoot, "ColorPickerTokensRow", 3f);
        var tokLbl = CreateNode(arena, ElementTag.Text, "TokenSwLbl");
        StyleResolver.SetInlineStyle(arena, tokLbl, new InlineStyleBuilder(new StyleDeclaration())
            .FontSize(10f)
            .Color(new ColorRgba(142, 155, 176, 255))
            .Declaration);
        arena.SetText(tokLbl, "Tokens:");
        arena.AppendChild(_tokenRowNode, tokLbl);

        for (var i = 0; i < 5; i++)
        {
            var slotIdx = i;
            _tokenHexes[slotIdx] = "#1677FF";
            var btn = CreateNode(arena, ElementTag.Button, $"TokenPick_{TokenShortNames[slotIdx]}", _miniBtnClassAtom);
            arena.SetText(btn, TokenShortNames[slotIdx]);
            arena.BindEvent(btn, EventKind.Click, () =>
            {
                if (ColorRgba.TryParse(_tokenHexes[slotIdx], out var col))
                {
                    ApplyRgba(col, commit: true, previewOnly: false);
                }
            });
            AttachSwatchHoverPreview(arena, btn, () => _tokenHexes[slotIdx]);
            arena.AppendChild(_tokenRowNode, btn);
            _tokenButtons[slotIdx] = btn;
        }

        // 12 Preset swatches row (with live hover preview!)
        var presetRow = CreateRow(arena, _popupRoot, "ColorPickerPresetsRow", 3f);
        for (var i = 0; i < PresetHexes.Length; i++)
        {
            var hex = PresetHexes[i];
            var sw = CreateNode(arena, ElementTag.Button, $"ColorPreset_{i}");
            var decl = new InlineStyleBuilder(new StyleDeclaration())
                .FlexGrow(1f)
                .Height(16f)
                .BorderRadius(3f)
                .Border(1f, new ColorRgba(255, 255, 255, 70))
                .Declaration;
            if (ColorRgba.TryParse(hex, out var col)) decl.Background = col;
            StyleResolver.SetInlineStyle(arena, sw, decl);
            arena.BindEvent(sw, EventKind.Click, () =>
            {
                if (ColorRgba.TryParse(hex, out var picked))
                {
                    ApplyRgba(picked, commit: true, previewOnly: false);
                }
            });
            AttachSwatchHoverPreview(arena, sw, () => hex);
            arena.AppendChild(presetRow, sw);
        }

        return _popupRoot;
    }

    private void AttachSwatchHoverPreview(NodeArena arena, NodeId buttonNode, Func<string> colorGetter)
    {
        arena.AddEventListener(buttonNode, EventKind.PointerEnter, evt =>
        {
            _ = evt;
            if (_draggingSv || _draggingHue || _draggingAlpha) return;
            var hex = colorGetter();
            if (!string.IsNullOrEmpty(hex))
            {
                _onColorPreview?.Invoke(hex);
            }
        });
        arena.AddEventListener(buttonNode, EventKind.PointerLeave, evt =>
        {
            _ = evt;
            if (_draggingSv || _draggingHue || _draggingAlpha) return;
            _onPreviewCancel?.Invoke();
            if (IsOpen)
            {
                _onColorPreview?.Invoke(FormatCssColor(_currentColor));
                _onPreviewCancel?.Invoke();
            }
        });
    }

    public void Open(
        string propertyTitle,
        string currentHexOrCss,
        ThemeTokenSnapshotDto? activeTheme,
        Action<string> onColorCommitted,
        Func<string, bool>? onColorPreview = null,
        Action? onPreviewCancel = null)
    {
        if (_arena is null || _popupRoot.IsNone || !_arena.IsAlive(_popupRoot)) return;

        _onColorCommitted = onColorCommitted;
        _onColorPreview = onColorPreview;
        _onPreviewCancel = onPreviewCancel;

        if (!ColorRgba.TryParse(currentHexOrCss, out var initial))
        {
            initial = new ColorRgba(22, 119, 255, 255);
        }

        _originalColor = initial;
        if (!_titleNode.IsNone && _arena.IsAlive(_titleNode))
        {
            _arena.SetText(_titleNode, $"Color: {propertyTitle}");
        }

        SyncTokenSwatchesInPlace(_arena, activeTheme);
        LayoutStyleTable.Edit(_arena, _popupRoot).Display = LayoutDisplayMode.Flex;
        ApplyRgba(initial, commit: false, previewOnly: false);
        StyleResolver.ResolveTree(_arena, _popupRoot);
        _arena.MarkDirty(_popupRoot, DirtyFlags.Layout | DirtyFlags.Paint);
        _pipeline.RequestFrame();
    }

    public void Close() => Close(cancelPreview: true);

    public void Close(bool cancelPreview)
    {
        if (_arena is null || _popupRoot.IsNone || !_arena.IsAlive(_popupRoot)) return;
        _draggingSv = false;
        _draggingHue = false;
        _draggingAlpha = false;
        if (cancelPreview)
        {
            _onPreviewCancel?.Invoke();
        }
        ref var ext = ref LayoutStyleTable.Edit(_arena, _popupRoot);
        if (ext.Display != LayoutDisplayMode.None)
        {
            ext.Display = LayoutDisplayMode.None;
            _arena.MarkDirty(_popupRoot, DirtyFlags.Layout | DirtyFlags.Paint);
            _pipeline.RequestFrame();
        }
    }

    private void SyncTokenSwatchesInPlace(NodeArena arena, ThemeTokenSnapshotDto? theme)
    {
        if (_tokenRowNode.IsNone || !arena.IsAlive(_tokenRowNode)) return;
        ref var rowExt = ref LayoutStyleTable.Edit(arena, _tokenRowNode);
        if (theme is null)
        {
            rowExt.Display = LayoutDisplayMode.None;
            return;
        }
        rowExt.Display = LayoutDisplayMode.Flex;

        _tokenHexes[0] = theme.ColorPrimary;
        _tokenHexes[1] = theme.ColorBgContainer;
        _tokenHexes[2] = theme.ColorBgLayout;
        _tokenHexes[3] = theme.ColorText;
        _tokenHexes[4] = theme.ColorBorder;

        for (var i = 0; i < 5; i++)
        {
            var btn = _tokenButtons[i];
            if (btn.IsNone || !arena.IsAlive(btn)) continue;
            var col = ColorRgba.TryParse(_tokenHexes[i], out var c) ? c : new ColorRgba(22, 119, 255, 255);
            StyleResolver.SetInlineStyle(arena, btn, new InlineStyleBuilder(new StyleDeclaration())
                .FlexGrow(1f)
                .Height(18f)
                .Padding(1f, 4f)
                .Background(col)
                .Border(1f, new ColorRgba(255, 255, 255, 110))
                .BorderRadius(3f)
                .Color(IsLight(col) ? new ColorRgba(16, 20, 28, 255) : ColorRgba.FromHex("#FFFFFF"))
                .FontSize(9.5f)
                .Declaration);
        }
    }

    private static bool IsLight(ColorRgba c) => (c.R * 299 + c.G * 587 + c.B * 114) > 145000;

    private void UpdateSvFromPointer(float pointerX, float pointerY, bool commitFinal)
    {
        if (_arena is null || _svBaseNode.IsNone || !_arena.IsAlive(_svBaseNode)) return;
        var rect = _arena.GetBoxModel(_svBaseNode).BorderBox;
        var w = MathF.Max(1f, rect.Width);
        var h = MathF.Max(1f, rect.Height);
        _saturation = Math.Clamp((pointerX - rect.X) / w, 0f, 1f);
        _value = Math.Clamp(1f - (pointerY - rect.Y) / h, 0f, 1f);
        ApplyFromHsva(commit: commitFinal, previewOnly: !commitFinal);
    }

    private void UpdateHueFromPointer(float pointerX, bool commitFinal)
    {
        if (_arena is null || _hueTrackNode.IsNone || !_arena.IsAlive(_hueTrackNode)) return;
        var rect = _arena.GetBoxModel(_hueTrackNode).BorderBox;
        var ratio = Math.Clamp((pointerX - rect.X) / MathF.Max(1f, rect.Width), 0f, 1f);
        _hue = ratio * 360f;
        ApplyFromHsva(commit: commitFinal, previewOnly: !commitFinal);
    }

    private void UpdateAlphaFromPointer(float pointerX, bool commitFinal)
    {
        if (_arena is null || _alphaTrackNode.IsNone || !_arena.IsAlive(_alphaTrackNode)) return;
        var rect = _arena.GetBoxModel(_alphaTrackNode).BorderBox;
        var ratio = Math.Clamp((pointerX - rect.X) / MathF.Max(1f, rect.Width), 0f, 1f);
        _alpha = (byte)Math.Clamp((int)MathF.Round(ratio * 255f), 0, 255);
        ApplyFromHsva(commit: commitFinal, previewOnly: !commitFinal);
    }

    private bool PreviewOrCommitRgbaChannels(bool commit)
    {
        if (!TryParseByteStrict(_rInput?.Text, out var r)
            || !TryParseByteStrict(_gInput?.Text, out var g)
            || !TryParseByteStrict(_bInput?.Text, out var b)
            || !TryParseByteStrict(_aInput?.Text, out var a))
        {
            return false;
        }
        ApplyRgba(new ColorRgba(r, g, b, a), commit: commit, previewOnly: !commit);
        return true;
    }

    private static bool TryParseByteStrict(string? text, out byte result)
    {
        result = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return false;
        result = (byte)Math.Clamp(v, 0, 255);
        return true;
    }

    private void ApplyRgba(ColorRgba color, bool commit, bool previewOnly)
    {
        _currentColor = color;
        _alpha = color.A;
        RgbToHsv(color.R, color.G, color.B, out var h, out var s, out var v);
        if (s > 0.001f) _hue = h;
        _saturation = s;
        _value = v;
        SyncVisuals();
        var formatted = FormatCssColor(_currentColor);
        if (previewOnly)
        {
            _ = _onColorPreview?.Invoke(formatted);
        }
        else if (commit)
        {
            _onColorCommitted?.Invoke(formatted);
        }
    }

    private void ApplyFromHsva(bool commit, bool previewOnly)
    {
        var rgb = HsvToRgb(_hue, _saturation, _value, _alpha);
        _currentColor = rgb;
        SyncVisuals();
        var formatted = FormatCssColor(_currentColor);
        if (previewOnly)
        {
            _ = _onColorPreview?.Invoke(formatted);
        }
        else if (commit)
        {
            _onColorCommitted?.Invoke(formatted);
        }
    }

    private static string FormatCssColor(ColorRgba c)
        => c.A == 255
            ? FormattableString.Invariant($"#{c.R:X2}{c.G:X2}{c.B:X2}")
            : c.ToHex();

    private void SyncVisuals()
    {
        if (_arena is null) return;

        var pureHue = HsvToRgb(_hue, 1f, 1f, 255);
        var pureHueHex = FormattableString.Invariant($"#{pureHue.R:X2}{pureHue.G:X2}{pureHue.B:X2}");

        if (!_svBaseNode.IsNone && _arena.IsAlive(_svBaseNode))
        {
            var svDecl = new InlineStyleBuilder(new StyleDeclaration())
                .Width(SpectrumWidth)
                .Height(SpectrumHeight)
                .BorderRadius(4f)
                .Border(1f, new ColorRgba(56, 68, 92, 255))
                .Declaration;
            svDecl.BackgroundGradientCss = $"linear-gradient(90deg, #FFFFFF, {pureHueHex})";
            StyleResolver.SetInlineStyle(_arena, _svBaseNode, svDecl);
        }

        if (!_svThumbNode.IsNone && _arena.IsAlive(_svThumbNode))
        {
            ref var te = ref LayoutStyleTable.Edit(_arena, _svThumbNode);
            te.InsetLeft = LayoutLength.Px(Math.Clamp(_saturation * (SpectrumWidth - 12f), 0f, SpectrumWidth - 12f));
            te.InsetTop = LayoutLength.Px(Math.Clamp((1f - _value) * (SpectrumHeight - 12f), 0f, SpectrumHeight - 12f));
        }

        if (!_hueThumbNode.IsNone && _arena.IsAlive(_hueThumbNode))
        {
            var trackW = _arena.GetBoxModel(_hueTrackNode).BorderBox.Width;
            if (trackW < 20f) trackW = SliderWidth;
            LayoutStyleTable.Edit(_arena, _hueThumbNode).InsetLeft =
                LayoutLength.Px(Math.Clamp(_hue / 360f * (trackW - 10f), 0f, trackW - 10f));
        }

        if (!_alphaTrackNode.IsNone && _arena.IsAlive(_alphaTrackNode))
        {
            var opaqueHex = FormattableString.Invariant($"#{_currentColor.R:X2}{_currentColor.G:X2}{_currentColor.B:X2}");
            var aDecl = new InlineStyleBuilder(new StyleDeclaration())
                .FlexGrow(1f)
                .Height(12f)
                .BorderRadius(6f)
                .Border(1f, new ColorRgba(64, 76, 98, 255))
                .Declaration;
            aDecl.BackgroundGradientCss = FormattableString.Invariant(
                $"linear-gradient(90deg, rgba({_currentColor.R}, {_currentColor.G}, {_currentColor.B}, 0), {opaqueHex})");
            StyleResolver.SetInlineStyle(_arena, _alphaTrackNode, aDecl);

            var trackW = _arena.GetBoxModel(_alphaTrackNode).BorderBox.Width;
            if (trackW < 20f) trackW = SliderWidth;
            LayoutStyleTable.Edit(_arena, _alphaThumbNode).InsetLeft =
                LayoutLength.Px(Math.Clamp(_alpha / 255f * (trackW - 10f), 0f, trackW - 10f));
        }

        if (!_origSwatchBtn.IsNone && _arena.IsAlive(_origSwatchBtn))
        {
            StyleResolver.SetInlineStyle(_arena, _origSwatchBtn, new InlineStyleBuilder(new StyleDeclaration())
                .FlexGrow(1f)
                .Height(30f)
                .Background(_originalColor)
                .Border(0f, new ColorRgba(0, 0, 0, 0))
                .Declaration);
        }

        if (!_currSwatchNode.IsNone && _arena.IsAlive(_currSwatchNode))
        {
            StyleResolver.SetInlineStyle(_arena, _currSwatchNode, new InlineStyleBuilder(new StyleDeclaration())
                .FlexGrow(1f)
                .Height(30f)
                .Background(_currentColor)
                .Declaration);
        }

        _hexInput?.SyncExternalText(FormatCssColor(_currentColor));
        _rInput?.SyncExternalText(_currentColor.R.ToString(CultureInfo.InvariantCulture));
        _gInput?.SyncExternalText(_currentColor.G.ToString(CultureInfo.InvariantCulture));
        _bInput?.SyncExternalText(_currentColor.B.ToString(CultureInfo.InvariantCulture));
        _aInput?.SyncExternalText(_currentColor.A.ToString(CultureInfo.InvariantCulture));

        if (!_popupRoot.IsNone && _arena.IsAlive(_popupRoot))
        {
            _arena.MarkDirty(_popupRoot, DirtyFlags.Layout | DirtyFlags.Paint);
        }
        _pipeline.RequestFrame();
    }

    private NodeId CreateSliderTrack(NodeArena arena, NodeId parent, string name, string gradientCss, out NodeId thumb)
    {
        var track = CreateNode(arena, ElementTag.Div, name);
        ref var ext = ref LayoutStyleTable.Edit(arena, track);
        ext.Position = PositionType.Relative;
        var decl = new InlineStyleBuilder(new StyleDeclaration())
            .Height(12f)
            .BorderRadius(6f)
            .Border(1f, new ColorRgba(64, 76, 98, 255))
            .Declaration;
        decl.BackgroundGradientCss = gradientCss;
        StyleResolver.SetInlineStyle(arena, track, decl);
        arena.AppendChild(parent, track);

        thumb = CreateNode(arena, ElementTag.Div, name + "_Thumb");
        arena.SetBoundaries(thumb, NodeBoundaryFlags.IgnoreHitTest);
        ref var te = ref LayoutStyleTable.Edit(arena, thumb);
        te.Position = PositionType.Absolute;
        te.InsetTop = LayoutLength.Px(0f);
        StyleResolver.SetInlineStyle(arena, thumb, new InlineStyleBuilder(new StyleDeclaration())
            .Width(10f)
            .Height(10f)
            .BorderRadius(5f)
            .Background(ColorRgba.FromHex("#FFFFFF"))
            .Border(1.5f, new ColorRgba(16, 20, 28, 255))
            .Declaration);
        arena.AppendChild(track, thumb);
        return track;
    }

    private DevToolsInlineInput CreateChannelInput(
        NodeArena arena,
        NodeId parent,
        string name,
        string initial,
        string placeholder,
        float flexGrow,
        bool nudge,
        Func<string, bool> onPreview,
        Func<string, bool> onCommit)
    {
        var node = CreateNode(arena, ElementTag.Input, name, _inputClassAtom);
        StyleResolver.SetInlineStyle(arena, node, new StyleDeclaration { FlexGrow = flexGrow, Height = 20f });
        arena.AppendChild(parent, node);

        var ctrl = new DevToolsInlineInput(
            _pipeline,
            initial,
            placeholder,
            _placeholderClassAtom,
            _focusedClassAtom,
            _clipboard,
            enableNumericNudge: nudge,
            onNudge: v => _ = onCommit(v),
            onCancel: () => _onPreviewCancel?.Invoke(),
            onLivePreview: onPreview,
            onTryCommit: onCommit);
        ctrl.Attach(arena, node);
        return ctrl;
    }

    private NodeId CreateRow(NodeArena arena, NodeId parent, string name, float gap)
    {
        var row = CreateNode(arena, ElementTag.Div, name);
        StyleResolver.SetInlineStyle(arena, row, new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow()
            .Gap(gap)
            .AlignCenter()
            .Declaration);
        arena.AppendChild(parent, row);
        return row;
    }

    private NodeId CreateMiniButton(NodeArena arena, NodeId parent, string name, string label, Action onClick)
    {
        var btn = CreateNode(arena, ElementTag.Button, name, _miniBtnClassAtom);
        arena.SetText(btn, label);
        arena.BindEvent(btn, EventKind.Click, onClick);
        arena.AppendChild(parent, btn);
        return btn;
    }

    private NodeId CreateNode(NodeArena arena, ElementTag tag, string name, ushort classAtom = 0)
    {
        var n = arena.CreateNode(tag, name);
        StyleResolver.SetNodeScope(arena, n, _scopeId);
        if (classAtom != 0) arena.ToggleClass(n, classAtom, true);
        return n;
    }

    public static void RgbToHsv(byte r, byte g, byte b, out float h, out float s, out float v)
    {
        var rf = r / 255f;
        var gf = g / 255f;
        var bf = b / 255f;
        var max = MathF.Max(rf, MathF.Max(gf, bf));
        var min = MathF.Min(rf, MathF.Min(gf, bf));
        var delta = max - min;

        v = max;
        s = max <= 0.0001f ? 0f : delta / max;

        if (delta <= 0.0001f)
        {
            h = 0f;
            return;
        }

        if (MathF.Abs(max - rf) < 0.0001f)
        {
            h = 60f * (((gf - bf) / delta) % 6f);
        }
        else if (MathF.Abs(max - gf) < 0.0001f)
        {
            h = 60f * (((bf - rf) / delta) + 2f);
        }
        else
        {
            h = 60f * (((rf - gf) / delta) + 4f);
        }

        if (h < 0f) h += 360f;
    }

    public static ColorRgba HsvToRgb(float h, float s, float v, byte alpha)
    {
        var hue = ((h % 360f) + 360f) % 360f;
        var sat = Math.Clamp(s, 0f, 1f);
        var val = Math.Clamp(v, 0f, 1f);

        var c = val * sat;
        var x = c * (1f - MathF.Abs(((hue / 60f) % 2f) - 1f));
        var m = val - c;

        float rf, gf, bf;
        if (hue < 60f) { rf = c; gf = x; bf = 0f; }
        else if (hue < 120f) { rf = x; gf = c; bf = 0f; }
        else if (hue < 180f) { rf = 0f; gf = c; bf = x; }
        else if (hue < 240f) { rf = 0f; gf = x; bf = c; }
        else if (hue < 300f) { rf = x; gf = 0f; bf = c; }
        else { rf = c; gf = 0f; bf = x; }

        return new ColorRgba(
            (byte)Math.Clamp((int)MathF.Round((rf + m) * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round((gf + m) * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round((bf + m) * 255f), 0, 255),
            alpha);
    }
}
