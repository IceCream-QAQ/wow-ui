using WowUI.Core;
using WowUI.Style;

namespace WowUI.AntDesign;

/// <summary>Ant Design v5 Tree.DirectoryTree (<c>AntDirectoryTree.wowui</c> + <c>AntDirectoryTree.wowui.cs</c>).</summary>
public partial class AntDirectoryTree
{
    private IReadOnlyList<AntTreeNode> _treeData = [];

    /// <summary>Underlying directory tree nodes.</summary>
    public IReadOnlyList<AntTreeNode> TreeData
    {
        get => InnerTree?.TreeData ?? _treeData;
        set
        {
            _treeData = value ?? [];
            if (InnerTree is not null) InnerTree.TreeData = _treeData;
        }
    }

    /// <summary>Inner <see cref="AntTree"/> reference.</summary>
    public AntTree? InnerTree { get; private set; }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) => AttachArena(ctx.Arena);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (InnerTree is not null) InnerTree.TreeData = _treeData;
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ConfigProvider? config)
    {
        var token = TreeToken.FromAlias(theme.Alias);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, 0u);
    }
}
