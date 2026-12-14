using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Session;

/// <summary>
/// 线下同时打开的一个 VBO 文件。
/// </summary>
public sealed class OfflineFileEntry
{
    public required Guid Id { get; init; }

    public required string FilePath { get; set; }

    public SessionMetadata? CaptureMetadata { get; set; }

    public bool IsUnsavedCapture => CaptureMetadata is not null;

    public required string DisplayName { get; set; }

    public required IReadOnlyList<VehicleSample> Samples { get; set; }

    public required IReadOnlyList<string> ColumnNames { get; set; }

    /// <summary>轨迹/曲线配色（#RRGGBB）。</summary>
    public required string ColorHex { get; set; }

    /// <summary>是否绘制轨迹/曲线；与选中状态和样本数据无关。</summary>
    public bool IsVisible { get; set; } = true;

    /// <summary>Optional default X axis for this file (e.g. simulator elapsed).</summary>
    public string? PreferredXAxis { get; set; }
    public string? ImportWarning { get; set; }
}

/// <summary>
/// 多文件线下会话：打开 / 关闭 / 列举。
/// </summary>
public sealed class OfflineFileSet
{
    private static readonly string[] Palette =
    {
        "#E05252",
        "#C8A34A",
        "#4A9FD8",
        "#3FBF6F",
        "#C06AD8",
        "#E08A4A",
        "#5AC8C8",
        "#D8D84A"
    };

    private readonly List<OfflineFileEntry> _files = new();
    private int _colorIndex;

    // Membership or sample replacement (including edits with the original ID).
    // Visibility, selection and color are presentation only.
    public event Action? DataChanged;

    public IReadOnlyList<OfflineFileEntry> Files => _files;

    public int Count => _files.Count;

    public IEnumerable<OfflineFileEntry> VisibleFiles => _files.Where(f => f.IsVisible);

    public int VisibleCount => _files.Count(f => f.IsVisible);

    /// <summary>当前选中的线下文件（Dashboard 主读数）。未选时退回第一份。</summary>
    public Guid? SelectedId { get; private set; }

    public OfflineFileEntry? Primary =>
        Selected ?? (_files.Count > 0 ? _files[0] : null);

    public OfflineFileEntry? Selected
    {
        get
        {
            if (SelectedId is Guid id)
            {
                var hit = _files.FirstOrDefault(f => f.Id == id);
                if (hit is not null)
                    return hit;
            }

            return _files.Count > 0 ? _files[0] : null;
        }
    }

    public void Select(Guid id)
    {
        if (_files.Any(f => f.Id == id))
            SelectedId = id;
    }

    public OfflineFileEntry Add(
        string filePath,
        IReadOnlyList<VehicleSample> samples,
        IReadOnlyList<string> columnNames,
        string? displayName = null,
        string? preferredColorHex = null,
        bool isVisible = true,
        string? preferredXAxis = null)
    {
        var color = NormalizeColor(preferredColorHex)
            ?? Palette[_colorIndex % Palette.Length];
        if (preferredColorHex is null)
            _colorIndex++;

        var entry = new OfflineFileEntry
        {
            Id = Guid.NewGuid(),
            FilePath = filePath,
            DisplayName = string.IsNullOrWhiteSpace(displayName)
                ? System.IO.Path.GetFileName(filePath)
                : displayName.Trim(),
            Samples = samples,
            ColumnNames = columnNames,
            ColorHex = color,
            IsVisible = isVisible,
            PreferredXAxis = preferredXAxis
        };

        _files.Add(entry);
        SelectedId = entry.Id; // 新打开的文件成为当前选中
        DataChanged?.Invoke();
        return entry;
    }

    /// <summary>仅改变绘制状态；成功找到文件时返回 true。</summary>
    public bool SetVisible(Guid id, bool isVisible)
    {
        var entry = _files.FirstOrDefault(f => f.Id == id);
        if (entry is null)
            return false;
        entry.IsVisible = isVisible;
        return true;
    }

    /// <summary>切换绘制状态；成功找到文件时返回 true。</summary>
    public bool ToggleVisibility(Guid id)
    {
        var entry = _files.FirstOrDefault(f => f.Id == id);
        if (entry is null)
            return false;
        entry.IsVisible = !entry.IsVisible;
        return true;
    }

    public bool SetColor(Guid id, string colorHex)
    {
        var entry = _files.FirstOrDefault(f => f.Id == id);
        var normalized = NormalizeColor(colorHex);
        if (entry is null || normalized is null)
            return false;
        entry.ColorHex = normalized;
        return true;
    }

    private static string? NormalizeColor(string? colorHex)
    {
        if (string.IsNullOrWhiteSpace(colorHex))
            return null;
        var hex = colorHex.Trim();
        if (!hex.StartsWith('#'))
            hex = "#" + hex;
        if (hex.Length is not (7 or 9))
            return null;
        foreach (var ch in hex.AsSpan(1))
        {
            if (!char.IsAsciiHexDigit(ch))
                return null;
        }
        return hex.ToUpperInvariant();
    }

    public bool Remove(Guid id)
    {
        var removed = _files.RemoveAll(f => f.Id == id) > 0;
        if (removed && SelectedId == id)
            SelectedId = _files.Count > 0 ? _files[0].Id : null;
        if (removed) DataChanged?.Invoke();
        return removed;
    }

    public bool UpdateData(
        Guid id,
        IReadOnlyList<VehicleSample> samples,
        IReadOnlyList<string> columnNames)
    {
        var entry = _files.FirstOrDefault(f => f.Id == id);
        if (entry is null)
            return false;
        entry.Samples = samples;
        entry.ColumnNames = columnNames;
        DataChanged?.Invoke();
        return true;
    }

    public bool TrySetDisplayName(Guid id, string displayName)
    {
        var entry = _files.FirstOrDefault(f => f.Id == id);
        if (entry is null || string.IsNullOrWhiteSpace(displayName))
            return false;
        entry.DisplayName = displayName.Trim();
        return true;
    }

    public bool UpdateIdentity(Guid id, string filePath, string? displayName = null)
    {
        var entry = _files.FirstOrDefault(f => f.Id == id);
        if (entry is null)
            return false;
        entry.FilePath = filePath;
        entry.CaptureMetadata = null;
        entry.DisplayName = string.IsNullOrWhiteSpace(displayName)
            ? System.IO.Path.GetFileName(filePath)
            : displayName.Trim();
        return true;
    }

    public void Clear()
    {
        var hadFiles = _files.Count > 0;
        _files.Clear();
        _colorIndex = 0;
        SelectedId = null;
        if (hadFiles) DataChanged?.Invoke();
    }

    /// <summary>所有已打开文件列名的并集。</summary>
    public List<string> UnionColumns()
    {
        return _files
            .SelectMany(f => f.ColumnNames)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
