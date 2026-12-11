namespace FolderVault;

/// <summary>Q-19：防误删锁台账的加载、登记与批量解除。</summary>
internal sealed partial class VaultService
{
    private List<LockEntry> _locks = new();

    /// <summary>当前登记的防误删锁（只读视图）。</summary>
    public IReadOnlyList<LockEntry> LockedPaths => _locks;

    /// <summary>解锁后调用：读取加密台账，并把命令行进程留下的变更并入。</summary>
    public void RefreshLockLedger()
    {
        _locks = LockLedger.Load(EncKey, MacKey);
        DrainPendingLocks();
    }

    /// <summary>把 locks.pending 里的加锁/解锁变更并入台账。</summary>
    public void DrainPendingLocks()
    {
        var pending = LockLedger.TakePending();
        if (pending.Count == 0) return;

        bool changed = false;
        foreach (var (path, locked) in pending)
        {
            if (locked)
            {
                if (_locks.Any(e => Same(e.Path, path))) continue;
                _locks.Add(new LockEntry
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
                changed |= _locks.RemoveAll(e => Same(e.Path, path)) > 0;
            }
        }
        if (changed) SaveLocks();
    }

    public void RegisterLock(string path, bool isDirectory, int originalAttributes)
    {
        string full = SafeFullPath(path);
        _locks.RemoveAll(e => Same(e.Path, full));
        _locks.Add(new LockEntry
        {
            Path = full,
            IsDirectory = isDirectory,
            OriginalAttributes = originalAttributes,
            LockedAt = DateTime.Now
        });
        SaveLocks();
        Audit.Log("lock", "register");
    }

    public void UnregisterLock(string path)
    {
        string full = SafeFullPath(path);
        if (_locks.RemoveAll(e => Same(e.Path, full)) > 0)
        {
            SaveLocks();
            Audit.Log("lock", "unregister");
        }
    }

    /// <summary>解除单个锁并更新台账；项目已不存在时只移除登记。</summary>
    public bool UnlockEntry(LockEntry entry)
    {
        if (!File.Exists(entry.Path) && !Directory.Exists(entry.Path))
        {
            UnregisterLock(entry.Path);
            return true;
        }
        var r = FileLock.Unlock(entry.Path);
        if (!r.Ok) return false;
        // 备用还原：ADS 标记丢失时，台账里的原属性仍能把只读/隐藏等恢复回去
        if (entry.OriginalAttributes != 0 && File.Exists(entry.Path))
        {
            try { File.SetAttributes(entry.Path, (FileAttributes)entry.OriginalAttributes); }
            catch (Exception) { }
        }
        UnregisterLock(entry.Path);
        return true;
    }

    /// <summary>批量解除全部登记锁；返回成功数量，failed 为失败数量。</summary>
    public int UnlockAllLocked(out int failed, IProgress<string>? progress = null)
    {
        failed = 0;
        int ok = 0;
        int index = 0;
        foreach (var entry in _locks.ToList())
        {
            progress?.Report("正在解除锁定 " + ++index + "/" + _locks.Count + "：" +
                             Path.GetFileName(entry.Path.TrimEnd('\\')));
            try
            {
                if (UnlockEntry(entry)) ok++;
                else failed++;
            }
            catch (Exception)
            {
                failed++;
            }
        }
        SaveLocks();
        Audit.Log("lock", "unlock-all|ok=" + ok + "|failed=" + failed);
        return ok;
    }

    private void SaveLocks()
    {
        try
        {
            LockLedger.Save(_locks, EncKey, MacKey);
        }
        catch (Exception ex)
        {
            Audit.Log("lock", "ledger-save-fail|" + ex.GetType().Name);
        }
    }

    private static string SafeFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception) { return path; }
    }

    private static bool Same(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
