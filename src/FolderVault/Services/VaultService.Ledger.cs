using System.Text.Json;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：.fvlock 台账、失效登记清理与撤销、日志隔离、登记扫描、备注
    // ---------- .fvlock 台账 ----------

    private static void EnsureLedger(VaultConfig cfg) =>
        cfg.ProtectedContainers ??= new List<ProtectedEntry>();

    private static void ConfigLedgerAdd(VaultConfig cfg, string id, string path)
    {
        EnsureLedger(cfg);
        if (cfg.ProtectedContainers.Any(x =>
                string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)))
            return;
        cfg.ProtectedContainers.Add(new ProtectedEntry { Id = id, Path = path });
    }

    private static bool HasOfflineKnownVolumes(VaultConfig? cfg, out List<string> offline)
    {
        offline = new List<string>();
        if (cfg?.KnownVolumes == null) return false;
        foreach (var root in cfg.KnownVolumes)
        {
            if (string.IsNullOrEmpty(root)) continue;
            bool ready;
            try { ready = new DriveInfo(root).IsReady; }
            catch (Exception) { ready = false; }
            if (!ready) offline.Add(root);
        }
        return offline.Count > 0;
    }

    /// <summary>登记一个原位密码保护容器；配置写失败会让调用方回滚，避免“隐藏成功但改密漏掉”。</summary>
    private void RegisterProtectedContainer(string id, string path)
    {
        var cfg = LoadConfigWithLedger();
        ConfigLedgerAdd(cfg, id, path);
        SaveConfigSealed(cfg);
    }

    /// <summary>
    /// 移除台账条目；path 为空时按 Id 移除所有副本，否则只移除完全匹配的那一份。
    /// 配置不可读时由调用方转换为警告，不能因此丢掉已经恢复的数据。
    /// </summary>
    private void UnregisterProtectedContainer(string id, string? path = null)
    {
        VaultConfig cfg;
        try { cfg = LoadConfigWithLedger(); }
        catch (Exception) { return; }
        EnsureLedger(cfg);
        int removed = cfg.ProtectedContainers.RemoveAll(x =>
            string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase) &&
            (path == null || string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)));
        if (removed > 0) SaveConfigSealed(cfg);
    }

    /// <summary>移除某个 Id 的全部台账条目（恢复/删除后清理，也可用于人工纠正）。返回移除条数。</summary>
    public int RemoveLedgerEntries(string id)
    {
        int removed = 0;
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig(); // Q13：未完成改密/旧代际会话不得修改登记台账
            var cfg = LoadConfigWithLedger();
            EnsureLedger(cfg);
            removed = cfg.ProtectedContainers.RemoveAll(x =>
                string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removed > 0) SaveConfigSealed(cfg);
        });
        return removed;
    }

    private void TryUnregisterProtected(string id, string? path = null)
    {
        try { UnregisterProtectedContainer(id, path); }
        catch (Exception ex)
        {
            Audit.Log("protected", "unregister-fail|" + ex.GetType().Name);
        }
    }

    private static bool LedgerContains(VaultConfig cfg, string id, string path)
    {
        EnsureLedger(cfg);
        return cfg.ProtectedContainers.Any(x =>
            string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>把索引中已有的 .fvlock 记录补进台账，兼容升级前的配置。</summary>
    private static bool SyncLedgerFromItems(VaultConfig cfg, IEnumerable<VaultItem> items)
    {
        EnsureLedger(cfg);
        bool changed = false;
        foreach (var it in items)
        {
            if (!it.Protected || string.IsNullOrEmpty(it.ContainerPath)) continue;
            if (!it.ContainerPath.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase)) continue;
            if (LedgerContains(cfg, it.Id, it.ContainerPath)) continue;
            ConfigLedgerAdd(cfg, it.Id, it.ContainerPath);
            changed = true;
        }
        return changed;
    }

    /// <summary>改密前的人类可读阻断项：缺容器、离线卷、离线 .fvlock。</summary>
    public List<string> GetPasswordChangeBlockers()
    {
        var list = new List<string>();
        VaultConfig cfg;
        try { cfg = LoadConfigWithLedger(); }
        catch (Exception) { return new List<string> { "配置文件不可读，无法确认保险箱状态。" }; }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in cfg.KnownVolumes ?? new List<string>())
        {
            if (string.IsNullOrEmpty(root)) continue;
            if (!IsVolumeReady(root) && seen.Add("vol:" + root))
                list.Add("曾用过保险箱的磁盘当前不可用：" + root);
        }

        foreach (var it in Items)
        {
            if (File.Exists(it.ContainerPath)) continue;
            string key = "path:" + it.ContainerPath;
            if (!seen.Add(key)) continue;
            string where = IsVolumeReady(it.ContainerPath) ? "文件缺失" : "所在磁盘不可用";
            list.Add((it.Protected ? "密码保护容器" : "隐藏容器") + where + "：" +
                     it.Name + " → " + it.ContainerPath);
        }

        foreach (var e in cfg.ProtectedContainers ?? new List<ProtectedEntry>())
        {
            if (File.Exists(e.Path)) continue;
            string key = "path:" + e.Path;
            if (!seen.Add(key)) continue;
            string where = IsVolumeReady(e.Path) ? "文件缺失" : "所在磁盘不可用";
            list.Add("密码保护登记" + where + "：" + e.Path);
        }

        return list;
    }

    /// <summary>
    /// 用户明确表示“这些磁盘/文件已经永久丢失”时，移除对应索引记录、.fvlock 台账和离线卷登记。
    /// 调用方必须先做醒目确认；之后即使磁盘找回，旧容器也不会被轮换。
    ///
    /// Q-06：includeOffline=false 时只移除“磁盘在线、文件确实缺失”的登记，暂时离线的磁盘一律保留
    /// （以前会把拔掉的移动硬盘记录直接删掉且不可撤销）。被移除的登记写入加密的撤销清单。
    /// </summary>
    public void DiscardUnavailable(bool includeOffline, out int records, out int protectedEntries, out int volumes)
    {
        int r = 0, p = 0, v = 0;
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            var cfg = LoadConfigWithLedger();

            if (Items.Any(x => !File.Exists(x.ContainerPath)))
                EnsureIndexUsable();

            var undo = new List<DiscardedRecord>();

            foreach (var it in Items.ToList())
            {
                if (File.Exists(it.ContainerPath)) continue;
                // Q-06：磁盘只是暂时离线时保留记录，接回后一切照常
                if (!includeOffline && !IsVolumeReady(it.ContainerPath)) continue;
                undo.Add(new DiscardedRecord { Item = it, At = DateTime.Now });
                RemoveItem(it);
                r++;
            }
            if (r > 0) Persist();

            EnsureLedger(cfg);
            var ledger = cfg.ProtectedContainers ?? new List<ProtectedEntry>();
            cfg.ProtectedContainers = ledger;
            foreach (var e in ledger.ToList())
            {
                if (File.Exists(e.Path)) continue;
                if (!includeOffline && !IsVolumeReady(e.Path)) continue;
                undo.Add(new DiscardedRecord
                {
                    Ledger = new ProtectedEntry { Id = e.Id, Path = e.Path },
                    At = DateTime.Now
                });
                ledger.Remove(e);
                p++;
            }

            if (cfg.KnownVolumes != null)
            {
                foreach (var root in cfg.KnownVolumes.ToList())
                {
                    if (string.IsNullOrEmpty(root) || IsVolumeReady(root)) continue;
                    if (!includeOffline) continue;
                    undo.Add(new DiscardedRecord { Volume = root, At = DateTime.Now });
                    cfg.KnownVolumes.Remove(root);
                    v++;
                }
            }

            if (p > 0 || v > 0) SaveConfigSealed(cfg);
            if (undo.Count > 0) SaveDiscardUndo(undo);
            Audit.Log("discard",
                "records=" + r + "|protected=" + p + "|volumes=" + v + "|offline=" + includeOffline);
        });
        records = r;
        protectedEntries = p;
        volumes = v;
    }

    /// <summary>Q-06：预览将被清理的登记（只读）。UI 用它区分“确定缺失”和“只是磁盘没接回”。</summary>
    public DiscardPlan PreviewDiscard()
    {
        var plan = new DiscardPlan();
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            var cfg = LoadConfigWithLedger();
            if (cfg == null) return;

            foreach (var it in Items)
            {
                if (File.Exists(it.ContainerPath)) continue;
                string desc = (it.Protected ? "密码保护容器：" : "隐藏容器：") + it.Name + " → " + it.ContainerPath;
                if (IsVolumeReady(it.ContainerPath)) plan.SafeToRemove.Add(desc);
                else plan.OfflineBlocked.Add(desc);
            }

            foreach (var e in cfg.ProtectedContainers ?? new List<ProtectedEntry>())
            {
                if (File.Exists(e.Path)) continue;
                string desc = "密码保护登记：" + e.Path;
                if (IsVolumeReady(e.Path)) plan.SafeToRemove.Add(desc);
                else plan.OfflineBlocked.Add(desc);
            }

            foreach (var root in cfg.KnownVolumes ?? new List<string>())
            {
                if (string.IsNullOrEmpty(root)) continue;
                if (!IsVolumeReady(root)) plan.OfflineVolumes.Add(root);
            }
        });
        return plan;
    }

    /// <summary>Q-06：撤销上一次清理（把被移除的登记恢复回去；容器已不存在的条目会被跳过）。</summary>
    public (int Restored, int Skipped) UndoLastDiscard()
    {
        int restored = 0, skipped = 0;
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            var records = LoadDiscardUndo();
            if (records.Count == 0) return;

            var cfg = LoadConfigWithLedger();
            bool indexChanged = false;

            foreach (var rec in records)
            {
                if (rec.Item != null)
                {
                    if (Items.Any(x => string.Equals(x.Id, rec.Item.Id, StringComparison.OrdinalIgnoreCase)) ||
                        !File.Exists(rec.Item.ContainerPath))
                    {
                        skipped++;
                        continue;
                    }
                    AddItem(rec.Item);
                    indexChanged = true;
                    restored++;
                }
                else if (rec.Ledger != null && cfg != null)
                {
                    EnsureLedger(cfg);
                    if (cfg.ProtectedContainers.Any(x =>
                            string.Equals(x.Path, rec.Ledger.Path, StringComparison.OrdinalIgnoreCase)) ||
                        !File.Exists(rec.Ledger.Path))
                    {
                        skipped++;
                        continue;
                    }
                    cfg.ProtectedContainers.Add(rec.Ledger);
                    restored++;
                }
                else if (rec.Volume != null && cfg != null)
                {
                    cfg.KnownVolumes ??= new List<string>();
                    if (cfg.KnownVolumes.Any(x => string.Equals(x, rec.Volume, StringComparison.OrdinalIgnoreCase)))
                    {
                        skipped++;
                        continue;
                    }
                    cfg.KnownVolumes.Add(rec.Volume);
                    restored++;
                }
            }

            if (indexChanged) Persist();
            if (cfg != null) SaveConfigSealed(cfg);
            DeleteDiscardUndo();
            Audit.Log("discard-undo", "restored=" + restored + "|skipped=" + skipped);
        });
        return (restored, skipped);
    }

    private void SaveDiscardUndo(List<DiscardedRecord> records)
    {
        try
        {
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(records);
            Store.WriteAtomic(AppPaths.DiscardUndoFile, Crypto.EncryptBytes(plain, EncKey, MacKey));
        }
        catch (Exception ex)
        {
            Audit.Log("discard", "undo-save-fail|" + ex.GetType().Name);
        }
    }

    private List<DiscardedRecord> LoadDiscardUndo()
    {
        try
        {
            if (!File.Exists(AppPaths.DiscardUndoFile)) return new List<DiscardedRecord>();
            byte[] plain = Crypto.DecryptBytes(
                Store.ReadAllBytesWithRetry(AppPaths.DiscardUndoFile), EncKey, MacKey);
            return JsonSerializer.Deserialize<List<DiscardedRecord>>(plain) ?? new List<DiscardedRecord>();
        }
        catch (Exception)
        {
            return new List<DiscardedRecord>();
        }
    }

    private static void DeleteDiscardUndo()
    {
        try { if (File.Exists(AppPaths.DiscardUndoFile)) File.Delete(AppPaths.DiscardUndoFile); }
        catch (Exception) { }
    }

    /// <summary>
    /// 把剩余无法自动处理的恢复日志改名为 .quarantined-*，使 HasJournalFiles 不再阻塞改密。
    /// 文件仍保留在同一目录，供人工核对。另一个活动进程持有的日志会跳过。
    /// </summary>
    public void QuarantineRemainingJournals(out int quarantined, out int skippedLive)
    {
        int q = 0, live = 0;
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            RecoverAllCore(); // 先尽力自动收尾；剩余冲突/损坏才隔离
            q = Journal.QuarantineAll(EncKey, MacKey, out live);
            q += Journal.QuarantineLegacy();
            Audit.Log("journal", "quarantined=" + q + "|live=" + live);
        });
        quarantined = q;
        skippedLive = live;
    }

    /// <summary>扫描用户选择的目录，把可解密的 .fvlock 登记进台账；用于索引丢失或外部复制场景。</summary>
    public (int Found, int Added, int Corrupt) ScanProtectedContainers(string root,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        int found = 0, added = 0, corrupt = 0;
        var paths = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*.fvlock"))
                    paths.Add(f);
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    FileAttributes a;
                    try { a = File.GetAttributes(d); }
                    catch (Exception) { continue; }
                    if ((a & FileAttributes.ReparsePoint) == 0) stack.Push(d);
                }
            }
            catch (Exception)
            {
                // 无权限目录跳过，继续扫描其余部分
            }
        }

        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            var cfg = LoadConfigWithLedger();
            EnsureLedger(cfg);
            int i = 0;
            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                if (++i % 20 == 0) progress?.Report("已检查 " + i + "/" + paths.Count + " 个 .fvlock…");
                found++;
                ContainerReadResult read;
                try { read = ContainerMeta.ReadBest(path, EncKey, MacKey, ct); }
                catch (Exception) { corrupt++; continue; }

                var meta = read.Meta;
                if (meta == null || !Guid.TryParseExact(meta.Id, "N", out _) ||
                    string.IsNullOrWhiteSpace(meta.Name) ||
                    string.IsNullOrWhiteSpace(meta.OriginalPath) ||
                    !Path.IsPathFullyQualified(meta.OriginalPath) || meta.Size < 0)
                {
                    corrupt++;
                    continue;
                }

                if (LedgerContains(cfg, meta.Id, path)) continue;
                ConfigLedgerAdd(cfg, meta.Id, path);
                added++;
            }
            if (added > 0) SaveConfigSealed(cfg);
            Audit.Log("scan-protected", "found=" + found + "|added=" + added + "|corrupt=" + corrupt);
        });

        return (found, added, corrupt);
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, r, 0, a.Length);
        Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
        return r;
    }

    /// <summary>Q-17：设置/清除备注。备注明文存索引，只用于辨认，不要写密码。</summary>
    public void SetNote(VaultItem item, string? note)
    {
        string trimmed = (note ?? "").Trim();
        if (trimmed.Length > 200) throw new InvalidOperationException("备注最多 200 个字符。");
        _mutationSeq++; // S3：直接写索引的路径同样宣告本地写入，旧刷新快照随即失效

        // I03：在全局锁内读取最新磁盘索引，只改 Note 字段：
        // 1) 不基于旧会话对象整条 upsert，绝不回写 B 迁移后的旧路径或复活 B 已删除的项；
        // 2) 不碰会话 _dirty，写失败也不会把本次备注残留到下一次 Persist。
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            EnsureIndexUsable();
            Store.WithIndexLock(() =>
            {
                var state = Store.LoadIndexState(EncKey, MacKey);
                var next = state.Items.Select(CloneVaultItem).ToList();
                var latest = next.FirstOrDefault(i => string.Equals(i.Id, item.Id, StringComparison.OrdinalIgnoreCase))
                             ?? throw new InvalidOperationException("这条记录已不在索引里（可能已被其它窗口恢复或删除），未修改备注。");
                latest.Note = trimmed;
                Store.SaveIndexWithState(next, state, EncKey, MacKey);

                // 写盘成功后再同步本会话内存对象，不无条件重读一次索引
                var local = Items.FirstOrDefault(i => string.Equals(i.Id, latest.Id, StringComparison.OrdinalIgnoreCase));
                if (local != null) local.Note = trimmed;
                try
                {
                    _appliedIndexGeneration = Math.Max(_appliedIndexGeneration,
                        Store.ReadEffectiveIndexGeneration(EncKey, MacKey));
                }
                catch (Exception) { }
            });
        });
        Audit.Log("item", "note|" + item.Id[..8] + "|" + (trimmed.Length == 0 ? "clear" : "set"));
    }

    private static VaultItem CloneVaultItem(VaultItem x) => new()
    {
        Id = x.Id, Name = x.Name, OriginalPath = x.OriginalPath, IsDirectory = x.IsDirectory,
        Size = x.Size, HiddenAt = x.HiddenAt, ContainerPath = x.ContainerPath, Sha256 = x.Sha256,
        PayloadSha256 = x.PayloadSha256, ManifestHash = x.ManifestHash, Protected = x.Protected,
        PendingPath = x.PendingPath, Note = x.Note
    };

    private void AddItem(VaultItem item)
    {
        Items.Add(item);
        _removed.Remove(item.Id);
        _dirty[item.Id] = item;
    }

    private void TouchItem(VaultItem item)
    {
        _dirty[item.Id] = item;
    }

    private void RemoveItem(VaultItem item)
    {
        Items.Remove(item);
        _dirty.Remove(item.Id);
        _removed.Add(item.Id);
    }

    private void ReplaceItems(List<VaultItem> items)
    {
        Items.Clear();
        Items.AddRange(items);
        _dirty.Clear();
        _removed.Clear();
    }

    /// <summary>
    /// 读-改-写：在互斥区内重新读取磁盘索引，叠加本进程的变更后再落盘。
    /// 直接整份覆盖会让并发实例互相覆盖对方的记录（丢记录 = 容器成孤儿）。
    /// </summary>
    private void Persist(bool allowCreateMissing = false, bool forceSnapshot = false)
    {
        if (IndexUnreadable)
            throw new InvalidOperationException(
                "索引文件当前无法读取（权限不足或被占用），已拒绝写入以免覆盖既有记录。");
        _mutationSeq++; // S3：写入一开始，此前发起的刷新快照即失效
#if FOLDERVAULT_TESTHOOK
        PersistMutationStarted?.Invoke();
#endif
        Store.WithIndexLock(() =>
        {
            bool filesMissing = !File.Exists(AppPaths.IndexFile) && !File.Exists(AppPaths.IndexBackup);
            if (filesMissing && !allowCreateMissing)
            {
                // I06：即使 IndexMissing 已为 true，也只有完整扫描重建（allowCreateMissing）才能写空索引；
                // 普通 Persist 绝不允许把内存空列表直接落盘并清掉缺失标志。
                IndexMissing = true;
                throw new InvalidOperationException(
                    "索引文件缺失或当前不可写。请使用「工具 → 从容器重建索引」完整扫描恢复后再试。");
            }

            // S2：普通写入不能因为历史遗留的强制重写标志，就用空基线覆盖有效索引。
            // 先尝试读取磁盘上的最新索引状态；只有磁盘确实读不出来（本会话因索引损坏进入待重写状态）才允许空基线。
            Store.IndexLoadState? state = null;
            string readFailure = "";
            try { state = Store.LoadIndexState(EncKey, MacKey); }
            catch (Exception ex) { readFailure = ex.Message; }
            bool forcedEmpty = false;
            if (state == null)
            {
                if (!_forceIndexRewrite || filesMissing)
                    throw new InvalidOperationException(
                        "索引或增量日志当前无法完整读取，已拒绝写入以免覆盖既有记录：" + readFailure, new IOException(readFailure));
                state = new Store.IndexLoadState { Items = new List<VaultItem>() };
                forcedEmpty = true;
            }
            var merged = MergeWithDisk(state.Items);
            // A-05：解锁/修复需要把主备写成同代际，强制走全量快照；普通操作走增量 WAL
            if (forceSnapshot || forcedEmpty || _forceIndexRewrite) Store.SaveIndexSnapshot(merged, EncKey, MacKey);
            // Q-22：复用锁内已读取的磁盘与 WAL 回放状态，省掉二次读取；残尾时自动落快照
            else Store.SaveIndexWithState(merged, state, EncKey, MacKey);

            Items.Clear();
            Items.AddRange(merged);
            _dirty.Clear();
            _removed.Clear();
            _forceIndexRewrite = false;
            IndexMissing = false;
            IndexDamaged = false;
            IndexUnreadable = false;
            try
            {
                _appliedIndexGeneration = Math.Max(_appliedIndexGeneration,
                    Store.ReadEffectiveIndexGeneration(EncKey, MacKey));
            }
            catch (Exception) { }
        });
    }

    /// <summary>磁盘索引 + 本次会话变更（先剔已删除，再叠加脏记录），保持隐藏时间顺序。</summary>
    private List<VaultItem> MergeWithDisk(List<VaultItem> disk)
    {
        var byId = new Dictionary<string, VaultItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in disk)
        {
            if (_removed.Contains(it.Id)) continue;
            byId[it.Id] = it;
        }
        foreach (var kv in _dirty) byId[kv.Key] = kv.Value;
        return byId.Values.OrderBy(x => x.HiddenAt).ToList();
    }

    /// <summary>
    /// 改密/轮换收尾会用新密钥整体重写索引。重写前必须把盘上记录并进来：
    /// 解锁后其他实例（例如资源管理器拉起的 --hide 进程）可能已新增记录，
    /// 直接写内存快照会让这些记录消失，容器变成孤儿。
    /// 调用方必须已持有全局操作锁，且已确认索引可读。
    /// </summary>
    private void MergeDiskIndexForRewrite()
    {
        if (_forceIndexRewrite) return;
        var merged = MergeWithDisk(Store.LoadIndex(EncKey, MacKey));
        // 原地复用同 ID 的 VaultItem 对象：UI 和调用方可能已持有这些对象的引用，
        // 若整批替换为新反序列化实例，后续改 ContainerPath 等字段不会反映到旧引用上。
        var existingById = new Dictionary<string, VaultItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var cur in Items) existingById[cur.Id] = cur;
        var next = new List<VaultItem>(merged.Count);
        foreach (var inc in merged)
        {
            if (existingById.TryGetValue(inc.Id, out var cur))
            {
                cur.Name = inc.Name;
                cur.OriginalPath = inc.OriginalPath;
                cur.ContainerPath = inc.ContainerPath;
                cur.PendingPath = inc.PendingPath;
                cur.Size = inc.Size;
                cur.HiddenAt = inc.HiddenAt;
                cur.Sha256 = inc.Sha256;
                cur.PayloadSha256 = inc.PayloadSha256;
                cur.ManifestHash = inc.ManifestHash;
                cur.IsDirectory = inc.IsDirectory;
                cur.Protected = inc.Protected;
                cur.Note = inc.Note;
                next.Add(cur);
            }
            else next.Add(inc);
        }
        Items.Clear();
        Items.AddRange(next);
        _dirty.Clear();
        _removed.Clear();
    }

    public List<VaultItem> ReadIndexSnapshotFromDisk()
    {
        EnsureCurrentConfig();
        EnsureIndexUsable();
        List<VaultItem> result = new();
        Store.WithIndexLock(TimeSpan.FromSeconds(3), () =>
        {
            if (!File.Exists(AppPaths.IndexFile) && !File.Exists(AppPaths.IndexBackup))
            {
                IndexMissing = true;
                throw new InvalidOperationException("索引文件已被删除。请使用「工具 → 从容器重建索引」恢复列表。");
            }
            result = Store.LoadIndex(EncKey, MacKey); // 返回全新反序列化对象列表，后台持有安全
        });
        return result;
    }

    public void ApplyIndexSnapshot(IReadOnlyList<VaultItem> snapshot)
    {
        var current = new Dictionary<string, VaultItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in Items) current[it.Id] = it;
        Items.Clear();
        foreach (var inc in snapshot)
        {
            if (current.TryGetValue(inc.Id, out var existing))
            {
                existing.Name = inc.Name;
                existing.OriginalPath = inc.OriginalPath;
                existing.ContainerPath = inc.ContainerPath;
                existing.PendingPath = inc.PendingPath;
                existing.Size = inc.Size;
                existing.HiddenAt = inc.HiddenAt;
                existing.Sha256 = inc.Sha256;
                existing.PayloadSha256 = inc.PayloadSha256;
                existing.ManifestHash = inc.ManifestHash;
                existing.IsDirectory = inc.IsDirectory;
                existing.Protected = inc.Protected;
                existing.Note = inc.Note;
                Items.Add(existing);
            }
            else Items.Add(inc);
        }
        _dirty.Clear();
        _removed.Clear();
    }

    /// <summary>
    /// Q11：后台只读捕获一份完整、独立的刷新快照（配置代际、根位置、索引、锁台账），
    /// 不修改任何会话/共享状态。读失败绝不改根位置、不清本地变更；由 UI 在核对版本后一次切换。
    /// </summary>
    internal sealed class VaultRefreshSnapshot
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
        public string ConfigId { get; set; } = "";
        public string VaultRoot { get; set; } = "";
        public List<string> VaultRoots { get; set; } = new();
        public long IndexGeneration { get; set; }
        /// <summary>S3：捕获该快照的服务实例；只有同一实例捕获的快照才需要核对本地写入序号（其他实例的快照按其自身代际核对）。</summary>
        public VaultService? Owner { get; set; }
        /// <summary>S3：捕获时服务的本地写入序号；应用时不一致说明捕获后已有本地写入开始，旧快照失效。</summary>
        public long MutationSeq { get; set; }
        public List<VaultItem> Items { get; set; } = new();
        public List<LockEntry> Locks { get; set; } = new();
        public bool LockFailed { get; set; }
        public string LockError { get; set; } = "";
    }

    public VaultRefreshSnapshot CaptureRefreshSnapshot()
    {
        var snap = new VaultRefreshSnapshot();
        try
        {
            // S3：按 全局锁 → 索引锁 的顺序，在同一时点取得一致的配置/根位置/索引与代际/锁台账快照；
            // 全程只读，不修改会话或任何共享状态，也不触碰 UI 正在使用的列表。
            Store.WithGlobalLock(() =>
            {
                var cfg = Store.LoadConfig(out _);
                if (cfg == null) throw new InvalidOperationException("配置文件已丢失，无法刷新。");
                snap.ConfigId = cfg.ConfigId ?? "";
                snap.VaultRoot = cfg.VaultRoot ?? "";
                snap.VaultRoots = new List<string>(cfg.VaultRoots ?? new List<string>());
                if (!string.Equals(snap.ConfigId, ConfigId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("主密码已在另一个 FolderVault 实例中修改，请重新启动并解锁。");
                snap.Owner = this;
                snap.MutationSeq = Volatile.Read(ref _mutationSeq);
                Store.WithIndexLock(TimeSpan.FromSeconds(3), () =>
                {
                    if (!File.Exists(AppPaths.IndexFile) && !File.Exists(AppPaths.IndexBackup))
                        throw new InvalidOperationException("索引文件已被删除。请使用「工具 → 从容器重建索引」恢复列表。");
                    var state = Store.LoadIndexState(EncKey, MacKey, out _);
                    // F2：复用同一次加载得到的条目与代际；不再为“读代际”二次解密整份索引
                    snap.Items = state.Items; // 全新反序列化对象，后台持有安全
                    snap.IndexGeneration = Math.Max(state.BaseGeneration, state.Wal.LastGeneration);
                    if (state.Wal.Corrupt)
                        throw new InvalidDataException("索引增量日志存在中段损坏（" + state.Wal.CorruptReason + "），无法生成刷新快照。");
                });
                try { snap.Locks = LockLedger.LoadStrict(EncKey, MacKey); }
                catch (Exception ex)
                {
                    snap.LockFailed = true;
                    snap.LockError = ex.Message; // 锁台账暂不可读：保留上次成功数据，单独提示
                }
            });
            snap.Ok = true;
        }
        catch (Exception ex)
        {
            snap.Ok = false;
            snap.Error = ex.Message;
        }
        return snap;
    }

    /// <summary>
    /// UI 线程核对后一次应用快照。S2/S3：只有当快照完整、可信、仍是最新，且本会话没有未提交变更、
    /// 捕获后没有新的本地写入开始时才应用，并在应用成功后统一复位全部索引故障标志；
    /// 任何条件不满足都返回 false 且不改动任何状态（避免过期快照覆盖最新状态或清掉写入方状态）。
    /// </summary>
    public bool ApplyRefreshSnapshot(VaultRefreshSnapshot snap)
    {
        if (snap == null || !snap.Ok) return false;
        if (!string.Equals(snap.ConfigId, ConfigId, StringComparison.OrdinalIgnoreCase)) return false;
        // 同一实例捕获的快照：捕获后只要有本地写入开始（即使该写入失败），旧快照即失效
        if (ReferenceEquals(snap.Owner, this) && snap.MutationSeq != Volatile.Read(ref _mutationSeq)) return false;
        if (_dirty.Count > 0 || _removed.Count > 0) return false;                 // 有尚未提交的本地变更
        if (snap.IndexGeneration >= 0 && snap.IndexGeneration < _appliedIndexGeneration) return false; // 旧代际

        // 应用前核对磁盘：快照捕获后若其他实例/本实例已写入（代际变化），本快照即过期，拒绝应用
        bool stillLatest = false;
        try
        {
            Store.WithIndexLock(TimeSpan.FromSeconds(1), () =>
            {
                long diskGen = Store.ReadEffectiveIndexGeneration(EncKey, MacKey);
                stillLatest = snap.IndexGeneration >= 0 ? diskGen == snap.IndexGeneration : diskGen < 0;
                if (stillLatest && snap.IndexGeneration >= 0)
                    stillLatest = snap.IndexGeneration >= _appliedIndexGeneration;
            });
        }
        catch (Exception) { return false; }
        if (!stillLatest) return false;

        AppPaths.SetCustomRoot(snap.VaultRoot, snap.VaultRoots);
        _sessionVaultRoot = snap.VaultRoot;
        ApplyIndexSnapshot(snap.Items);
        if (!snap.LockFailed)
        {
            _locks = new List<LockEntry>(snap.Locks); // 读失败保留上次成功锁清单，不显示为全部最新
            // S1：磁盘快照不含尚未并入台账的命令行待处理锁——若队列里有新登记，立即并入，绝不让刷新覆盖它们
            if (File.Exists(LockLedger.PendingPath) || File.Exists(LockLedger.BatchPath))
            {
                try { DrainPendingLocks(); }
                catch (Exception ex) { Audit.Log("lock", "refresh-drain-fail|" + ex.GetType().Name); }
            }
        }

        // S2：完整、可信、最新的磁盘索引已成功应用 → 统一复位所有相关索引故障标志
        IndexMissing = false;
        IndexDamaged = false;
        IndexUnreadable = false;
        _forceIndexRewrite = false;
        if (snap.IndexGeneration >= 0)
            _appliedIndexGeneration = Math.Max(_appliedIndexGeneration, snap.IndexGeneration);
        return true;
    }

    /// <summary>刷新按钮（同步路径）：在索引锁内重新读盘，能看到其他进程刚提交的记录。</summary>
    public bool RefreshFromDisk()
    {
        EnsureCurrentConfig();
        // S2：刷新是只读修复入口——即使当前会话因暂时占用/损坏处于不可用状态，也要允许重新读盘并复位故障标志
        // UI 线程上同步执行：锁等待上限压到 3 秒，宁可提示"稍后重试"也别假死十几秒
        Store.WithIndexLock(TimeSpan.FromSeconds(3), () =>
        {
            if (!File.Exists(AppPaths.IndexFile) && !File.Exists(AppPaths.IndexBackup))
            {
                IndexMissing = true;
                throw new InvalidOperationException(
                    "索引文件已被删除。请使用「工具 → 从容器重建索引」恢复列表。");
            }

            var state = Store.LoadIndexState(EncKey, MacKey, out _);
            if (state.Wal.Corrupt)
                throw new InvalidDataException("索引增量日志存在中段损坏（" + state.Wal.CorruptReason + "），已暂停刷新。");
            var merged = MergeWithDisk(state.Items);
            Items.Clear();
            Items.AddRange(merged);
            // S2：刚从磁盘完整读出的最新索引已成功应用，统一复位故障标志并记录已应用代际
            IndexMissing = false;
            IndexDamaged = false;
            IndexUnreadable = false;
            _forceIndexRewrite = false;
            long gen = Math.Max(state.BaseGeneration, state.Wal.LastGeneration);
            if (gen >= 0) _appliedIndexGeneration = Math.Max(_appliedIndexGeneration, gen);
        });
        return true;
    }

}
