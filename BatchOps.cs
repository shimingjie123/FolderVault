namespace FolderVault;

internal sealed class BatchEntryResult
{
    public string Name { get; init; } = "";
    /// <summary>success / renamed / failed / skipped</summary>
    public string Status { get; init; } = "success";
    public string Detail { get; init; } = "";
    public string ResultPath { get; init; } = "";
}

internal sealed class BatchSummary
{
    public List<BatchEntryResult> Rows { get; } = new();
    public int Success { get; set; }
    public int Renamed { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }
    public bool Cancelled { get; set; }
}

/// <summary>Q-07：批量恢复 / 批量删除的共享实现（UI 只负责确认与展示）。</summary>
internal sealed partial class VaultService
{
    public BatchSummary RestoreMany(IReadOnlyList<VaultItem> items, IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        var summary = new BatchSummary();
        int index = 0;
        foreach (var item in items)
        {
            if (ct.IsCancellationRequested)
            {
                summary.Cancelled = true;
                summary.Skipped++;
                summary.Rows.Add(new BatchEntryResult { Name = item.Name, Status = "skipped", Detail = "已取消，未处理" });
                continue;
            }
            if (!File.Exists(item.ContainerPath))
            {
                summary.Skipped++;
                summary.Rows.Add(new BatchEntryResult
                {
                    Name = item.Name,
                    Status = "skipped",
                    Detail = "容器已不存在（磁盘离线或文件被移走），记录仍在：" + item.ContainerPath
                });
                continue;
            }

            index++;
            status?.Report("正在恢复 " + index + "：" + item.Name);
            try
            {
                var r = Restore(item, ct: ct);
                bool renamed = !string.Equals(r.Path, item.OriginalPath, StringComparison.OrdinalIgnoreCase);
                if (renamed) summary.Renamed++;
                summary.Success++;
                string detail = renamed ? "原位置被占用，已放到：" + r.Path : r.Path;
                if (r.Warnings.Count > 0) detail += "（" + string.Join("；", r.Warnings.Distinct()) + "）";
                summary.Rows.Add(new BatchEntryResult
                {
                    Name = item.Name,
                    Status = renamed ? "renamed" : "success",
                    Detail = detail,
                    ResultPath = r.Path
                });
            }
            catch (OperationCanceledException)
            {
                summary.Cancelled = true;
                summary.Skipped++;
                summary.Rows.Add(new BatchEntryResult
                {
                    Name = item.Name,
                    Status = "skipped",
                    Detail = "已取消：该项未完成，容器与索引保持原样"
                });
            }
            catch (Exception ex)
            {
                summary.Failed++;
                summary.Rows.Add(new BatchEntryResult { Name = item.Name, Status = "failed", Detail = ex.Message });
            }
        }
        Audit.Log("batch", "restore|ok=" + summary.Success + "|renamed=" + summary.Renamed +
                           "|fail=" + summary.Failed + "|skip=" + summary.Skipped);
        return summary;
    }

    public BatchSummary DeleteMany(IReadOnlyList<VaultItem> items, IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        var summary = new BatchSummary();
        int index = 0;
        foreach (var item in items)
        {
            if (ct.IsCancellationRequested)
            {
                summary.Cancelled = true;
                summary.Skipped++;
                summary.Rows.Add(new BatchEntryResult { Name = item.Name, Status = "skipped", Detail = "已取消，未处理" });
                continue;
            }
            index++;
            status?.Report("正在删除 " + index + "：" + item.Name);
            try
            {
                DeleteForever(item);
                summary.Success++;
                summary.Rows.Add(new BatchEntryResult
                {
                    Name = item.Name,
                    Status = "success",
                    Detail = item.Protected ? "已删除 .fvlock（回收站），记录已移除" : "已删除 .fv（回收站），记录已移除"
                });
            }
            catch (OperationCanceledException)
            {
                summary.Cancelled = true;
                summary.Skipped++;
                summary.Rows.Add(new BatchEntryResult
                {
                    Name = item.Name,
                    Status = "skipped",
                    Detail = "已取消：该项状态未知，请刷新列表确认"
                });
            }
            catch (Exception ex)
            {
                summary.Failed++;
                summary.Rows.Add(new BatchEntryResult { Name = item.Name, Status = "failed", Detail = ex.Message });
            }
        }
        Audit.Log("batch", "delete|ok=" + summary.Success + "|fail=" + summary.Failed + "|skip=" + summary.Skipped);
        return summary;
    }
}
