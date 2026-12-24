namespace FolderVault;

/// <summary>
/// A-06（第一步）：UI 与命令行只依赖这个接口，不直接依赖 <see cref="VaultService"/> 的实现细节。
/// </summary>
/// <remarks>
/// 契约分三层：
/// <para>1. <b>只读状态面</b>——已解锁实例的索引/配置/台账/锁状态，供界面渲染，不改变任何数据。</para>
/// <para>2. <b>操作面</b>——隐藏、恢复、打开、删除、改密、重建、体检等全部耗时操作，
///    统一带 <see cref="IProgress{T}"/> 与 <see cref="CancellationToken"/>，取消点在流式读写循环内。</para>
/// <para>3. <b>静态入口不在接口里</b>——创建（<c>Create</c>）、解锁（<c>TryUnlock</c>）、
///    能否初始化（<c>CanInitialize</c>）、目录加固（<c>HardenVaultDirectories</c>）、
///    临时目录清理（<c>CleanupLeftovers</c>）、用默认程序打开（<c>Launch</c>）等
///    "还没有实例"或"与实例无关"的入口仍留在 <see cref="VaultService"/> 上。
///    需要替换实现时（例如未来的后台服务或测试替身），这些静态入口应通过一个工厂接口注入。</para>
/// 说明：数据密钥（<c>EncKey</c>/<c>MacKey</c>）刻意<b>不</b>出现在接口上，UI 没有任何理由接触密钥材料。
/// </remarks>
internal interface IVaultService
{
    // ---------- 只读状态：索引 ----------

    /// <summary>当前保险箱清单（已解锁条目）。只读视图，修改必须走服务方法。</summary>
    IReadOnlyList<VaultItem> Items { get; }

    /// <summary>索引损坏且无法用备份修复。</summary>
    bool IndexDamaged { get; }

    /// <summary>索引文件暂时读不到（可能被占用/权限问题），不等于损坏。</summary>
    bool IndexUnreadable { get; }

    /// <summary>本次解锁从备份恢复了索引。</summary>
    bool IndexRestoredFromBackup { get; }

    /// <summary>索引文件缺失（需要用「从容器重建索引」）。</summary>
    bool IndexMissing { get; }

    /// <summary>索引修复失败。</summary>
    bool IndexRepairFailed { get; }

    /// <summary>从备份恢复索引时剔除的"容器已不存在"条目数。</summary>
    int IndexReconciled { get; }

    // ---------- 只读状态：配置 / 台账 / 锁 ----------

    /// <summary>本次解锁的配置来自备份副本。</summary>
    bool ConfigRestoredFromBackup { get; }

    /// <summary>是否设置了密保问题。</summary>
    bool SecurityQuestionsConfigured { get; }

    /// <summary>轮换清单清理失败（旧密码可能仍能从残留清单恢复新密钥）。</summary>
    bool RotationManifestCleanupFailed { get; }

    /// <summary>本次解锁的 KDF 参数升级失败，下次解锁会自动重试。</summary>
    bool KdfUpgradeFailed { get; }

    /// <summary>加密的 .fvlock 台账无法解开（此时不能当成"没有登记"）。</summary>
    bool LedgerDamaged { get; }

    /// <summary>本次解锁把旧版明文台账迁移成了加密台账。</summary>
    bool LedgerMigrated { get; }

    /// <summary>台账条数；-1 表示台账不可读。不暴露路径。</summary>
    int LedgerCount { get; }

    /// <summary>配置代际标识（短哈希），用于日志与诊断。</summary>
    string ConfigId { get; }

    /// <summary>防误删锁台账（只读视图）。</summary>
    IReadOnlyList<LockEntry> LockedPaths { get; }

    // ---------- 台账（.fvlock 登记表） ----------

    /// <summary>台账快照（含路径）；只给本机 UI / 健康检查用，不进日志。</summary>
    List<ProtectedEntry> LedgerSnapshot();

    /// <summary>按 ID 移除台账条目，返回移除条数。</summary>
    int RemoveLedgerEntries(string id);

    /// <summary>列出会阻止改密的原因（缺失容器、离线卷、日志残留）。</summary>
    List<string> GetPasswordChangeBlockers();

    /// <summary>清理失效登记的预览（只读，不改任何数据）。</summary>
    DiscardPlan PreviewDiscard();

    /// <summary>清理失效登记；<paramref name="includeOffline"/> 为 false 时保留离线卷上的记录。</summary>
    void DiscardUnavailable(bool includeOffline, out int records, out int protectedEntries, out int volumes);

    /// <summary>撤销上次清理，返回恢复与跳过的条数。</summary>
    (int Restored, int Skipped) UndoLastDiscard();

    /// <summary>隔离无法自动处理的恢复日志（解除改密阻塞）。</summary>
    void QuarantineRemainingJournals(out int quarantined, out int skippedLive);

    /// <summary>扫描目录并登记其中的 .fvlock。</summary>
    (int Found, int Added, int Corrupt) ScanProtectedContainers(string root,
        IProgress<string>? progress = null, CancellationToken ct = default);

    /// <summary>修改条目备注（写索引）。</summary>
    void SetNote(VaultItem item, string? note);

    /// <summary>按磁盘现状刷新清单（容器丢失/恢复都会反映），返回是否有变化。</summary>
    bool RefreshFromDisk();
    /// <summary>Q11：后台只读捕获完整刷新快照（不修改任何共享/会话状态）。</summary>
    VaultService.VaultRefreshSnapshot CaptureRefreshSnapshot();
    /// <summary>Q11：UI 线程核对代际与本地版本后一次应用快照；失败时不改动现有数据。</summary>
    bool ApplyRefreshSnapshot(VaultService.VaultRefreshSnapshot snapshot);
    /// <summary>在后台线程读取一份独立的磁盘索引快照（不修改本服务 Items，避免 UI 枚举竞态）。</summary>
    List<VaultItem> ReadIndexSnapshotFromDisk();
    /// <summary>在 UI 线程一次性应用后台读回的快照（按 ID 原地复用对象引用）。</summary>
    void ApplyIndexSnapshot(IReadOnlyList<VaultItem> snapshot);

    // ---------- 加密 / 恢复 / 删除 ----------

    /// <summary>隐藏到保险箱（原位置不再有它）。</summary>
    HideResult Hide(string path, IProgress<ProgressInfo>? progress = null, CancellationToken ct = default);

    /// <summary>原地加密，生成同名 .fvlock。</summary>
    HideResult ProtectInPlace(string path, IProgress<ProgressInfo>? progress = null, CancellationToken ct = default);

    /// <summary>恢复原位（绝不覆盖同名项目，必要时自动改名）。</summary>
    RestoreResult Restore(VaultItem item, IProgress<ProgressInfo>? progress = null, CancellationToken ct = default);

    /// <summary>彻底删除容器（回收站语义）。</summary>
    void DeleteForever(VaultItem item);

    /// <summary>移除"容器已不存在"的失效记录。</summary>
    void PurgeMissing(VaultItem item);

    /// <summary>批量恢复，逐项串行执行，共享取消。</summary>
    BatchSummary RestoreMany(IReadOnlyList<VaultItem> items, IProgress<string>? status = null,
        CancellationToken ct = default);

    /// <summary>批量删除，逐项串行执行，共享取消。</summary>
    BatchSummary DeleteMany(IReadOnlyList<VaultItem> items, IProgress<string>? status = null,
        CancellationToken ct = default);

    // ---------- 打开（解密到临时目录后用默认程序） ----------

    /// <summary>打开条目，返回落地路径。</summary>
    string Open(VaultItem item, out bool isDirectory, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default);

    /// <summary>直接打开一个 .fvlock（不要求已在索引里）。</summary>
    string OpenProtectedContainer(string containerPath, out bool isDirectory, CancellationToken ct = default);

    /// <summary>把 .fvlock 恢复成普通文件。</summary>
    RestoreResult RestoreProtectedContainer(string containerPath, CancellationToken ct = default);

    // ---------- 密钥生命周期 ----------

    /// <summary>修改主密码（可续做轮换；不可解密的容器必须显式放弃）。</summary>
    List<string> ChangePassword(string newPassword, IProgress<string>? progress = null,
        IEnumerable<string>? abandoned = null, CancellationToken ct = default);

    /// <summary>改密预检：哪些容器可轮换、哪些解不开。</summary>
    RotationPreflight PreflightRotation(CancellationToken ct = default);

    /// <summary>设置/更新密保问题。</summary>
    void ConfigureSecurityQuestions(IReadOnlyList<int> questionIds, IReadOnlyList<string> answers);

    /// <summary>生成并保存恢复密钥（与密保共用同一个恢复秘密）。</summary>
    void ApplyRecoveryKey(string code);

    /// <summary>丢弃密钥材料，实例永久失效。</summary>
    void Forget();

    // ---------- 崩溃恢复 / 重建 / 体检 ----------

    /// <summary>启动时的恢复收尾。</summary>
    RecoveryReport RecoverAll();

    /// <summary>列出未完成的恢复日志（卸载向导用），不交出密钥材料。</summary>
    (List<RecoveryRecord> Records, List<string> Corrupt) InspectJournals();

    /// <summary>清理待删除的暂存文件。</summary>
    void SweepPending(out int failed);

    /// <summary>从容器重建索引。</summary>
    RebuildResult RebuildFromContainers(IProgress<string>? progress = null, CancellationToken ct = default);

    // ---------- A-11：数据位置 ----------

    /// <summary>当前容器存放位置摘要（默认逐卷布局或自定义根目录）。</summary>
    VaultRootStatus CurrentRootStatus();

    /// <summary>更换数据位置前的预览：合法性、要搬多少、目标盘空间。</summary>
    MovePreview PreviewMove(string newRoot);

    /// <summary>把容器搬到新根目录（复制 → 校验 → 改索引 → 删旧）。</summary>
    MoveResult MoveVaultRoot(string newRoot, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default);

    /// <summary>校验单个条目的容器完整性（HMAC + 元数据绑定）。</summary>
    (bool Ok, string Error) VerifyItemIntegrity(VaultItem item);

    /// <summary>三方对账：配置 / 索引 / 容器 / 台账 / 卷 / 临时目录 / 锁。</summary>
    HealthReport RunHealthCheck(bool fullHmac, IProgress<string>? progress = null, CancellationToken ct = default);

    // ---------- 防误删锁 ----------

    /// <summary>重新读取锁台账并并入命令行产生的待处理锁。</summary>
    void RefreshLockLedger();
    /// <summary>Q20：卸载向导统一未收尾操作检查（未完成搬迁、改密收尾等）。</summary>
    PendingOpsInfo InspectPendingOperations();

    /// <summary>把 locks.pending 里的锁并入台账。</summary>
    void DrainPendingLocks();

    /// <summary>登记一把新锁（容器/命令行走完后由服务写入台账）。</summary>
    void RegisterLock(string path, bool isDirectory, int originalAttributes);

    /// <summary>从台账移除一条锁记录（不改文件属性）。</summary>
    void UnregisterLock(string path);

    /// <summary>解除一把锁并还原原属性。</summary>
    bool UnlockEntry(LockEntry entry);

    /// <summary>解除全部锁，返回成功数。</summary>
    int UnlockAllLocked(out int failed, IProgress<string>? progress = null, CancellationToken ct = default);
}
