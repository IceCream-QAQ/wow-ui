using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace WowUI.AntDesign;

/// <summary>Overlay status of <see cref="AntQRCode"/>.</summary>
public enum AntQrCodeStatus : byte
{
    Active = 0,
    Expired = 1,
    Loading = 2,
    Scanned = 3
}

/// <summary>
/// Ant Design v5 QRCode (<c>AntQRCode.wowui</c> + <c>AntQRCode.wowui.cs</c>)
/// encoding real ISO/IEC 18004 QR matrices via <see cref="QrCodeEncoder"/> and rendering
/// infinitely crisp GPU vector paths via <see cref="VectorPathTable"/>.
/// </summary>
public partial class AntQRCode
{
    private NodeId _qrContainer = NodeId.None;

    /// <summary>Latest encoded ISO/IEC 18004 QR matrix.</summary>
    public QrCodeMatrix? Matrix { get; private set; }

    /// <summary>Vector path node rendering the QR modules.</summary>
    public NodeId QrPathNode { get; private set; } = NodeId.None;

    private float InnerSize => MathF.Max(16f, Size - 24f);
    private ColorRgba ResolvedFgColor => Color ?? CurrentTheme.Alias.ColorText;
    private string ExpiredLabel => AntConfigContext.GetLocale(MountedArena).ExpiredText;
    private string RefreshLabel => AntConfigContext.GetLocale(MountedArena).RefreshText;
    private string ScannedLabel => AntConfigContext.GetLocale(MountedArena).ScannedText;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) => AttachArena(ctx.Arena);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        var arena = ctx.Arena;
        var scheduler = ReactiveScheduler.Current;
        var pathNode = QrPathNode;

        // Register VectorPathTable cleanup BEFORE effects so LIFO teardown disposes effects first, then frees the vector entry.
        disposables.Add(new ActionDisposable(() =>
        {
            if (!pathNode.IsNone && arena.IsAlive(pathNode))
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, pathNode);
            }
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            _ = Value;
            _ = ErrorLevel;
            _ = Color;
            _ = BgColor;
            SyncQrVector(arena);
        }, scheduler));

        disposables.Add(AntdFullThemeRegistry.SubscribeArenaTheme(arena, nextTheme =>
        {
            RecordTheme(in nextTheme);
            SyncQrVector(arena);
        }));
        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ConfigProvider? config)
    {
        var token = QRCodeToken.FromAlias(theme.Alias);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, 0u);
        SyncQrVector(arena);
    }

    private void SyncQrVector(NodeArena arena)
    {
        if (!_qrContainer.IsNone && arena.IsAlive(_qrContainer))
        {
            var decl = new StyleDeclaration { Width = Size, Height = Size };
            if (BgColor.HasValue) decl.Background = BgColor.Value;
            StyleResolver.SetInlineStyle(arena, _qrContainer, decl);
        }
        if (QrPathNode.IsNone || !arena.IsAlive(QrPathNode)) return;
        Matrix = QrCodeEncoder.Encode(Value, ErrorLevel);
        var quiet = 2;
        var totalModules = Matrix.Size + (quiet * 2);
        var path = Matrix.ToVectorPath(quiet);
        var layer = new VectorPathLayer(
            path,
            ViewBoxWidth: totalModules,
            ViewBoxHeight: totalModules,
            FillRgba: ResolvedFgColor.Packed,
            UseCurrentColorForFill: !Color.HasValue);
        VectorPathTable.For(arena).SetLayer(arena, QrPathNode, in layer);
    }

    private void HandleRefresh() => OnRefresh?.Invoke();
}
