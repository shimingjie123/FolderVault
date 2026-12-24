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
            EnsureCurrentConfig(); // Q13：未完成改密或配置代际变化时，旧会话不得继续更新锁台账
            _locks = LockLedger.LoadStrict(EncKey, MacKey);
            DrainPendingLocksCore();
            _locks = LockLedger.LoadStrict(EncKey, MacKey);
        });
    }

    public void DrainPendingLocks()
    {
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            DrainPendingLocksCore();
        });
    }

    private void DrainPendingLocksCore()
    {
        EnsureCurrentConfig();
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
            EnsureCurrentConfig();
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
            EnsureCurrentConfig();
            var disk = LockLedger.LoadStrict(EncKey, MacKey);
            if (disk.RemoveAll(e => Same(e.Path, full)) > 0)
            {
                SaveLocksStrict(disk);
                _locks = disk;
                Audit.Log("lock", "unregister");
            }
        });
    }

    /// <summary>Q08：一次解锁操作的文件状态与台账状态分别报告，异常/保存失败也有明确待办。</summary>
    internal sealed class LockOpOutcome
    {
        public string Path { get; set; } = "";
        /// <summary>文件系统锁的最终意图：解除成功或确认缺失。</summary>
        public bool Success { get; set; }
        public bool FileChanged { get; set; }
        public bool LedgerSynced { get; set; }
        /// <summary>文件锁已变化但台账尚未同步，需要复核（已登记待对账时会自动重试）。</summary>
        public bool NeedsReview { get; set; }
        public string Message { get; set; } = "";
    }

    public LockOpOutcome UnlockEntryDetailed(LockEntry entry)
    {
        LastUnlockOutcome = null;
        try { UnlockEntry(entry); }
        catch (Exception ex)
        {
            return new LockOpOutcome { Path = entry.Path, Message = "解除未执行：" + ex.Message };
        }
        return LastUnlockOutcome ?? new LockOpOutcome { Path = entry.Path, Message = "未能取得锁，操作未执行。" };
    }

    public LockOpOutcome? LastUnlockOutcome { get; private set; }
    public List<LockOpOutcome> LastUnlockOutcomes { get; private set; } = new();

    /// <summary>解除单个锁：先读可读台账，再动文件，最后保存台账；保存失败给出待复核/已恢复的真实状态。返回完整成功。</summary>
    public bool UnlockEntry(LockEntry entry)
    {
        LastUnlockOfflineKept = 0;
        LastUnlockMissingRemoved = 0;
        var outcome = new LockOpOutcome { Path = entry.Path };
        var lockDone = false;
        Store.WithGlobalLock(() =>
        {
            lockDone = true;
            EnsureCurrentConfig(); // Q13：未完成改密/旧代际会话不得改动文件锁或台账
            List<LockEntry> disk;
            try { disk = LockLedger.LoadStrict(EncKey, MacKey); } // 先加载可读台账；失败直接抛且不动文件
            catch (Exception ex)
            {
                outcome.Message = "读取锁台账失败，未修改文件锁：" + ex.Message;
                throw;
            }

            bool wasMissing = !File.Exists(entry.Path) && !Directory.Exists(entry.Path);
            bool ok;
            bool removeFromLedger;
            string message;
            try { ok = UnlockEntryFileSystemOnly(entry, out message, out removeFromLedger); }
            catch (Exception ex)
            {
                outcome.Message = "解除文件锁时发生异常，已停止后续操作：" + ex.Message;
                Audit.Log("lock", "unlock-exception|" + ex.GetType().Name);
                return;
            }
            outcome.Message = message;

            if (!removeFromLedger)
            {
                if (IsLockTargetOffline(entry.Path)) LastUnlockOfflineKept = 1;
                outcome.Success = false;
                outcome.FileChanged = false;
                outcome.LedgerSynced = false; // 有意保留登记（离线/失败），不是未同步
                return;
            }

            // 文件状态已按意图处理：现在保存不含该条的台账
            var updated = new List<LockEntry>(disk);
            updated.RemoveAll(e => Same(e.Path, entry.Path));
            try
            {
                SaveLocksStrict(updated);
                _locks = updated;
                outcome.Success = ok;
                outcome.FileChanged = ok;
                outcome.LedgerSynced = true;
                LastUnlockMissingRemoved = wasMissing ? 1 : 0;
            }
            catch (Exception ex)
            {
                // 保存失败：不能让“显示已解除但台账仍在”静默存在。优先把文件恢复原锁定状态；
                // 恢复不了则登记待对账并明确要求复核。
                bool relocked = TryRelockOriginalState(entry);
                if (relocked)
                {
                    outcome.Success = false;
                    outcome.FileChanged = false;
                    outcome.LedgerSynced = true; // 台账未变且与文件状态一致
                    outcome.Message = "锁台账保存失败，已恢复原来的锁定状态，本次解除未生效：" + ex.Message;
                }
                else
                {
                    outcome.Success = false;
                    outcome.FileChanged = true;
                    outcome.LedgerSynced = false;
                    outcome.NeedsReview = true;
                    outcome.Message = "文件锁已解除/失效，但锁台账保存失败，已登记待对账（下次刷新会自动重试）：" + ex.Message;
                    try { LockLedger.QueuePending(entry.Path, false); } catch (Exception) { }
                }
                Audit.Log("lock", "unlock-ledger-save-fail");
                _locks = disk; // 反映磁盘真实台账（条目仍在），不假装已同步
            }
        });
        if (!lockDone) outcome.Message = "未能取得锁，操作未执行。";
        outcome.Path = entry.Path;
        LastUnlockOutcome = outcome;
        LastUnlockOutcomes = new List<LockOpOutcome> { outcome };
        LastLockOperationMessage = outcome.Message;
        return outcome.Success && outcome.LedgerSynced;
    }

    private static bool TryRelockOriginalState(LockEntry entry)
    {
        try
        {
            if (!File.Exists(entry.Path) && !Directory.Exists(entry.Path)) return false; // 文件确实不存在：无需恢复
            if (FileLock.IsLocked(entry.Path)) return true;
            var lr = FileLock.Lock(entry.Path);
            return lr.Ok;
        }
        catch (Exception) { return false; }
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
    public int UnlockAllLocked(out int failed, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        int failedLocal = 0;
        int ok = 0, offlineKept = 0, missingRemoved = 0, ledgerFailed = 0, notProcessed = 0;
        bool cancelled = false;
        LastUnlockOfflineKept = 0;
        LastUnlockMissingRemoved = 0;
        var outcomes = new List<LockOpOutcome>();
        LastUnlockOutcomes = outcomes;

        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig(); // Q13：未完成改密/旧代际会话不得批量解除锁
            List<LockEntry> snapshot;
            try { snapshot = LockLedger.LoadStrict(EncKey, MacKey); }
            catch (Exception ex)
            {
                failedLocal = 1;
                LastLockOperationMessage = "读取锁台账失败，未修改任何锁：" + ex.Message;
                throw; // 未进行任何文件改动，向上抛出真实原因
            }
            int total = snapshot.Count; // 固定分母：绝不随列表删除缩小
            var remaining = new List<LockEntry>(snapshot.Count);
            var succeeded = new List<(LockEntry Entry, bool WasMissing, bool Ok)>();

            for (int i = 0; i < snapshot.Count; i++)
            {
                if (ct.IsCancellationRequested)
                {
                    // 取消只停止尚未开始的项目；已解除/已失效的项目仍写入台账，彻底消除中间状态。
                    cancelled = true;
                    for (int j = i; j < snapshot.Count; j++)
                    {
                        remaining.Add(snapshot[j]);
                        failedLocal++;
                        notProcessed++;
                    }
                    break;
                }
                var entry = snapshot[i];
                progress?.Report("正在解除锁定 " + (i + 1) + "/" + total + "：" +
                                 Path.GetFileName(entry.Path.TrimEnd('\\')));
                try
                {
                    bool wasMissing = !File.Exists(entry.Path) && !Directory.Exists(entry.Path);
                    bool okItem = UnlockEntryFileSystemOnly(entry, out string msg, out bool removeFromLedger);
                    if (okItem && removeFromLedger)
                    {
                        succeeded.Add((entry, wasMissing, true));
                    }
                    else
                    {
                        failedLocal++;
                        remaining.Add(entry);
                        if (!removeFromLedger && IsLockTargetOffline(entry.Path)) offlineKept++;
                        outcomes.Add(new LockOpOutcome
                        {
                            Path = entry.Path, Success = false, FileChanged = false, LedgerSynced = true, Message = msg
                        });
                    }
                }
                catch (Exception ex)
                {
                    failedLocal++;
                    remaining.Add(entry);
                    outcomes.Add(new LockOpOutcome
                    {
                        Path = entry.Path, Success = false, FileChanged = false, LedgerSynced = true,
                        Message = "解除文件锁异常：" + ex.Message
                    });
                }
            }

            bool saved = true;
            string saveError = "";
            if (succeeded.Count > 0)
            {
                try { SaveLocksStrict(remaining); }
                catch (Exception ex) { saved = false; saveError = ex.Message; }
            }

            if (saved)
            {
                foreach (var s in succeeded)
                {
                    ok++;
                    if (s.WasMissing) missingRemoved++;
                    outcomes.Add(new LockOpOutcome
                    {
                        Path = s.Entry.Path, Success = true, FileChanged = true, LedgerSynced = true,
                        Message = "已解除防误删锁：" + Path.GetFileName(s.Entry.Path.TrimEnd('\\'))
                    });
                }
                _locks = succeeded.Count > 0 ? remaining : snapshot;
            }
            else
            {
                // Q08：保存失败时绝不把旧快照直接当新状态；优先恢复文件锁保持与磁盘台账一致，恢复不了的登记待对账。
                var latestDisk = new List<LockEntry>(snapshot);
                foreach (var s in succeeded)
                {
                    bool relocked = TryRelockOriginalState(s.Entry);
                    if (relocked)
                    {
                        failedLocal++;
                        ledgerFailed++;
                        outcomes.Add(new LockOpOutcome
                        {
                            Path = s.Entry.Path, Success = false, FileChanged = false, LedgerSynced = true,
                            Message = "锁台账保存失败，已恢复原锁定状态，本次未解除：" + saveError
                        });
                    }
                    else
                    {
                        ledgerFailed++;
                        missingRemoved += s.WasMissing ? 1 : 0;
                        outcomes.Add(new LockOpOutcome
                        {
                            Path = s.Entry.Path, Success = false, FileChanged = true, LedgerSynced = false, NeedsReview = true,
                            Message = "文件锁已解除/失效，但台账未能保存，已登记待对账（下次刷新自动重试）：" + saveError
                        });
                        try { LockLedger.QueuePending(s.Entry.Path, false); } catch (Exception) { }
                    }
                }
                // 重新读取真实磁盘台账；失败则保留当前内存值，绝不用更旧的快照覆盖
                try { _locks = LockLedger.LoadStrict(EncKey, MacKey); }
                catch (Exception) { Audit.Log("lock", "bulk-reload-fail"); }
                Audit.Log("lock", "unlock-all-save-fail");
            }

            LastUnlockOfflineKept = offlineKept;
            LastUnlockMissingRemoved = missingRemoved;
        });
        failed = failedLocal;

        int review = outcomes.Count(o => o.NeedsReview);
        LastLockOperationMessage = $"共 {ok + failedLocal} 项：解除成功/已清理 {ok} 项（含确认缺失移除 {missingRemoved} 项），未完成 {failedLocal} 项（磁盘暂不可用保留登记 {offlineKept} 项" +
                                   (cancelled ? "；已取消，剩余 " + notProcessed + " 项未处理" : "") +
                                   (review > 0 ? "；台账未同步需复核 " + review + " 项，已登记自动对账" : "") + "）。";
        Audit.Log("lock", "unlock-all|ok=" + ok + "|failed=" + failedLocal + "|offlineKept=" + offlineKept +
                          "|review=" + review + (cancelled ? "|cancelled" : ""));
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
