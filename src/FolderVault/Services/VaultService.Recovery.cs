using System.Security.Cryptography;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：崩溃恢复与恢复日志收尾
    // ---------- 崩溃恢复 ----------

    /// <summary>
    /// A-06：把"读恢复日志"留在服务层。
    /// 卸载向导需要列出未完成的恢复记录，但 UI 没有理由接触数据密钥，所以只交出解析结果。
    /// </summary>
    /// <summary>Q20：统一检查未完成搬迁、未收尾改密等“不能进入数据清除阶段”的状态。</summary>
    public PendingOpsInfo InspectPendingOperations()
    {
        var info = new PendingOpsInfo();
        // T3：四态读取搬迁计划——只有“确定缺失”才算没有计划；不可读取/损坏都必须按待核对待处理
        try
        {
            var insp = MoveJournal.Inspect(EncKey, MacKey);
            if (insp.State == MoveJournalState.Valid && insp.Plan != null)
            {
                info.MovePending = true;
                info.MovePhase = insp.Plan.Phase;
                info.MoveItems = insp.Plan.Items.Count;
                info.Issues.Add("未完成的数据位置搬迁（阶段：" + insp.Plan.Phase + "，条目：" + insp.Plan.Items.Count +
                                "），请先重启程序让搬家收尾或按迁移日志人工核对");
            }
            else if (insp.State == MoveJournalState.Unreadable)
            {
                info.MovePending = true;
                info.CheckFailed = true;
                info.Issues.Add("数据位置搬迁计划当前无法读取（被占用或无权限，状态未核实，不能视为无计划）：" + insp.Error);
            }
            else if (insp.State == MoveJournalState.Corrupt)
            {
                info.MovePending = true;
                info.CheckFailed = true;
                info.Issues.Add("数据位置搬迁计划文件存在但无法解析/校验（状态未核实，不能视为无计划）：" + insp.Error);
            }
        }
        catch (Exception ex)
        {
            info.CheckFailed = true;
            info.Issues.Add("搬迁计划检查失败（状态未核实）：" + ex.Message);
        }
        try
        {
            var rotation = RotationManifest.Load();
            if (rotation != null && !rotation.Completed)
            {
                info.RotationPending = true;
                info.Issues.Add("未完成的主密码修改收尾（rotate.json 仍在），请先用原主密码重启完成收尾");
            }
            else if (rotation != null && rotation.Completed)
            {
                info.RotationPending = true;
                info.Issues.Add("主密码修改已完成但轮换清单 rotate.json 尚未删除，请先手工确认并删除该文件再清理");
            }
        }
        catch (Exception ex)
        {
            info.CheckFailed = true;
            info.Issues.Add("改密事务状态文件检查失败（状态未核实）：" + ex.Message);
        }
        return info;
    }

    public (List<RecoveryRecord> Records, List<string> Corrupt) InspectJournals() =>
        (Journal.LoadAll(EncKey, MacKey, out var corrupt), corrupt);

    public RecoveryReport RecoverAll()
    {
        RecoveryReport? report = null;
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            report = RecoverAllCore();
        });
        return report!;
    }

    private RecoveryReport RecoverAllCore()
    {
        var report = new RecoveryReport();
        var records = Journal.LoadAll(EncKey, MacKey, out var corrupt);
        report.Corrupt.AddRange(corrupt);
        foreach (var c in corrupt)
            Audit.Log("recover", "corrupt-journal|" + c);

        var legacy = Journal.LoadLegacy();
        if (legacy != null)
        {
            try
            {
                // 先迁移到加密的独立日志，再删除明文旧日志；迁移失败则保留旧日志并报告
                Journal.Save(legacy, EncKey, MacKey);
                Journal.DeleteLegacy();
                records.Add(legacy);
            }
            catch (Exception)
            {
                report.AddConflict("检测到旧格式恢复日志，但无法迁移为加密日志，已原样保留：" +
                                   Path.Combine(AppPaths.Root, "journal.json"));
                Audit.Log("recover", "legacy-journal-migrate-fail");
            }
        }
        else if (File.Exists(Path.Combine(AppPaths.Root, "journal.json")))
        {
            report.AddConflict("旧格式恢复日志存在但无法解析，已原样保留：" +
                               Path.Combine(AppPaths.Root, "journal.json"));
            Audit.Log("recover", "legacy-journal-corrupt");
        }

        foreach (var rec in records)
        {
            try
            {
                // 另一进程仍在执行的操作绝不碰
                if (rec.OwnerPid != Environment.ProcessId && Journal.IsOwnerAlive(rec))
                {
                    report.AddConflict("另一个 FolderVault 实例正在处理 " + rec.Name + "，已跳过。");
                    continue;
                }

                switch (rec.Kind)
                {
                    case Journal.KindHide:
                        RecoverHide(rec, report);
                        break;
                    case Journal.KindRestore:
                        RecoverRestore(rec, report);
                        break;
                    case Journal.KindDelete:
                        RecoverDelete(rec, report);
                        break;
                    default:
                        report.AddConflict("未知的恢复日志类型：" + rec.Kind);
                        break;
                }
            }
            catch (Exception ex)
            {
                report.AddConflict("恢复 " + rec.Name + " 时失败：" + ex.Message);
                Audit.Log("recover", "exception|" + rec.Kind + "|" + ex.GetType().Name);
            }
        }

        CleanupContainerParts();

        // A-11：上次更换数据位置没跑完（崩溃/断电）时在这里收尾
        ResumeMoveIfAny(report);

        // Q-09：本次运行里删不掉的日志也要上报，不能静默吞掉
        foreach (var (path, reason) in Journal.TakeClearFailures())
            report.AddUnclean(path + "（" + reason + "）");

        return report;
    }

    private void RecoverHide(RecoveryRecord rec, RecoveryReport report)
    {
        if (!BindHideRecord(rec, out string reason))
        {
            report.AddConflict("隐藏日志与容器/暂存路径不匹配，已保留现场：" + reason);
            Audit.Log("recover", "hide|bind-fail");
            return;
        }

        if (rec.Phase == "conflict")
        {
            report.AddConflict("上次隐藏在提交后检测到源项目继续变化，容器与暂存副本均已保留：" +
                               "原路径 " + rec.Original + "；暂存 " + rec.Pending);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|conflict-hold");
            return;
        }

        if (rec.Phase == "rollback-pending" && TryRecoverRollbackPending(rec, report))
            return;

        bool pendingExists = File.Exists(rec.Pending) || Directory.Exists(rec.Pending);
        byte[]? actualHash = null;
        ContainerMeta? meta = null;
        ContainerReadResult? read = null;

        if (File.Exists(rec.Container))
        {
            try
            {
                read = ContainerMeta.ReadWithHashes(rec.Container, EncKey, MacKey);
                actualHash = read.FullHash;
                meta = read.Meta;
            }
            catch (Exception)
            {
                actualHash = null;
            }
        }

        bool hashOk = actualHash != null;
        if (hashOk && !string.IsNullOrEmpty(rec.Sha256))
        {
            try
            {
                byte[] expected = Convert.FromBase64String(rec.Sha256);
                hashOk = expected.Length == 32 && CryptographicOperations.FixedTimeEquals(actualHash!, expected);
            }
            catch (FormatException) { hashOk = false; }
        }

        bool metaOk = meta != null &&
                      string.Equals(meta.Id, rec.Id, StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(Path.GetFullPath(meta.OriginalPath), Path.GetFullPath(rec.Original),
                          StringComparison.OrdinalIgnoreCase) &&
                      meta.IsDirectory == rec.IsDirectory;

        if (hashOk)
        {
            if (!metaOk)
            {
                // 容器本身能通过 HMAC，但元数据与日志不一致：可能是日志/容器错配，
                // 绝不能把它当成“容器损坏”去删除或回滚，必须保留现场。
                report.AddConflict("恢复日志与容器元数据不匹配，已保留容器和暂存项目：" + rec.Name);
                Audit.Log("recover", Audit.Mask(rec.Name) + "|meta-mismatch");
                return;
            }

            var item = Items.FirstOrDefault(x => string.Equals(x.Id, rec.Id, StringComparison.OrdinalIgnoreCase));
            if (item == null)
            {
                item = new VaultItem
                {
                    Id = rec.Id,
                    Name = rec.Name,
                    OriginalPath = rec.Original,
                    IsDirectory = rec.IsDirectory,
                    Size = rec.Size,
                    HiddenAt = rec.HiddenAt,
                    ContainerPath = rec.Container,
                    Sha256 = Convert.ToBase64String(actualHash!),
                    PayloadSha256 = read != null && read.PayloadHash.Length == 32
                        ? Convert.ToBase64String(read.PayloadHash)
                        : rec.PayloadSha256,
                    ManifestHash = meta?.ManifestHash ?? rec.ManifestHash,
                    Protected = rec.Protected,
                    PendingPath = pendingExists ? rec.Pending : ""
                };
                AddItem(item);
                Persist();
            }

            // 崩溃可能发生在“容器已落盘、台账还没写”之间；这里补登记。
            if (rec.Protected)
            {
                try { RegisterProtectedContainer(rec.Id, rec.Container); }
                catch (Exception ex) { Audit.Log("protected", "recover-register-fail|" + ex.GetType().Name); }
            }

            if (pendingExists)
            {
                if (TryDeletePath(rec.Pending, rec.IsDirectory))
                {
                    item.PendingPath = "";
                    TouchItem(item);
                    Persist();
                }
                else
                {
                    report.AddConflict("容器完好但暂存副本无法删除，已保留索引记录：" + rec.Pending);
                }
            }

            Journal.Clear(rec);
            report.RecoveredOne("已完成隐藏提交：" + rec.Name);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|commit");
            return;
        }

        // 容器不可用：还原原件，绝不覆盖已存在的同名项目
        if (pendingExists)
        {
            if (!IsVolumeReady(rec.Container))
            {
                report.AddConflict("容器所在磁盘当前不可用，已保留暂存副本与索引，请接回磁盘后再启动恢复：" + rec.Name);
                Audit.Log("recover", Audit.Mask(rec.Name) + "|rollback-volume-offline");
                return;
            }

            if (File.Exists(rec.Original) || Directory.Exists(rec.Original))
            {
                report.AddConflict("容器不可用，且原位置已有同名项目。暂存副本保留在：" + rec.Pending +
                                   "；原路径：" + rec.Original);
                Audit.Log("recover", Audit.Mask(rec.Name) + "|conflict");
                return;
            }

            try
            {
                MoveTo(rec.Pending, rec.Original, rec.IsDirectory);
                TryDeleteFile(rec.Container);
                DeleteContainerParts(rec.Container);
                DropStaleIndexRecord(rec);
                Journal.Clear(rec);
                report.RecoveredOne("已把未完成隐藏的原项目放回：" + rec.Name);
                Audit.Log("recover", Audit.Mask(rec.Name) + "|rollback");
            }
            catch (Exception ex)
            {
                report.AddConflict("无法把暂存项目放回原位置：" + rec.Pending + "（" + ex.Message + "）");
                Audit.Log("recover", Audit.Mask(rec.Name) + "|rollback-fail");
            }
            return;
        }

        // 容器缺失、暂存不存在、原项目已在原位：回滚其实已经完成，只剩索引孤儿记录。
        // 必须确认卷已就绪，否则"磁盘没接回"会被误判成容器丢失并删掉索引。
        if (!File.Exists(rec.Container) && IsVolumeReady(rec.Container) &&
            (File.Exists(rec.Original) || Directory.Exists(rec.Original)))
        {
            try
            {
                DropStaleIndexRecord(rec);
                DeleteContainerParts(rec.Container);
                Journal.Clear(rec);
                report.RecoveredOne("已清理失效索引记录（原项目已在原位）：" + rec.Name);
                Audit.Log("recover", Audit.Mask(rec.Name) + "|stale-index-cleared");
                return;
            }
            catch (Exception ex)
            {
                report.AddConflict("清理失效索引记录失败：" + rec.Name + "（" + ex.Message + "）");
                Audit.Log("recover", Audit.Mask(rec.Name) + "|stale-index-clear-fail");
                return;
            }
        }

        // 暂存不存在、容器也无效：没有可自动安全恢复的动作，必须报告
        report.AddConflict("容器已损坏且暂存项目不存在，无法自动恢复：" + rec.Name);
        Audit.Log("recover", Audit.Mask(rec.Name) + "|lost");
    }

    /// <summary>回滚失败后重启：原项目已回位时，删掉可能残留的容器与失效索引记录。</summary>
    private bool TryRecoverRollbackPending(RecoveryRecord rec, RecoveryReport report)
    {
        bool originalExists = File.Exists(rec.Original) || Directory.Exists(rec.Original);
        bool pendingExists = File.Exists(rec.Pending) || Directory.Exists(rec.Pending);

        if (!originalExists && pendingExists)
        {
            try
            {
                MoveTo(rec.Pending, rec.Original, rec.IsDirectory);
                pendingExists = false;
                originalExists = true;
            }
            catch (Exception ex)
            {
                report.AddConflict("无法把暂存项目放回原位置：" + rec.Pending + "（" + ex.Message + "）");
                Audit.Log("recover", Audit.Mask(rec.Name) + "|rollback-pending-move-fail");
                return true;
            }
        }

        // 原项目状态不明时交给通用逻辑判断，避免误删仅存的容器
        if (!originalExists) return false;

        // 卷离线时不能把"读不到容器"当成"容器已删除"
        if (!IsVolumeReady(rec.Container))
        {
            report.AddConflict("容器所在磁盘当前不可用，已保留索引与恢复日志，请接回磁盘后再启动：" + rec.Name);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|rollback-pending-volume-offline");
            return true;
        }

        TryDeleteFile(rec.Container);
        DeleteContainerParts(rec.Container);
        DropStaleIndexRecord(rec);

        if (pendingExists)
        {
            report.AddConflict("索引回滚已收尾，但原位置与暂存同时存在，请人工核对：" + rec.Pending);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|rollback-pending-leftover");
            return true;
        }

        Journal.Clear(rec);
        report.RecoveredOne("已完成隐藏失败回滚的索引收尾：" + rec.Name);
        Audit.Log("recover", Audit.Mask(rec.Name) + "|rollback-pending");
        return true;
    }

    /// <summary>撤掉磁盘索引中指向已删除容器的记录；没有记录时不写盘。</summary>
    private void DropStaleIndexRecord(RecoveryRecord rec)
    {
        var stale = Items.FirstOrDefault(x =>
            string.Equals(x.Id, rec.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.ContainerPath, rec.Container, StringComparison.OrdinalIgnoreCase));
        if (stale != null)
        {
            RemoveItem(stale);
            Persist();
        }
        if (rec.Protected) TryUnregisterProtected(rec.Id, rec.Container);
    }

    private static bool BindHideRecord(RecoveryRecord rec, out string reason)
    {
        reason = "";
        if (!Guid.TryParseExact(rec.Id, "N", out _)) { reason = "操作 ID 非法"; return false; }

        string expectedPendingName = "~fv~" + rec.Id + ".pending";
        if (!string.Equals(Path.GetFileName(rec.Pending), expectedPendingName, StringComparison.OrdinalIgnoreCase))
        {
            reason = "暂存文件名与 ID 不匹配";
            return false;
        }
        if (!string.Equals(Path.GetDirectoryName(rec.Pending), Path.GetDirectoryName(rec.Original),
                StringComparison.OrdinalIgnoreCase))
        {
            reason = "暂存路径与原路径不在同一目录";
            return false;
        }

        if (rec.Protected)
        {
            string expectedContainer = rec.Original + ".fvlock";
            if (!string.Equals(Path.GetFullPath(rec.Container), Path.GetFullPath(expectedContainer),
                    StringComparison.OrdinalIgnoreCase))
            {
                reason = "容器路径与 ID/磁盘不匹配";
                return false;
            }
        }
        else
        {
            // A-04：容器可能在新布局目录，也可能是 2.5.0 遗留的旧共用目录
            string? containerParent = Path.GetDirectoryName(Path.GetFullPath(rec.Container));
            bool inVaultDir = string.Equals(Path.GetFileName(rec.Container), rec.Id + ".fv",
                                  StringComparison.OrdinalIgnoreCase) &&
                              AppPaths.VaultDirsFor(rec.Original).Any(dir => string.Equals(
                                  containerParent, Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase));
            if (!inVaultDir)
            {
                reason = "容器路径与 ID/磁盘不匹配";
                return false;
            }
        }

        return true;
    }

    private void RecoverRestore(RecoveryRecord rec, RecoveryReport report)
    {
        if (!ValidateStoredContainer(rec, out string containerReason))
        {
            DeleteRestoreWork(rec.WorkDir);
            report.AddConflict("恢复日志的容器路径非法，已保留现场：" + containerReason);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|restore-bind-fail");
            return;
        }

        if (string.IsNullOrEmpty(rec.Target) || !Path.IsPathFullyQualified(rec.Target))
        {
            DeleteRestoreWork(rec.WorkDir);
            report.AddConflict("恢复日志缺少合法的目标路径，已保留现场：" + rec.Name);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|restore-target-invalid");
            return;
        }

        if (!string.IsNullOrEmpty(rec.WorkDir))
        {
            string? workParent = Path.GetDirectoryName(rec.WorkDir);
            string? targetParent = Path.GetDirectoryName(rec.Target);
            bool safeWork = string.Equals(workParent, targetParent, StringComparison.OrdinalIgnoreCase) &&
                            Path.GetFileName(rec.WorkDir).Contains(".fv_restore_", StringComparison.OrdinalIgnoreCase);
            if (!safeWork)
            {
                report.AddConflict("恢复日志的工作目录不在目标目录内，已拒绝删除：" + rec.WorkDir);
                Audit.Log("recover", Audit.Mask(rec.Name) + "|restore-work-invalid");
                return;
            }
        }

        bool targetExists = File.Exists(rec.Target) || Directory.Exists(rec.Target);

        if (rec.Phase == "unknown")
        {
            // Q-09：阶段标记没写成功，无法判断改名是否已发生。
            // 目标存在且内容吻合就按完成收尾；否则保留容器并明确告知，而不是报“冲突”了事。
            if (targetExists && TargetMatchesRecord(rec))
            {
                DeleteRestoreWork(rec.WorkDir);
                if (File.Exists(rec.Container)) TryDeleteFile(rec.Container);
                var known = Items.FirstOrDefault(x =>
                    string.Equals(x.Id, rec.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.ContainerPath, rec.Container, StringComparison.OrdinalIgnoreCase));
                if (known != null)
                {
                    RemoveItem(known);
                    Persist();
                }
                if (rec.Protected) TryUnregisterProtected(rec.Id, rec.Container);
                Journal.Clear(rec);
                report.RecoveredOne("阶段标记缺失，但目标已完整落地，按完成收尾：" + rec.Name);
                Audit.Log("recover", Audit.Mask(rec.Name) + "|unknown-phase-completed");
            }
            else
            {
                report.AddConflict("上次恢复的阶段标记没能写入（磁盘满/权限），无法自动判断是否完成。" +
                                   "容器与现有文件都已保留；目标：" + rec.Target +
                                   "。确认目标内容完整后，可手动删除 " + Journal.PathFor(rec));
                Audit.Log("recover", Audit.Mask(rec.Name) + "|unknown-phase");
            }
            return;
        }

        if (rec.Phase == "conflict")
        {
            DeleteRestoreWork(rec.WorkDir);
            report.AddConflict("上次恢复在收尾时发现目标内容与容器记录不一致，已保留容器与索引：" + rec.Target);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|restore-conflict-hold");
            return;
        }

        // 已写 moving 但目标还不存在：改名没有发生，安全取消即可。
        if (rec.Phase == "moving" && !targetExists)
        {
            DeleteRestoreWork(rec.WorkDir);
            Journal.Clear(rec);
            report.RecoveredOne("已取消未执行的恢复：" + rec.Name);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|restore-moving-cancel");
            return;
        }

        if (rec.Phase is "moving" or "moved" or "delete-pending")
        {
            if (!targetExists)
            {
                DeleteRestoreWork(rec.WorkDir);
                report.AddConflict("恢复日志显示明文已落地，但目标不存在：" + rec.Target);
                Audit.Log("recover", Audit.Mask(rec.Name) + "|restore-target-missing");
                return;
            }

            // 旧索引/旧日志可能没有 Payload/Manifest 哈希；容器还在时补读一次，
            // 避免只比大小而把同尺寸的替换文件当成“已恢复”。
            FillRecordHashesFromContainer(rec);

            // 目标可能已被用户移走/替换成无关项目：核对不上就保留容器，绝不按"已完成"收尾
            if (!TargetMatchesRecord(rec))
            {
                DeleteRestoreWork(rec.WorkDir);
                try
                {
                    rec.Phase = "conflict";
                    Journal.Save(rec, EncKey, MacKey);
                }
                catch (Exception) { }
                report.AddConflict("恢复目标内容与容器记录不一致（可能被移动或替换），已保留容器与索引：" + rec.Target);
                Audit.Log("recover", Audit.Mask(rec.Name) + "|restore-target-mismatch");
                return;
            }

            // 明文已在目标，工作目录里的 tar/临时副本不再需要；先删掉再动索引
            DeleteRestoreWork(rec.WorkDir);

            if (File.Exists(rec.Container))
            {
                if (!TryDeleteFile(rec.Container))
                {
                    report.AddConflict("明文已恢复，但容器仍无法删除：" + rec.Container);
                    return;
                }
            }

            // 只清理指向“这一份容器”的索引记录；直接恢复复制的 .fvlock 时，
            // 原 .fvlock 的索引记录（路径不同）必须保留。
            var item = Items.FirstOrDefault(x =>
                string.Equals(x.Id, rec.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.ContainerPath, rec.Container, StringComparison.OrdinalIgnoreCase));
            if (item != null)
            {
                RemoveItem(item);
                Persist();
            }

            if (rec.Protected) TryUnregisterProtected(rec.Id, rec.Container);
            Journal.Clear(rec);
            report.RecoveredOne("已完成恢复收尾：" + rec.Name);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|restore-commit");
            return;
        }

        // start 阶段：目标已出现说明可能已经完成移动，但无法与无关同名文件区分，保留现场
        if (targetExists)
        {
            DeleteRestoreWork(rec.WorkDir);
            report.AddConflict("恢复操作在提交前中断，目标位置已有项目，无法判断是否为本程序所写：" + rec.Target);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|restore-conflict");
            return;
        }

        DeleteRestoreWork(rec.WorkDir);
        Journal.Clear(rec);
        report.RecoveredOne("已清除未完成的恢复工作目录：" + rec.Name);
        Audit.Log("recover", Audit.Mask(rec.Name) + "|restore-rollback");
    }

    /// <summary>旧记录缺 Payload/Manifest 哈希时，从仍存在的容器补读。</summary>
    private void FillRecordHashesFromContainer(RecoveryRecord rec)
    {
        bool needsPayload = !rec.IsDirectory && string.IsNullOrEmpty(rec.PayloadSha256);
        bool needsManifest = rec.IsDirectory && string.IsNullOrEmpty(rec.ManifestHash);
        if ((!needsPayload && !needsManifest) || !File.Exists(rec.Container)) return;

        try
        {
            var read = ContainerMeta.ReadWithHashes(rec.Container, EncKey, MacKey);
            if (needsPayload && read.PayloadHash.Length == 32)
                rec.PayloadSha256 = Convert.ToBase64String(read.PayloadHash);
            if (needsManifest && read.Meta != null && !string.IsNullOrEmpty(read.Meta.ManifestHash))
                rec.ManifestHash = read.Meta.ManifestHash;
        }
        catch (Exception)
        {
            Audit.Log("recover", "hash-backfill-fail");
        }
    }

    /// <summary>
    /// 校验目标位置的内容是否确实是本程序恢复出来的：文件用大小 + 纯内容哈希，
    /// 目录用清单哈希/文件总大小。不一致时保留容器，避免把唯一副本当垃圾收尾。
    /// </summary>
    private static bool TargetMatchesRecord(RecoveryRecord rec)
    {
        if (rec.IsDirectory)
        {
            if (!Directory.Exists(rec.Target)) return false;
            if (!string.IsNullOrEmpty(rec.ManifestHash))
            {
                try
                {
                    string? actual = ComputeManifestHashFromDirectory(rec.Target);
                    if (actual != null)
                        return string.Equals(actual, rec.ManifestHash, StringComparison.Ordinal);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            long total = 0;
            int guard = 0;
            try
            {
                var stack = new Stack<string>();
                stack.Push(rec.Target);
                while (stack.Count > 0)
                {
                    string dir = stack.Pop();
                    foreach (var f in Directory.EnumerateFiles(dir))
                    {
                        if (++guard > 200_000) return false;
                        total += new FileInfo(f).Length;
                    }
                    foreach (var d in Directory.EnumerateDirectories(dir))
                        stack.Push(d);
                }
            }
            catch (Exception)
            {
                return false;
            }
            return total == rec.Size;
        }

        if (!File.Exists(rec.Target)) return false;
        var fi = new FileInfo(rec.Target);
        if (fi.Length != rec.Size) return false;

        // 新记录保存“纯内容哈希”；旧记录没有该字段时只核对大小，
        // 不能拿包含元数据帧的 rec.Sha256 去比纯文件，否则会永远误报冲突。
        if (string.IsNullOrEmpty(rec.PayloadSha256)) return true;

        try
        {
            byte[] expected = Convert.FromBase64String(rec.PayloadSha256);
            if (expected.Length != 32) return false;
            using var fs = File.OpenRead(rec.Target);
            byte[] actual = SHA256.HashData(fs);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? ComputeManifestHashFromDirectory(string root)
    {
        var entries = new Dictionary<string, EntryState>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<(string Full, string Rel)>();
        foreach (var e in Directory.EnumerateFileSystemEntries(root))
            stack.Push((e, Path.GetFileName(e)));

        int guard = 0;
        while (stack.Count > 0)
        {
            var (full, rel) = stack.Pop();
            if (++guard > 200_000) return null;

            var attrs = File.GetAttributes(full);
            bool d = (attrs & FileAttributes.Directory) != 0;
            if (d)
            {
                entries[rel] = new EntryState(true, 0, Directory.GetLastWriteTimeUtc(full));
                foreach (var child in Directory.EnumerateFileSystemEntries(full))
                    stack.Push((child, rel + "/" + Path.GetFileName(child)));
            }
            else
            {
                var fi = new FileInfo(full);
                entries[rel] = new EntryState(false, fi.Length, fi.LastWriteTimeUtc);
            }
        }
        return ComputeManifestHash(entries);
    }

    private static void DeleteRestoreWork(string work)
    {
        if (string.IsNullOrEmpty(work)) return;
        try
        {
            string name = Path.GetFileName(work);
            if (!name.Contains(".fv_restore_", StringComparison.OrdinalIgnoreCase)) return;
            if (Directory.Exists(work))
            {
                ClearReadOnly(work);
                Directory.Delete(work, true);
            }
        }
        catch (Exception) { }
    }

    private void RecoverDelete(RecoveryRecord rec, RecoveryReport report)
    {
        if (!ValidateStoredContainer(rec, out string containerReason))
        {
            report.AddConflict("删除日志的容器路径非法，已保留现场：" + containerReason);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|delete-bind-fail");
            return;
        }

        if (!File.Exists(rec.Container))
        {
            if (!IsVolumeReady(rec.Container))
            {
                report.AddConflict("容器所在磁盘当前不可用，已保留索引与删除日志，请接回磁盘后再启动：" + rec.Name);
                Audit.Log("recover", Audit.Mask(rec.Name) + "|delete-volume-offline");
                return;
            }

            var item = Items.FirstOrDefault(x =>
                string.Equals(x.Id, rec.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.ContainerPath, rec.Container, StringComparison.OrdinalIgnoreCase));
            if (item != null)
            {
                RemoveItem(item);
                Persist();
            }
            if (rec.Protected) TryUnregisterProtected(rec.Id, rec.Container);
            Journal.Clear(rec);
            report.RecoveredOne("已完成删除收尾：" + rec.Name);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|delete-commit");
            return;
        }

        if (rec.Phase == "recycled")
        {
            report.AddConflict("删除日志标记为已回收，但容器仍在原位置：" + rec.Container);
            Audit.Log("recover", Audit.Mask(rec.Name) + "|delete-conflict");
            return;
        }

        // 还没真正删除：保留索引，清掉未执行的日志
        Journal.Clear(rec);
        report.RecoveredOne("已取消未执行的彻底删除：" + rec.Name);
        Audit.Log("recover", Audit.Mask(rec.Name) + "|delete-cancel");
    }

    private static bool ValidateStoredContainer(RecoveryRecord rec, out string reason)
    {
        reason = "";
        if (!Path.IsPathFullyQualified(rec.Container))
        {
            reason = "容器路径不是完整路径";
            return false;
        }
        if (!rec.Protected &&
            !string.Equals(Path.GetFileName(rec.Container), rec.Id + ".fv", StringComparison.OrdinalIgnoreCase))
        {
            reason = "容器文件名与操作 ID 不匹配";
            return false;
        }
        // 恢复日志允许直接恢复被复制/改名后的 .fvlock；隐藏/删除日志仍严格绑定原路径。
        if (rec.Protected && rec.Kind != Journal.KindRestore &&
            !string.Equals(Path.GetFullPath(rec.Container), Path.GetFullPath(rec.Original + ".fvlock"),
                StringComparison.OrdinalIgnoreCase))
        {
            reason = "原位保护容器路径与原路径不匹配";
            return false;
        }
        if (rec.Protected && rec.Kind == Journal.KindRestore &&
            !rec.Container.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
        {
            reason = "恢复容器不是 .fvlock 文件";
            return false;
        }
        string? parent = Path.GetDirectoryName(Path.GetFullPath(rec.Container));
        if (!rec.Protected &&
            (parent == null ||
             (!AppPaths.IsVaultDirName(Path.GetFileName(parent)) && !IsTestVaultDir(parent))))
        {
            reason = "容器不在保险箱目录内";
            return false;
        }
        if (rec.Protected && rec.Kind != Journal.KindRestore &&
            (parent == null ||
             !string.Equals(parent, Path.GetDirectoryName(Path.GetFullPath(rec.Original)),
                 StringComparison.OrdinalIgnoreCase)))
        {
            reason = "原位保护容器不在原目录内";
            return false;
        }
        return true;
    }

    private static bool IsTestVaultDir(string dir)
    {
#if FOLDERVAULT_TESTHOOK
        string? testRoot = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
        if (!string.IsNullOrWhiteSpace(testRoot))
        {
            string full = Path.GetFullPath(dir);
            foreach (var expected in new[]
                     {
                         Path.Combine(testRoot!, "vault"),
                         Path.Combine(testRoot!, "vault", AppPaths.UserVaultDirName)
                     })
            {
                if (string.Equals(full, Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
#endif
        return false;
    }

    /// <summary>清理"已提交但没删干净"的历史暂存残留。</summary>
    public void SweepPending(out int failed)
    {
        int failCount = 0;
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            bool changed = false;
            foreach (var it in Items.ToList())
            {
                if (string.IsNullOrEmpty(it.PendingPath)) continue;

                try
                {
                    var journal = Journal.Load(it.Id, Journal.KindHide, EncKey, MacKey);
                    if (journal?.Phase == "conflict")
                    {
                        failCount++;
                        Audit.Log("sweep", "conflict-hold|" + it.Id[..8]);
                        continue;
                    }
                }
                catch (Exception)
                {
                    failCount++;
                    Audit.Log("sweep", "journal-unreadable|" + it.Id[..8]);
                    continue;
                }

                if (!File.Exists(it.ContainerPath))
                {
                    failCount++;
                    Audit.Log("sweep", "container-missing|" + it.Id[..8]);
                    continue;
                }

                try
                {
                    byte[] expected = ExpectedHash(it);
                    VerifyContainer(it.ContainerPath, expected, it.Id, it.OriginalPath, it.IsDirectory);
                }
                catch (Exception)
                {
                    failCount++;
                    Audit.Log("sweep", "container-invalid|" + it.Id[..8]);
                    continue;
                }

                if (TryDeletePath(it.PendingPath, it.IsDirectory))
                {
                    it.PendingPath = "";
                    TouchItem(it);
                    changed = true;
                }
                else
                {
                    failCount++;
                    Audit.Log("sweep", "pending-fail|" + it.Id[..8]);
                }
            }

            if (changed)
            {
                try { Persist(); }
                catch (Exception) { failCount++; }
            }
        });
        failed = failCount;
    }

}
