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

    /// <summary>点击同一列切换升降序；换列时回到该列的默认方向（名称升序、时间降序）。</summary>
    public static (string Key, bool Ascending) NextSort(string currentKey, bool currentAsc, string clickedKey) =>
        string.Equals(currentKey, clickedKey, StringComparison.Ordinal)
            ? (clickedKey, !currentAsc)
            : (clickedKey, clickedKey is "name" or "type");
}
