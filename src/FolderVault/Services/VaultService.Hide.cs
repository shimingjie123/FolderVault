using System.Security.Cryptography;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：隐藏 / 原地加密
    // ---------- 隐藏 ----------

    public HideResult Hide(string path, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default) =>
        HideInternal(path, false, progress, ct);

    /// <summary>在原位置加密为“原名.fvlock”，文件仍留在原目录，不进入 .fvaulthide。</summary>
    public HideResult ProtectInPlace(string path, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default) =>
        HideInternal(path, true, progress, ct);

    private HideResult HideInternal(string path, bool protectInPlace,
        IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        HideResult? result = null;
        try
        {
            Store.WithGlobalLock(() => result = HideCore(path, protectInPlace, progress, ct));
        }
        catch (Exception ex)
        {
            Audit.Log(protectInPlace ? "protect" : "hide",
                Path.GetFileName(path) + "|lock-fail|" + ex.GetType().Name);
            return new HideResult
            {
                Path = path, Ok = false, Cancelled = ex is OperationCanceledException,
                Message = ex is OperationCanceledException ? "已取消：未开始处理或已安全还原原位置。" : ErrorGuide.Short(ex)
            };
        }
        return result!;
    }

    private HideResult HideCore(string path, bool protectInPlace,
        IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        string op = protectInPlace ? "protect" : "hide";
        EnsureCurrentConfig();
        EnsureIndexUsable();

        string? full = null;
        string? pending = null;
        string? container = null;
        string? part = null;
        VaultItem? item = null;
        RecoveryRecord? rec = null;
        bool committed = false;
        bool containerInstalled = false;
        var sourceWarnings = new List<string>();

        try
        {
            full = Normalize(path);
            full = Validate(full);
            RememberVolume(full);

            bool isDir = Directory.Exists(full);
            SourceSnapshot source = CaptureSource(full, isDir, true, sourceWarnings, ct);
            long size = source.TotalSize;

            string id = Guid.NewGuid().ToString("N");
            string parent = Path.GetDirectoryName(full) ?? throw new IOException("无法识别上级目录。");

            if (protectInPlace)
            {
                if (full.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("不能对 .fvlock 文件再次加密。");
                container = full + ".fvlock";
                if (File.Exists(container) || Directory.Exists(container))
                    throw new InvalidOperationException(
                        "同目录下已经有 " + Path.GetFileName(container) + "。\n" +
                        "如果这个文件之前加密过：右键那个 .fvlock →「恢复原文件」即可取回，不需要重复加密；\n" +
                        "如果是另一个同名文件：请先改名或移走它再试。");
            }
            else
            {
                string vaultDir = AppPaths.VaultDirFor(full);
                Directory.CreateDirectory(vaultDir);
                Store.HideFolderAttributes(vaultDir);
                // Q-01：新建的保险箱目录必须立刻收紧，否则同机其他标准账户可读、可删容器
                if (!SecurityUtil.IsPrivateVaultAcl(vaultDir, true) && !SecurityUtil.SecureVaultDirectory(vaultDir))
                {
                    sourceWarnings.Add("未能把保险箱目录收紧为仅当前账户可访问：" + vaultDir +
                                       "。请检查是否有安全软件拦截；否则同机其他账户可能读到密文或删除容器。");
                }
                container = Path.Combine(vaultDir, id + ".fv");
            }

            part = Store.NewPartPath(container); // Q-08：文件名带属主，崩溃后可判活
            pending = Path.Combine(parent, "~fv~" + id + ".pending");

            // Q-13：容器与源同卷，源要等提交后才删除，所以需要额外一份空间；提前拒绝而不是写到最后才失败
            SpaceGuard.Ensure(container, SpaceGuard.RequiredForContainer(size), "加密并隐藏");

            // 崩溃锚点：先把"要做的动作"落盘，再开始任何破坏性操作
            rec = new RecoveryRecord
            {
                Kind = Journal.KindHide,
                Phase = "planned",
                Id = id,
                Original = full,
                Pending = pending,
                Container = container,
                Name = Path.GetFileName(full),
                IsDirectory = isDir,
                Size = size,
                Protected = protectInPlace,
                HiddenAt = DateTime.Now
            };
            Journal.Save(rec, EncKey, MacKey);

            // 同卷原子改名：这一步之前数据从未被删除，失败可直接放弃
            MoveTo(full, pending, isDir);
            rec.Phase = "staged";
            Journal.Save(rec, EncKey, MacKey);

            var meta = new ContainerMeta
            {
                Id = id,
                Name = rec.Name,
                OriginalPath = full,
                IsDirectory = isDir,
                Size = size,
                HiddenAt = rec.HiddenAt,
                OwnerKey = SecurityUtil.CurrentUserKey,
                SecurityRoot = source.Security.RootSddl,
                SecurityEntries = source.Security.Entries,
                Attributes = source.Attributes,
                CreationTimeUtc = source.CreationTimeUtc,
                LastWriteTimeUtc = source.RootLastWriteTimeUtc,
                LastAccessTimeUtc = source.LastAccessTimeUtc,
                ManifestHash = source.ManifestHash,
                EntryMeta = source.EntryMeta
            };

            (byte[] hash, byte[] payloadHash) = EncryptPathToContainer(pending, part, meta, isDir, progress, ct);
            VerifyContainer(part, hash, id, full, isDir, progress, ct);

#if FOLDERVAULT_TESTHOOK
            BeforeSourceVerify?.Invoke(pending);
#endif
            // 容器 HMAC 正确只证明容器内部一致；必须再确认源项目在打包期间没有变化
            VerifySourceUnchanged(source, pending, isDir, ct);

            // 校验通过后才把临时容器原子改名为正式容器
            Store.MoveFileWithRetry(part, container);
            part = null;
            containerInstalled = true;

            // 容器已校验通过，把哈希补进日志：此后若崩溃，恢复逻辑可以放心"完成提交"
            rec.Sha256 = Convert.ToBase64String(hash);
            rec.PayloadSha256 = payloadHash.Length == 32 ? Convert.ToBase64String(payloadHash) : "";
            rec.ManifestHash = source.ManifestHash;
            if (protectInPlace) RegisterProtectedContainer(id, container);
            rec.Phase = "encrypted";
            Journal.Save(rec, EncKey, MacKey);

            item = new VaultItem
            {
                Id = id,
                Name = rec.Name,
                OriginalPath = full,
                IsDirectory = isDir,
                Size = size,
                HiddenAt = rec.HiddenAt,
                ContainerPath = container,
                Sha256 = rec.Sha256,
                PayloadSha256 = rec.PayloadSha256,
                ManifestHash = rec.ManifestHash,
                Protected = protectInPlace,
                PendingPath = pending
            };

            AddItem(item);
            Persist(); // ① 索引先落盘；失败则回滚，原件还完整地躺在 pending

#if FOLDERVAULT_TESTHOOK
            AfterIndexCommit?.Invoke(pending);
#endif
            // ② 提交后、删除暂存前再复核一次；若源又变化，撤销索引并还原，绝不丢新数据
            try
            {
                VerifySourceUnchanged(source, pending, isDir, ct);
            }
            catch (Exception ex)
            {
                RemoveItem(item);
                bool rolledBack;
                try { Persist(); rolledBack = true; }
                catch (Exception) { rolledBack = false; }

                if (rolledBack)
                {
                    TryDeleteFile(container);
                    DeleteContainerParts(container);
                    if (protectInPlace) TryUnregisterProtected(rec.Id, rec.Container);
                    bool restored = true;
                    try
                    {
                        if (File.Exists(pending) || Directory.Exists(pending))
                            MoveTo(pending, full, isDir);
                    }
                    catch (Exception)
                    {
                        restored = false;
                    }
                    if (restored) Journal.Clear(rec);
                    Audit.Log(op, Audit.Mask(path) + "|post-commit-change|rollback");
                    string suffix = restored
                        ? (protectInPlace ? " 已撤销本次保护并还原原项目。" : " 已撤销本次隐藏并还原原项目。")
                        : " 索引已回滚，但暂存副本未能放回原位：" + pending;
                    return new HideResult
                    {
                        Path = full,
                        Ok = false,
                        Message = ex.Message + suffix,
                        Warnings = sourceWarnings
                    };
                }

                // 索引回滚失败：保留容器与暂存，写入冲突标记，等待人工处理
                try
                {
                    rec.Phase = "conflict";
                    Journal.Save(rec, EncKey, MacKey);
                }
                catch (Exception) { }
                Audit.Log(op, Audit.Mask(path) + "|post-commit-change|rollback-fail");
                return new HideResult
                {
                    Path = full,
                    Ok = false,
                    Message = ex.Message + "；索引回滚失败，容器与暂存副本均已保留，请勿手动删除。" +
                              "暂存路径：" + pending,
                    Warnings = sourceWarnings
                };
            }

            committed = true;

            // ② 索引已提交，才清理暂存。失败不致命：数据已在容器中，启动时按 PendingPath 重试
            try
            {
                rec.Phase = "indexed";
                Journal.Save(rec, EncKey, MacKey);
            }
            catch (Exception) { }

            if (TryDeletePath(pending, isDir))
            {
                item.PendingPath = "";
                TouchItem(item);
                try { Persist(); }
                catch (Exception) { /* 磁盘索引保留 PendingPath，下次启动会清掉不存在的暂存 */ }
                pending = null;
                Journal.Clear(rec);
            }
            else
            {
                Audit.Log(op, Audit.Mask(rec.Name) + "|pending-left|" + id[..8]);
            }

            Audit.Log(op, Audit.Mask(rec.Name) + "|ok|" + id[..8]);
            var warnings = new List<string>(sourceWarnings);
            if (pending != null) warnings.Add("暂存副本暂未清理，将在下次启动时重试：" + pending);
            return new HideResult
            {
                Path = full,
                Ok = true,
                Message = protectInPlace ? "已加密保护" : "已隐藏",
                Warnings = warnings
            };
        }
        catch (Exception ex)
        {
            if (committed)
            {
                // 索引与容器都已提交，数据安全；后续清理失败不能回滚成"丢数据"
                Audit.Log(op, Audit.Mask(path) + "|commit-warn|" + ex.GetType().Name);
                return new HideResult
                {
                    Path = full ?? path,
                    Ok = true,
                    Message = (protectInPlace ? "已加密保护" : "已隐藏") + "（收尾步骤有告警，数据已在容器中）",
                    Warnings = new List<string> { ex.Message }
                };
            }

            // 回滚：撤索引 → 删容器 → 把原件改回去。顺序不能颠倒，否则可能先丢原件
            bool indexRolledBack = true;
            if (item != null)
            {
                RemoveItem(item);
                try { Persist(); }
                catch (Exception)
                {
                    // 磁盘索引里可能仍留着指向即将删除容器的记录，日志必须保留给下次启动收尾
                    indexRolledBack = false;
                }
            }
            if (part != null) TryDeleteFile(part);
            if (container != null)
            {
                DeleteContainerParts(container);
                if (containerInstalled) TryDeleteFile(container);
            }

            // 索引已回滚且容器确实不在了，台账条目也应撤掉；容器残留时保留，供改密轮换发现。
            if (rec != null && rec.Protected && indexRolledBack &&
                (container == null || !File.Exists(container)))
                TryUnregisterProtected(rec.Id, rec.Container);

            string note = "";
            bool pendingStillThere = pending != null &&
                                     (File.Exists(pending) || Directory.Exists(pending));
            bool conflict = false;

            if (pendingStillThere && rec != null)
            {
                if (File.Exists(rec.Original) || Directory.Exists(rec.Original))
                {
                    conflict = true;
                    note = "；原位置在回滚前出现了同名项目，暂存副本保留在 " + pending + "，请手动处理";
                    Audit.Log(op, Audit.Mask(path) + "|rollback-conflict");
                }
                else
                {
                    try
                    {
                        MoveTo(pending!, rec.Original, rec.IsDirectory);
                        pendingStillThere = false;
                        pending = null;
                    }
                    catch (Exception mex)
                    {
                        note = "；原项目已暂存于 " + pending + "，重启程序会自动还原（" + mex.Message + "）";
                    }
                }
            }

            // 冲突现场必须显式标记，避免下次启动把仍含新写入的暂存副本当成垃圾清掉
            if (rec != null && conflict)
            {
                try
                {
                    rec.Phase = "conflict";
                    Journal.Save(rec, EncKey, MacKey);
                }
                catch (Exception) { }
                note += "；索引可能仍保留该记录，可在主界面用「移除失效记录」清理";
            }
            // 索引回滚失败时日志必须留下：下次启动据 rollback-pending 继续撤记录、清容器
            else if (rec != null && !indexRolledBack && !pendingStillThere)
            {
                try
                {
                    rec.Phase = "rollback-pending";
                    Journal.Save(rec, EncKey, MacKey);
                }
                catch (Exception) { }
                note += "；索引回滚未能落盘，已保留恢复日志，下次启动会自动继续收尾";
            }

            // 暂存已不存在且没有冲突 = 没有需要恢复的中途状态，日志可以安全清除
            if (rec != null && indexRolledBack && !pendingStillThere && !conflict) Journal.Clear(rec);

            Audit.Log(op, Audit.Mask(path) + (ex is OperationCanceledException ? "|canceled" : "|fail|" + ex.GetType().Name));
            return new HideResult
            {
                Path = path,
                Ok = false,
                Cancelled = ex is OperationCanceledException && !conflict && indexRolledBack,
                Message = (ex is OperationCanceledException && !conflict && indexRolledBack
                    ? "已取消：原位置已核对还原，临时副本已清理。"
                    : ErrorGuide.Short(ex)) + note,
                Warnings = sourceWarnings
            };
        }
    }

}
