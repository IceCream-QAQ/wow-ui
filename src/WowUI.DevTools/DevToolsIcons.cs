using WowUI.Core;
using WowUI.Style;

namespace WowUI.DevTools;

/// <summary>Built-in zero-dependency 24x24 vector icon glyphs used across <see cref="InAppDevToolsPanel"/>.</summary>
internal enum DevToolsIconKind : byte
{
    Pick = 0,
    Undo,
    Redo,
    Bounds,
    Repaint,
    Split,
    Undock,
    DockIn,
    Freeze,
    Clock,
    Pause,
    Play,
    StepForward,
    Search,
    Pin,
    Revert,
    ChevronRight,
    ChevronDown,
    ChevronUp,
    Copy,
    ExternalLink,
    Trash,
    Plus,
    Check,
    Close,
    Eye,
    EyeOff,
    Sliders
}

/// <summary>
/// Lazily parsed, Native AOT friendly 24x24 stroke vector icons (adapted from Tabler/Lucide MIT geometry)
/// rendered directly by WowUI's GPU vector pipeline via <see cref="VectorPathTable"/> with zero external dependencies.
/// </summary>
internal static class DevToolsIcons
{
    private static readonly NodeVectorPathSpec?[] Specs = new NodeVectorPathSpec?[(int)DevToolsIconKind.Sliders + 1];

    public static NodeVectorPathSpec GetSpec(DevToolsIconKind kind)
    {
        var idx = (int)kind;
        var cached = Specs[idx];
        if (cached is not null)
        {
            return cached;
        }

        var path = VectorPath.ParseSvg(GetSvgPathData(kind));
        var layer = VectorPathLayer.Stroked(
            path,
            viewBoxSize: 24f,
            strokeRgba: 0u,
            strokeWidth: 2f,
            strokeCap: VectorStrokeCap.Round,
            strokeJoin: VectorStrokeJoin.Round,
            useCurrentColor: true);
        var created = NodeVectorPathSpec.FromLayer(in layer);
        Specs[idx] = created;
        return created;
    }

    public static NodeId CreateIconNode(
        NodeArena arena,
        ushort scopeId,
        DevToolsIconKind kind,
        float sizePx,
        List<NodeId> trackedVectorNodes,
        ColorRgba? explicitColor = null)
    {
        var node = arena.CreateNode(ElementTag.Path, $"WdtIcon_{kind}");
        StyleResolver.SetNodeScope(arena, node, scopeId);
        arena.SetBoundaries(node, NodeBoundaryFlags.IgnoreHitTest);

        var decl = new StyleDeclaration
        {
            Width = sizePx,
            Height = sizePx
        };
        if (explicitColor.HasValue)
        {
            decl.Color = explicitColor.Value;
        }
        StyleResolver.SetInlineStyle(arena, node, decl);

        ref var ext = ref Layout.LayoutStyleTable.Edit(arena, node);
        ext.HasFlexShrink = true;
        ext.FlexShrink = 0f;

        VectorPathTable.For(arena).Set(arena, node, GetSpec(kind));
        trackedVectorNodes.Add(node);
        return node;
    }

    public static void UpdateIconKind(NodeArena arena, NodeId iconNode, DevToolsIconKind kind)
    {
        if (iconNode.IsNone || !arena.IsAlive(iconNode)) return;
        VectorPathTable.For(arena).Set(arena, iconNode, GetSpec(kind));
    }

    public static void ClearTrackedIcons(NodeArena? arena, List<NodeId> trackedVectorNodes)
    {
        if (arena is not null && trackedVectorNodes.Count > 0)
        {
            var table = VectorPathTable.TryGetFor(arena);
            if (table is not null)
            {
                for (var i = 0; i < trackedVectorNodes.Count; i++)
                {
                    table.Clear(arena, trackedVectorNodes[i]);
                }
            }
        }
        trackedVectorNodes.Clear();
    }

    private static string GetSvgPathData(DevToolsIconKind kind) => kind switch
    {
        DevToolsIconKind.Pick => "M4 4l7 17l2.5 -6.5l6.5 -2.5z M14 14l6 6",
        DevToolsIconKind.Undo => "M9 14l-4 -4l4 -4 M5 10h11a4 4 0 1 1 0 8h-1",
        DevToolsIconKind.Redo => "M15 14l4 -4l-4 -4 M19 10h-11a4 4 0 1 0 0 8h1",
        DevToolsIconKind.Bounds => "M4 4h16v16h-16z M4 12h16 M12 4v16",
        DevToolsIconKind.Repaint => "M12 3l8 4.5v9l-8 4.5l-8 -4.5v-9z M12 12l8 -4.5 M12 12v9 M12 12l-8 -4.5",
        DevToolsIconKind.Split => "M4 4h16v16h-16z M15 4v16",
        DevToolsIconKind.Undock => "M12 6h-6a2 2 0 0 0 -2 2v10a2 2 0 0 0 2 2h10a2 2 0 0 0 2 -2v-6 M11 13l9 -9 M15 4h5v5",
        DevToolsIconKind.DockIn => "M18 6h2v12a2 2 0 0 1 -2 2h-12a2 2 0 0 1 -2 -2v-2 M13 11l-7 7 M13 16v-5h-5",
        DevToolsIconKind.Freeze => "M12 2v20 M4.93 4.93l14.14 14.14 M2 12h20 M4.93 19.07l14.14 -14.14",
        DevToolsIconKind.Clock => "M12 3a9 9 0 1 0 9 9a9 9 0 0 0 -9 -9z M12 7v5l3 3",
        DevToolsIconKind.Pause => "M7 5h3v14h-3z M14 5h3v14h-3z",
        DevToolsIconKind.Play => "M7 4v16l13 -8z",
        DevToolsIconKind.StepForward => "M5 5v14l10 -7z M19 5v14",
        DevToolsIconKind.Search => "M10 4a6 6 0 1 0 6 6a6 6 0 0 0 -6 -6z M15 15l5 5",
        DevToolsIconKind.Pin => "M15 4.5l-4 4l-4 1.5l-1.5 1.5l7 7l1.5 -1.5l1.5 -4l4 -4 M9 15l-4.5 4.5 M14.5 4l5.5 5.5",
        DevToolsIconKind.Revert => "M9 11l-4 4l4 4 M5 15h11a4 4 0 0 0 0 -8h-1",
        DevToolsIconKind.ChevronRight => "M9 6l6 6l-6 6",
        DevToolsIconKind.ChevronDown => "M6 9l6 6l6 -6",
        DevToolsIconKind.ChevronUp => "M6 15l6 -6l6 6",
        DevToolsIconKind.Copy => "M8 8h10a2 2 0 0 1 2 2v10a2 2 0 0 1 -2 2h-10a2 2 0 0 1 -2 -2v-10a2 2 0 0 1 2 -2z M16 8v-2a2 2 0 0 0 -2 -2h-8a2 2 0 0 0 -2 2v8a2 2 0 0 0 2 2h2",
        DevToolsIconKind.ExternalLink => "M12 6h-6a2 2 0 0 0 -2 2v10a2 2 0 0 0 2 2h10a2 2 0 0 0 2 -2v-6 M11 13l9 -9 M15 4h5v5",
        DevToolsIconKind.Trash => "M4 7h16 M10 11v6 M14 11v6 M6 7l1 12a2 2 0 0 0 2 2h6a2 2 0 0 0 2 -2l1 -12 M9 7v-3h6v3",
        DevToolsIconKind.Plus => "M12 5v14 M5 12h14",
        DevToolsIconKind.Check => "M5 12l5 5l10 -10",
        DevToolsIconKind.Close => "M6 6l12 12 M18 6l-12 12",
        DevToolsIconKind.Eye => "M2 12s3.5 -6 10 -6s10 6 10 6s-3.5 6 -10 6s-10 -6 -10 -6z M12 9a3 3 0 1 0 3 3a3 3 0 0 0 -3 -3z",
        DevToolsIconKind.EyeOff => "M3 3l18 18 M10.6 10.6a2 2 0 0 0 2.8 2.8 M9.9 5.1a9.8 9.8 0 0 1 2.1 -.1c6.5 0 10 7 10 7a17 17 0 0 1 -2.9 3.9 M6.2 6.2c-2.4 1.8 -4.2 5.8 -4.2 5.8s3.5 7 10 7a9.7 9.7 0 0 0 4.8 -1.2",
        _ => "M4 6h16 M4 12h16 M4 18h16 M8 4v4 M16 10v4 M10 16v4"
    };
}
