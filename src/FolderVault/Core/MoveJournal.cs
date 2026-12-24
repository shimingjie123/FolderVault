using System.Text.Json;

namespace FolderVault;

/// <summary>单个待搬容器（A-11）。意图字段先于文件操作落盘，恢复时不信任内存布尔值。</summary>
internal sealed class MoveEntry
{
    public string Id { get; set; } = "";
    public string OriginalPath { get; set; } = "";
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public long Size { get; set; }
    public bool Orphan { get; set; }

    /// <summary>兼容旧计划：已完成搬运。新逻辑以实际文件身份与落盘索引为准。</summary>
    public bool Done { get; set; }
    /// <summary>兼容旧计划：已执行同卷改名。崩溃可能发生在改名后、该标志写盘前。</summary>
    public bool Renamed { get; set; }

    /// <summary>rename / copy（计划 Version≥2 时在意图阶段写入）。</summary>
    public string Operation { get; set; } = "";
    /// <summary>pending / intent / ready。intent 落盘后才允许触碰源文件。</summary>
    public string State { get; set; } = "pending";
    /// <summary>本次跨卷复制的独占暂存路径（与 To 同目录，发布前 To 不会出现半成品）。</summary>
    public string Staging { get; set; } = "";
    /// <summary>计划落盘时确认 To 尚不存在：只有为 true 才证明 To 若出现必非用户原有文件。</summary>
    public bool TargetAbsentAtPlan { get; set; }
    /// <summary>源容器密文的 SHA-256（hex），用于核对 To/From 是否为本批那份精确字节。</summary>
    public string CipherSha256 { get; set; } = "";
}

internal sealed class MovePlan
{
    /// <summary>1=旧格式（无批次所有权信息）；2=带 BatchId、意图与目标预先不存在证明。</summary>
    public int Version { get; set; } = 2;
    public string Phase { get; set; } = MoveJournal.PhasePlanned;
    public string OldRoot { get; set; } = "";
    public string NewRoot { get; set; } = "";
    public string NewRootSerial { get; set; } = "";
    public string BatchId { get; set; } = "";
    public List<MoveEntry> Items { get; set; } = new();
    public int OwnerPid { get; set; }
    public long OwnerStartTicks { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// T3：搬迁计划读取的四态结果。只有确定“不存在”才等于“没有搬迁计划”；
/// 被占用/无权限属 Unreadable，内容不完整或校验失败属 Corrupt，后两者都必须按“待核对/不可清理”处理。
/// </summary>
internal enum MoveJournalState
{
    Missing,
    Valid,
    Unreadable,
    Corrupt
}

internal sealed class MoveJournalInspection
{
    public MoveJournalState State { get; init; }
    public MovePlan? Plan { get; init; }
    public string Error { get; init; } = "";
    public bool NeedsAttention => State is MoveJournalState.Unreadable or MoveJournalState.Corrupt;
}

internal static class MoveJournal
{
    public const string PhasePlanned = "planned";
    public const string PhaseCopying = "copying";
    public const string PhaseCopied = "copied"; // 文件已就绪但索引尚未提交（历史名保留）
    public const string PhaseReindexed = "reindexed";
    public const string PhaseConfigCommitted = "config-committed";
    public const string PhaseDeletePending = "delete-pending";
    public const string PhaseConflict = "conflict";

    private static readonly string[] Phases =
    {
        PhasePlanned, PhaseCopying, PhaseCopied, PhaseReindexed, PhaseConfigCommitted,
        PhaseDeletePending, PhaseConflict
    };

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };

    public static string FilePath => Path.Combine(AppPaths.JournalDir, "move.plan");
    /// <summary>F01：逐项意图/完成的追加式加密事件帧（静态全表只在阶段边界写 move.plan）。</summary>
    public static string EventsPath => Path.Combine(AppPaths.JournalDir, "move.events");

    private static readonly byte[] EventMagic = { (byte)'F', (byte)'M', (byte)'V', (byte)'1' };
    private const int EventHeaderSize = 8;

    public static long JournalBytesWrittenForTest;
    public static long JournalFlushesForTest;

    public static void ResetIoCounters()
    {
        JournalBytesWrittenForTest = 0;
        JournalFlushesForTest = 0;
    }

    internal sealed class MoveEventRecord
    {
        /// <summary>Q17：事件所属迁移批次；空值只可能是 2.16.1 之前的旧事件。</summary>
        public string BatchId { get; set; } = "";
        public int Index { get; set; }
        public string State { get; set; } = "";
        public string CipherSha256 { get; set; } = "";
    }

    /// <summary>追加一条小型加密事件（写透 + Flush(true)），绝不重写整份计划表。</summary>
    public static void AppendEvent(int index, string state, string cipherSha256, byte[] encKey, byte[] macKey,
        string batchId = "")
    {
        AppPaths.EnsureRoot();
        Directory.CreateDirectory(AppPaths.JournalDir);
        var ev = new MoveEventRecord { BatchId = batchId ?? "", Index = index, State = state, CipherSha256 = cipherSha256 };
        byte[] payload = Crypto.EncryptBytes(JsonSerializer.SerializeToUtf8Bytes(ev, Opts), encKey, macKey);
        byte[] frame = new byte[EventHeaderSize + payload.Length];
        EventMagic.CopyTo(frame, 0);
        BitConverter.GetBytes(payload.Length).CopyTo(frame, 4);
        payload.CopyTo(frame, EventHeaderSize);

        using (var fs = new FileStream(EventsPath, FileMode.Append, FileAccess.Write, FileShare.None,
                   4096, FileOptions.WriteThrough))
        {
            fs.Write(frame, 0, frame.Length);
            fs.Flush(true);
        }
        JournalBytesWrittenForTest += frame.Length;
        JournalFlushesForTest++;
    }

    /// <summary>
    /// 读取不可变基线计划并叠加完整事件帧；尾部残缺帧只丢未写完的那条（恢复端再核对真实文件身份兜底）。
    /// 事件文件存在但读取失败时抛异常，绝不把残缺计划当成完整清单。
    /// </summary>
    public static MovePlan? LoadEffective(byte[] encKey, byte[] macKey)
    {
        var plan = Load(encKey, macKey);
        if (plan == null) return null;
        if (!File.Exists(EventsPath)) return plan;

        byte[] all = Store.ReadAllBytesWithRetry(EventsPath); // 读取异常直接抛出给调用方保留现场
        int pos = 0;
        int applied = 0, foreign = 0;
        // Q17：2.16.1 之前的旧事件没有批次字段，且同一个 move.events 可能因旧批清理失败而残留。
        // 新版计划只接受 BatchId 完全一致的事件；旧格式计划（Version=1 且无 BatchId）只接受无批次事件。
        bool requireBatch = plan.Version >= 2 && plan.BatchId.Length > 0;
        while (pos < all.Length)
        {
            int remaining = all.Length - pos;
            if (remaining < EventHeaderSize) break; // 半条帧头残尾
            var span = all.AsSpan(pos);
            if (!span[..4].SequenceEqual(EventMagic)) break; // 追加式尾部残字节，后续不再解读
            int length = BitConverter.ToInt32(span.Slice(4, 4));
            if (length <= 0 || length > 65536 || pos + EventHeaderSize + (long)length > all.Length)
                break; // 半条正文或非法长度残尾

            MoveEventRecord? ev;
            try
            {
                byte[] plain = Crypto.DecryptBytes(span.Slice(EventHeaderSize, length).ToArray(), encKey, macKey);
                ev = JsonSerializer.Deserialize<MoveEventRecord>(plain, Opts);
            }
            catch (Exception) { break; } // 该帧未写完整/认证失败，停止回放
            if (ev == null) break;
            if (requireBatch)
            {
                if (!string.Equals(ev.BatchId ?? "", plan.BatchId, StringComparison.Ordinal))
                {
                    foreign++;
                    pos += EventHeaderSize + length;
                    continue; // 其他批次（含旧版无批次）事件：跳过，绝不赋给本批条目
                }
            }
            else if (!string.IsNullOrEmpty(ev.BatchId))
            {
                foreign++;
                pos += EventHeaderSize + length;
                continue; // 旧格式计划不能套用新格式批次事件
            }
            if (ev.Index < 0 || ev.Index >= plan.Items.Count) break;

            var entry = plan.Items[ev.Index];
            if (ev.State == "intent")
            {
                if (entry.State != "ready") entry.State = "intent"; // 单调：不回退已 ready 的项
                if (ev.CipherSha256.Length > 0) entry.CipherSha256 = ev.CipherSha256;
            }
            else if (ev.State == "ready")
            {
                entry.State = "ready";
                entry.Done = true;
                entry.Renamed = string.Equals(entry.Operation, "rename", StringComparison.Ordinal);
                if (ev.CipherSha256.Length > 0) entry.CipherSha256 = ev.CipherSha256;
            }
            pos += EventHeaderSize + length;
            applied++;
        }
        if (pos < all.Length) Audit.Log("move", "event-tail-skipped-at=" + pos);
        if (foreign > 0) Audit.Log("move", "event-foreign-batch-skipped=" + foreign);
        return plan;
    }

    public static bool Exists
    {
        get
        {
            try { return File.Exists(FilePath); }
            catch (Exception) { return false; }
        }
    }

    public static void Save(MovePlan plan, byte[] encKey, byte[] macKey)
    {
        if (!IsValid(plan, out string error))
            throw new InvalidOperationException("迁移日志字段非法：" + error);
        plan.OwnerPid = Environment.ProcessId;
        plan.OwnerStartTicks = Store.CurrentProcessStartTicks();
        plan.UpdatedAt = DateTime.Now;

        AppPaths.EnsureRoot();
        Directory.CreateDirectory(AppPaths.JournalDir);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(plan, Opts);
        byte[] sealedBytes = Crypto.EncryptBytes(json, encKey, macKey);
        Store.WriteAtomic(FilePath, sealedBytes);
        JournalBytesWrittenForTest += sealedBytes.Length;
        JournalFlushesForTest++;
    }

    public static MovePlan? Load(byte[] encKey, byte[] macKey)
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            byte[] raw = Crypto.DecryptBytes(Store.ReadAllBytesWithRetry(FilePath), encKey, macKey);
            var plan = JsonSerializer.Deserialize<MovePlan>(raw, Opts);
            if (plan == null) return null;
            if (!IsValid(plan, out _)) return null;
            return plan;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// T3：按四态读取搬迁计划（缺失 / 有效 / 不可读取 / 损坏），绝不把后两者当成“没有计划”。
    /// 只做读取与校验，不修改、不删除任何文件。
    /// </summary>
    public static MoveJournalInspection Inspect(byte[] encKey, byte[] macKey)
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                // 确定缺失：计划文件确实不存在
                return new MoveJournalInspection { State = MoveJournalState.Missing };
            }
        }
        catch (Exception ex)
        {
            return new MoveJournalInspection { State = MoveJournalState.Unreadable, Error = ex.Message };
        }

        byte[] raw;
        try
        {
            raw = Store.ReadAllBytesWithRetry(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new MoveJournalInspection { State = MoveJournalState.Unreadable, Error = "文件被占用或无权限读取：" + ex.Message };
        }
        catch (Exception ex)
        {
            return new MoveJournalInspection { State = MoveJournalState.Unreadable, Error = "读取失败：" + ex.Message };
        }

        MovePlan? plan;
        try
        {
            byte[] plain = Crypto.DecryptBytes(raw, encKey, macKey);
            plan = JsonSerializer.Deserialize<MovePlan>(plain, Opts);
        }
        catch (Exception ex)
        {
            return new MoveJournalInspection { State = MoveJournalState.Corrupt, Error = "内容不完整或校验失败：" + ex.Message };
        }
        if (plan == null)
            return new MoveJournalInspection { State = MoveJournalState.Corrupt, Error = "搬迁计划内容为空。" };
        if (!IsValid(plan, out string error))
            return new MoveJournalInspection { State = MoveJournalState.Corrupt, Error = "搬迁计划字段非法：" + error };

        // 叠加已完成的事件帧；事件文件读取失败同样不能当“没有计划”
        if (File.Exists(EventsPath))
        {
            try
            {
                var effective = LoadEffective(encKey, macKey);
                if (effective == null)
                    return new MoveJournalInspection { State = MoveJournalState.Corrupt, Error = "搬迁事件日志无法与应用的计划合并。" };
                plan = effective;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return new MoveJournalInspection { State = MoveJournalState.Unreadable, Error = "搬迁事件日志被占用或无权限读取：" + ex.Message };
            }
            catch (Exception ex)
            {
                return new MoveJournalInspection { State = MoveJournalState.Corrupt, Error = "搬迁事件日志不完整或校验失败：" + ex.Message };
            }
        }
        return new MoveJournalInspection { State = MoveJournalState.Valid, Plan = plan };
    }

    public static bool Clear()
    {
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
            if (File.Exists(EventsPath)) File.Delete(EventsPath);
            return !File.Exists(FilePath) && !File.Exists(EventsPath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool Quarantine()
    {
        try
        {
            if (!File.Exists(FilePath)) return true;
            string target = FilePath + ".quarantined-" +
                            DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
            File.Move(FilePath, target);
            if (File.Exists(EventsPath)) File.Move(EventsPath, target + ".events");
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool IsLive(MovePlan plan) =>
        plan.OwnerPid != Environment.ProcessId && Store.IsProcessAlive(plan.OwnerPid, plan.OwnerStartTicks);

    private static bool IsValid(MovePlan plan, out string error)
    {
        error = "";
        if (plan.Version != 1 && plan.Version != 2) { error = "版本不支持"; return false; }
        if (plan.Version == 2 && !Guid.TryParseExact(plan.BatchId, "N", out _))
        {
            error = "批次 ID 非法";
            return false;
        }
        if (!Phases.Contains(plan.Phase)) { error = "阶段未知"; return false; }
        bool toDefault = plan.NewRoot.Length == 0;
        if (!toDefault && !Path.IsPathFullyQualified(plan.NewRoot)) { error = "新根目录不是绝对路径"; return false; }
        if (plan.OldRoot.Length > 0 && !Path.IsPathFullyQualified(plan.OldRoot))
        {
            error = "旧根目录不是绝对路径";
            return false;
        }
        if (plan.Items.Count > 100_000) { error = "条目过多"; return false; }

        string newRoot = toDefault ? "" : Path.GetFullPath(plan.NewRoot);
        foreach (var e in plan.Items)
        {
            if (!Path.IsPathFullyQualified(e.From) || !Path.IsPathFullyQualified(e.To))
            {
                error = "容器路径不是绝对路径";
                return false;
            }
            if (!string.Equals(Path.GetFileName(e.From), Path.GetFileName(e.To), StringComparison.OrdinalIgnoreCase))
            {
                error = "搬移前后文件名不一致";
                return false;
            }
            if (!toDefault && !Path.GetFullPath(e.To).StartsWith(newRoot, StringComparison.OrdinalIgnoreCase))
            {
                error = "目标路径不在新根目录下";
                return false;
            }
            if (e.Staging.Length > 0 &&
                (!Path.IsPathFullyQualified(e.Staging) ||
                 !string.Equals(Path.GetDirectoryName(e.Staging), Path.GetDirectoryName(e.To),
                     StringComparison.OrdinalIgnoreCase) ||
                 !Path.GetFileName(e.Staging).StartsWith(".fvmove-", StringComparison.Ordinal)))
            {
                error = "暂存路径不合法";
                return false;
            }
            if (e.Orphan) continue;
            if (!Guid.TryParseExact(e.Id, "N", out _) ||
                !string.Equals(Path.GetFileName(e.From), e.Id + ".fv", StringComparison.OrdinalIgnoreCase))
            {
                error = "容器与记录 ID 不匹配";
                return false;
            }
        }
        return true;
    }
}
