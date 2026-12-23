namespace FolderVault;

/// <summary>Q-19 / L02 / L03 / F07：防误删锁台账的加载、登记与批量解除。</summary>
internal sealed partial class VaultService
{
    private List<LockEntry> _locks = new();
    public string LastLockOperationMessage { get; private set; } = "";
    public int LastUnlockOfflineKept { get; private set; }
    public int LastUnlockMissingRemoved { get; private set; }

#if FOLDERVAULT_TESTHOOK
    public static Func<bool>? LockLedgerSaveFaultHook = null; // 测试写失败注入
    public static int LockLedgerSaveCount;
#endif

    /// <summary>当前登记的防误删锁（只读视图）。</summary>
    public IReadOnlyList<LockEntry> LockedPaths => _locks;

#if FOLDERVAULT_TESTHOOK
    public static Func<string, bool>? LockVolumeOfflineOverride = null;
#endif

    public static bool IsLockTargetOffline(string path)
    {
#if FOLDERVAULT_TESTHOOK
        if (LockVolumeOfflineOverride != null) return LockVolumeOfflineOverride(path);
#endif
        try { return !IsVolumeReady(path); }
        catch { return true; } // 查询不到卷状态按暂不可用保留
    }

    public void RefreshLockLedger()
    {
        Store.WithGlobalLock(() =>
        {
            _locks = LockLedger.LoadStrict(EncKey, MacKey);
            DrainPendingLocksCore();
            _locks = LockLedger.LoadStrict(EncKey, MacKey);
        });
    }

    public void DrainPendingLocks()
    {
        Store.WithGlobalLock(() =>
        {
            DrainPendingLocksCore();
        });
    }

    private void DrainPendingLocksCore()
    {
        var batch = LockLedger.ClaimPendingBatch();
        if (batch.Count == 0)
        {
            if (File.Exists(LockLedger.BatchPath) && !LockLedger.AckPendingBatch())
                throw new IOException("清理空锁待处理批次失败。");
            return;
        }

        var disk = LockLedger.LoadStrict(EncKey, MacKey); // 锁内重读最新台账，避免两个窗口互相覆盖
        bool changed = false;
        foreach (var (path, locked) in batch)
        {
            if (locked)
            {
                if (disk.Any(e => Same(e.Path, path))) continue;
                disk.Add(new LockEntry
                {
                    Path = path,
                    IsDirectory = Directory.Exists(path),
                    OriginalAttributes = 0,
                    LockedAt = DateTime.Now
                });
                changed = true;
            }
            else
            {
                changed |= disk.RemoveAll(e => Same(e.Path, path)) > 0;
            }
        }

        if (changed) SaveLocksStrict(disk); // 落盘失败抛异常，batch 保留，绝不丢命令行变更
        if (!LockLedger.AckPendingBatch())
            Audit.Log("lock", "batch-ack-deferred"); // 下次幂等重放
        _locks = LockLedger.LoadStrict(EncKey, MacKey);
    }

    public void RegisterLock(string path, bool isDirectory, int originalAttributes)
    {
        string full = SafeFullPath(path);
        Store.WithGlobalLock(() =>
        {
            var disk = LockLedger.LoadStrict(EncKey, MacKey); // 读最新台账合并，防多窗口覆盖
            disk.RemoveAll(e => Same(e.Path, full));
            disk.Add(new LockEntry
            {
                Path = full,
                IsDirectory = isDirectory,
                OriginalAttributes = originalAttributes,
                LockedAt = DateTime.Now
            });
            SaveLocksStrict(disk); // 失败抛给 UI，不假装已登记
            _locks = disk;
        });
        Audit.Log("lock", "register");
    }

    public void UnregisterLock(string path)
    {
        string full = SafeFullPath(path);
        Store.WithGlobalLock(() =>
        {
            var disk = LockLedger.LoadStrict(EncKey, MacKey);
            if (disk.RemoveAll(e => Same(e.Path, full)) > 0)
            {
                SaveLocksStrict(disk);
                _locks = disk;
                Audit.Log("lock", "unregister");
            }
        });
    }

    /// <summary>解除单个锁：卷离线/状态未知保留登记并返回 false；卷在线确实已不存在才移除登记。</summary>
    public bool UnlockEntry(LockEntry entry)
    {
        bool result = false;
        LastUnlockOfflineKept = 0;
        LastUnlockMissingRemoved = 0;
        Store.WithGlobalLock(() =>
        {
            bool wasMissing = !File.Exists(entry.Path) && !Directory.Exists(entry.Path);
            bool ok = UnlockEntryFileSystemOnly(entry, out string message, out bool removeFromLedger);
            LastLockOperationMessage = message;
            if (!removeFromLedger)
            {
                if (IsLockTargetOffline(entry.Path)) LastUnlockOfflineKept = 1;
                return;
            }
            var disk = LockLedger.LoadStrict(EncKey, MacKey);
            disk.RemoveAll(e => Same(e.Path, entry.Path));
            SaveLocksStrict(disk); // 先落盘成功再改内存，保存失败抛给 UI
            _locks = disk;
            LastUnlockMissingRemoved = wasMissing ? 1 : 0;
            result = ok;
        });
        return result;
    }

    private static bool UnlockEntryFileSystemOnly(LockEntry entry, out string message, out bool removeFromLedger)
    {
        bool volumeOffline = IsLockTargetOffline(entry.Path);
        bool exists = File.Exists(entry.Path) || Directory.Exists(entry.Path);
        if (!exists)
        {
            if (volumeOffline)
            {
                message = "磁盘当前不可用，已保留台账登记（接回磁盘后再解除）：" + entry.Path;
                removeFromLedger = false;
                return false;
            }
            // 卷在线且文件确实不存在：无需解锁文件本身，只移除失效台账
            message = "文件已不存在（磁盘在线），已移除台账登记：" + entry.Path;
            removeFromLedger = true;
            return true;
        }

        var r = FileLock.Unlock(entry.Path);
        if (!r.Ok)
        {
            message = r.Message;
            removeFromLedger = false;
            return false;
        }
        if (entry.OriginalAttributes != 0 && File.Exists(entry.Path))
        {
            try { File.SetAttributes(entry.Path, (FileAttributes)entry.OriginalAttributes); }
            catch (Exception) { }
        }
        message = "已解除防误删锁：" + Path.GetFileName(entry.Path.TrimEnd('\\'));
        removeFromLedger = true;
        return true;
    }

    /// <summary>
    /// 批量解除（F07/L03）：一次读取台账快照作为固定分母；逐项只做文件系统操作与内存合并，
    /// 全部处理后最多原子保存一次台账（而不是每项保存一次）。
    /// </summary>
    public int UnlockAllLocked(out int failed, IProgress<string>? progress = null)
    {
        int failedLocal = 0;
        int ok = 0, offlineKept = 0, missingRemoved = 0;
        LastUnlockOfflineKept = 0;
        LastUnlockMissingRemoved = 0;

        Store.WithGlobalLock(() =>
        {
            var snapshot = LockLedger.LoadStrict(EncKey, MacKey);
            int total = snapshot.Count; // 固定分母：绝不随列表删除缩小
            var remaining = new List<LockEntry>(snapshot.Count);

            for (int i = 0; i < snapshot.Count; i++)
            {
                var entry = snapshot[i];
                progress?.Report("正在解除锁定 " + (i + 1) + "/" + total + "：" +
                                 Path.GetFileName(entry.Path.TrimEnd('\\')));
                try
                {
                    bool wasMissing = !File.Exists(entry.Path) && !Directory.Exists(entry.Path);
                    bool okItem = UnlockEntryFileSystemOnly(entry, out _, out bool removeFromLedger);
                    if (okItem && removeFromLedger)
                    {
                        ok++;
                        if (wasMissing) missingRemoved++;
                    }
                    else
                    {
                        failedLocal++;
                        remaining.Add(entry);
                        if (!removeFromLedger && IsLockTargetOffline(entry.Path)) offlineKept++;
                    }
                }
                catch (Exception)
                {
                    failedLocal++;
                    remaining.Add(entry);
                }
            }

            // 成功处理的项从台账剔除后一次性原子写；失败/离线项原样保留
            if (remaining.Count != snapshot.Count)
            {
                SaveLocksStrict(remaining);
                _locks = remaining;
            }
            else _locks = snapshot;

            LastUnlockOfflineKept = offlineKept;
            LastUnlockMissingRemoved = missingRemoved;
        });
        failed = failedLocal;

        LastLockOperationMessage = $"共 {ok + failedLocal} 项：解除成功/已清理 {ok} 项（含确认缺失移除 {missingRemoved} 项），未完成 {failedLocal} 项（磁盘暂不可用保留登记 {offlineKept} 项）。";
        Audit.Log("lock", "unlock-all|ok=" + ok + "|failed=" + failedLocal + "|offlineKept=" + offlineKept);
        return ok;
    }

    private void SaveLocksStrict(List<LockEntry> entries)
    {
#if FOLDERVAULT_TESTHOOK
        LockLedgerSaveCount++;
        if (LockLedgerSaveFaultHook != null && LockLedgerSaveFaultHook())
            throw new IOException("模拟锁台账写入失败");
#endif
        LockLedger.Save(entries, EncKey, MacKey);
    }

    private static string SafeFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception) { return path; }
    }

    private static bool Same(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
