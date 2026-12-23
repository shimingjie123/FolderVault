namespace FolderVault;

/// <summary>
/// Q-17：列表的搜索与排序逻辑（不依赖 WinForms，便于单测）。
/// 搜索匹配 名称 / 原位置 / 备注，多个关键词用空格分隔，全部命中才算匹配。
/// </summary>
internal static class ItemQuery
{
    public static List<VaultItem> Apply(IEnumerable<VaultItem> items, string? search, string sortKey, bool ascending)
    {
        IEnumerable<VaultItem> q = items;

        if (!string.IsNullOrWhiteSpace(search))
        {
            string[] terms = search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .ToArray();
            if (terms.Length > 0)
            {
                q = q.Where(i => terms.All(t =>
                    Contains(i.Name, t) || Contains(i.OriginalPath, t) || Contains(i.Note, t)));
            }
        }

        // OrdinalIgnoreCase 对中英文文件名/备注结果稳定，且比 CurrentCulture 文化比较分配更少、速度更快
        IOrderedEnumerable<VaultItem> ordered = sortKey switch
        {
            "name" => ascending
                ? q.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                : q.OrderByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase),
            "type" => ascending
                ? q.OrderBy(i => i.IsDirectory).ThenBy(i => i.Protected).ThenBy(i => i.Name,
                    StringComparer.OrdinalIgnoreCase)
                : q.OrderByDescending(i => i.IsDirectory).ThenByDescending(i => i.Protected).ThenBy(i => i.Name,
                    StringComparer.OrdinalIgnoreCase),
            "size" => ascending ? q.OrderBy(i => i.Size) : q.OrderByDescending(i => i.Size),
            "original" => ascending
                ? q.OrderBy(i => i.OriginalPath, StringComparer.OrdinalIgnoreCase)
                : q.OrderByDescending(i => i.OriginalPath, StringComparer.OrdinalIgnoreCase),
            "note" => ascending
                ? q.OrderBy(i => i.Note, StringComparer.OrdinalIgnoreCase)
                : q.OrderByDescending(i => i.Note, StringComparer.OrdinalIgnoreCase),
            _ => ascending ? q.OrderBy(i => i.HiddenAt) : q.OrderByDescending(i => i.HiddenAt)
        };

        return ordered.ThenBy(i => i.Id, StringComparer.Ordinal).ToList();
    }

    private static bool Contains(string? value, string term) =>
        !string.IsNullOrEmpty(value) && value.Contains(term, StringComparison.OrdinalIgnoreCase);

    /// <summary>点击同一列切换升降序；换列时回到该列的默认方向（名称/类型/保护方式升序、时间降序）。</summary>
    public static (string Key, bool Ascending) NextSort(string currentKey, bool currentAsc, string clickedKey) =>
        string.Equals(currentKey, clickedKey, StringComparison.Ordinal)
            ? (clickedKey, !currentAsc)
            : (clickedKey, clickedKey is "name" or "type" or "kind");
}

/// <summary>主界面统一列表里的三种保护方式。</summary>
internal enum MainRowKind
{
    Hidden = 0,
    Protected = 1,
    Locked = 2
}

/// <summary>主界面总览卡片对应的筛选范围。</summary>
internal enum MainRowFilter
{
    All = 0,
    Hidden = 1,
    Protected = 2,
    Locked = 3
}

/// <summary>
/// 主界面的统一行模型：把「隐藏到保险箱」「原地密码保护（.fvlock）」「防误删锁定（原处只读）」
/// 放在同一份列表里展示和操作。不依赖 WinForms，便于单测。
/// </summary>
internal sealed class MainRow
{
    public MainRowKind Kind { get; init; }
    public VaultItem? Item { get; init; }
    public LockEntry? Lock { get; init; }

    /// <summary>锁定项目的大小（后台探测后填入；文件/文件夹未知时为 0）。</summary>
    public long Size { get; init; }

    public string Key => Item != null ? "v:" + Item.Id : "l:" + NormalizeKey(Lock?.Path ?? "");
    public string Name => Item?.Name ?? LeafName(Lock?.Path ?? "");
    public bool IsDirectory => Item?.IsDirectory ?? Lock?.IsDirectory ?? false;
    public string Location => Item?.OriginalPath ?? Lock?.Path ?? "";
    public string Note => Item?.Note ?? "";
    public DateTime Time => Item?.HiddenAt ?? Lock?.LockedAt ?? default;
    public string StatusLabel => Kind switch
    {
        MainRowKind.Hidden => "已隐藏",
        MainRowKind.Protected => "密码保护",
        _ => "防误删锁定"
    };
    public string TypeLabel => IsDirectory ? "文件夹" : "文件";

    public static MainRow FromItem(VaultItem item) => new()
    {
        Kind = item.Protected ? MainRowKind.Protected : MainRowKind.Hidden,
        Item = item,
        Size = item.Size
    };

    public static MainRow FromLock(LockEntry entry, long size) => new()
    {
        Kind = MainRowKind.Locked,
        Lock = entry,
        Size = size
    };

    public static MainRow? FromTag(object? tag) => tag switch
    {
        VaultItem item => FromItem(item),
        LockEntry entry => FromLock(entry, 0),
        _ => null
    };

    private static string LeafName(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string leaf = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(leaf) ? path : leaf;
    }

    private static string NormalizeKey(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
}

/// <summary>
/// 统一列表的筛选 / 搜索 / 排序。筛选按保护方式；搜索匹配 名称 / 位置 / 备注 / 保护方式 / 类型。
/// </summary>
internal static class MainRowQuery
{
    public static List<MainRow> Apply(IEnumerable<MainRow> rows, string? search, MainRowFilter filter,
        string sortKey, bool ascending)
    {
        IEnumerable<MainRow> q = rows;

        if (filter != MainRowFilter.All)
        {
            MainRowKind kind = filter switch
            {
                MainRowFilter.Hidden => MainRowKind.Hidden,
                MainRowFilter.Protected => MainRowKind.Protected,
                _ => MainRowKind.Locked
            };
            q = q.Where(r => r.Kind == kind);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            string[] terms = search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .ToArray();
            if (terms.Length > 0)
            {
                q = q.Where(r => terms.All(t =>
                    Contains(r.Name, t) || Contains(r.Location, t) || Contains(r.Note, t) ||
                    Contains(r.StatusLabel, t) || Contains(r.TypeLabel, t)));
            }
        }

        IOrderedEnumerable<MainRow> ordered = sortKey switch
        {
            "name" => ascending
                ? q.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                : q.OrderByDescending(r => r.Name, StringComparer.OrdinalIgnoreCase),
            "kind" => ascending
                ? q.OrderBy(r => r.Kind).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                : q.OrderByDescending(r => r.Kind).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            "type" => ascending
                ? q.OrderBy(r => r.IsDirectory).ThenBy(r => r.Kind).ThenBy(r => r.Name,
                    StringComparer.OrdinalIgnoreCase)
                : q.OrderByDescending(r => r.IsDirectory).ThenByDescending(r => r.Kind).ThenBy(r => r.Name,
                    StringComparer.OrdinalIgnoreCase),
            "size" => ascending
                ? q.OrderBy(r => r.Size).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                : q.OrderByDescending(r => r.Size).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            "original" => ascending
                ? q.OrderBy(r => r.Location, StringComparer.OrdinalIgnoreCase)
                : q.OrderByDescending(r => r.Location, StringComparer.OrdinalIgnoreCase),
            "note" => ascending
                ? q.OrderBy(r => r.Note, StringComparer.OrdinalIgnoreCase)
                : q.OrderByDescending(r => r.Note, StringComparer.OrdinalIgnoreCase),
            _ => ascending
                ? q.OrderBy(r => r.Time).ThenBy(r => r.Key, StringComparer.Ordinal)
                : q.OrderByDescending(r => r.Time).ThenBy(r => r.Key, StringComparer.Ordinal)
        };

        return ordered.ThenBy(r => r.Key, StringComparer.Ordinal).ToList();
    }

    private static bool Contains(string? value, string term) =>
        !string.IsNullOrEmpty(value) && value.Contains(term, StringComparison.OrdinalIgnoreCase);
}
