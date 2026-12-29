namespace Chassis_Master_Test_Suite.Core;

public enum DockSide { Center, Left, Right, Top, Bottom }

/// <summary>Immutable split tree. Each of the four workspaces occupies exactly one leaf.</summary>
public sealed record DockLayout(WorkspacePanelKind? Panel, bool Across = false, double Ratio = .5,
    DockLayout? First = null, DockLayout? Second = null)
{
    public static DockLayout Default => Split(false, .462,
        Split(true, .19, new(WorkspacePanelKind.Dashboard),
            Split(true, .47, new(WorkspacePanelKind.TestResults), new(WorkspacePanelKind.Map))),
        new(WorkspacePanelKind.Chart));

    public static DockLayout Columns => Split(true, .358,
        Split(false, .5, new(WorkspacePanelKind.Dashboard), new(WorkspacePanelKind.TestResults)),
        Split(false, .5, new(WorkspacePanelKind.Map), new(WorkspacePanelKind.Chart)));

    private static DockLayout Split(bool across, double ratio, DockLayout first, DockLayout second) =>
        new(null, across, ratio, first, second);

    public bool IsValid()
    {
        var seen = new HashSet<WorkspacePanelKind>();
        bool Visit(DockLayout node, int depth)
        {
            if (depth > 3 || !double.IsFinite(node.Ratio) || node.Ratio is <= 0 or >= 1) return false;
            if (node.Panel is { } p)
                return Enum.IsDefined(p) && node.First is null && node.Second is null && seen.Add(p);
            return node.First != null && node.Second != null &&
                Visit(node.First, depth + 1) && Visit(node.Second, depth + 1);
        }
        return Visit(this, 0) && seen.Count == 4;
    }

    private DockLayout Map(Func<WorkspacePanelKind, DockLayout> f) =>
        Panel is { } p ? f(p) : this with { First = First!.Map(f), Second = Second!.Map(f) };

    private DockLayout Remove(WorkspacePanelKind moving)
    {
        if (Panel != null) return this;
        if (First!.Panel == moving) return Second!;
        if (Second!.Panel == moving) return First;
        return this with { First = First.Remove(moving), Second = Second.Remove(moving) };
    }

    public DockLayout Move(WorkspacePanelKind moving, WorkspacePanelKind? target, DockSide side)
    {
        if (moving == target || !Enum.IsDefined(moving) || !Enum.IsDefined(side) ||
            (target is { } value && !Enum.IsDefined(value))) return this;
        if (side == DockSide.Center)
            return target is { } other
                ? Map(p => new(p == moving ? other : p == other ? moving : p))
                : this;

        var across = side is DockSide.Left or DockSide.Right;
        var before = side is DockSide.Left or DockSide.Top;
        var proportion = target != null ? .5 : across ? .30 : .38;
        DockLayout Join(DockLayout node) => before
            ? Split(across, proportion, new(moving), node)
            : Split(across, 1 - proportion, node, new(moving));
        var remaining = Remove(moving);
        return target == null ? Join(remaining) : remaining.Map(p => p == target ? Join(new(p)) : new(p));
    }

    // Keep inactive leaves in the persisted tree. Their spans return on show/restore.
    public DockLayout Resize(int path, double ratio) =>
        path == 1 ? this with { Ratio = Math.Clamp(ratio, .01, .99) } :
        path % 2 == 0 ? this with { First = First!.Resize(path / 2, ratio) } :
        this with { Second = Second!.Resize(path / 2, ratio) };
}
