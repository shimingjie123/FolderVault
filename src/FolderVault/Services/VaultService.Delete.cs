using System.Security.Cryptography;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：彻底删除 / 移除失效记录
    // ---------- 彻底删除 ----------

    public void DeleteForever(VaultItem item)
    {
        try
        {
            Store.WithGlobalLock(() => DeleteForeverCore(item));
        }
        catch (Exception ex)
        {
            Audit.Log("delete", Audit.Mask(item.Name) + "|fail|" + ex.GetType().Name);
            throw;
        }
    }

    private void DeleteForeverCore(VaultItem item)
    {
        EnsureCurrentConfig();
        EnsureIndexUsable();

        if (!File.Exists(item.ContainerPath))
            throw new FileNotFoundException("容器文件已丢失：" + item.ContainerPath);

        var rec = new RecoveryRecord
        {
            Kind = Journal.KindDelete,
            Phase = "start",
            Id = item.Id,
            Original = item.OriginalPath,
            Pending = "",
            Container = item.ContainerPath,
            Name = item.Name,
            Sha256 = item.Sha256,
            IsDirectory = item.IsDirectory,
            Size = item.Size,
            Protected = item.Protected,
            HiddenAt = item.HiddenAt
        };
        Journal.Save(rec, EncKey, MacKey);

        // 回收站失败/被用户中止/容器仍在原处时，一律不删索引
        if (!ShellNative.Recycle(item.ContainerPath) || File.Exists(item.ContainerPath))
        {
            Journal.Clear(rec);
            throw new IOException("无法把容器送入回收站（可能被中止、超过配额或仍被占用）。" +
                                  "为安全起见本次未删除索引；如确认要永久删除，请手动删除该容器文件：\n" +
                                  item.ContainerPath);
        }

        SaveRestorePhase(rec, "recycled", "");
        RemoveItem(item);
        Persist();
        if (item.Protected) TryUnregisterProtected(item.Id, item.ContainerPath);
        Journal.Clear(rec);
        Audit.Log("delete", Audit.Mask(item.Name) + "|ok|" + item.Id[..8]);
    }

}
