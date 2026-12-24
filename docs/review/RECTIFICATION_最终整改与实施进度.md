# FolderVault 最终整改与实施进度 · e1e8d40 之后

- 日期：2026-12-24
- 基线：`e1e8d40`（tag `v2.16.1`）
- 依据：[REVIEW_e1e8d40_发布前终审](REVIEW_e1e8d40_发布前终审.md)、[PERF_e1e8d40_发布前复测](../perf/PERF_e1e8d40_发布前复测.md)
- 本轮版本：**2.16.2**（未发布变更单列于 CHANGELOG 2.16.2；2.16.1 历史不改写）
- 结论：所有编号项已修复并完成 Release 构建 / xUnit / VaultTests / UiSmoke / bench 复测；少数 UI 级验收以“代码 + 共享格式化/服务层永久回归 + 既有 UI 冒烟”覆盖，详见第 3 节“未验证/限制”。

## 1. 逐项状态（复现 → 根因 → 修改 → 验证）

| 编号 | 复现/根因 | 代码位置 | 修改 | 验证 | 状态 |
|---|---|---|---|---|---|
| V02 | 集成/UI/xUnit/bench 测试会枚举真实卷根、默认回退 `%LOCALAPPDATA%`/真实卷 | `Core/TestIsolation.cs`(新)、`Core/Store.cs`、`Services/EnvironmentCheck.cs`、`tests/Program.cs`、`tests/MainFormSmoke.cs`、`tests/UnitTests/TestIsolationBootstrap.cs`、`bench/Bench.cs`、4 个工程 | 测试构建强制显式批准根；未配置/越界立即抛异常，不提供生产默认回退；临时/数据/卷根均校验；UiSmoke 数据目录修正为 approve 根内 | `TestV02Isolation` 永久用例：批准集合、临时/数据根、越界根立即停止、空配置停止、合成卷集合；全轮访问观察器 0 越界 | 已修复 |
| C1 | 导入写失败回滚只恢复“备份里已有的”，原本不存在的主/备残留导入内容，且运行时 CustomRoot 仍指向导入位置 | `Services/ConfigImport.cs` | 写前记录主/备存在性与原始字节、CustomRoot 与历史根；回滚按原始状态恢复（原本不存在的删除并回读），`SetCustomRoot` 还原运行时根；区分“尚未写入”与“部分写入”；无法确认时保持“未能确认”+备份路径文案 | `TestC1C2ConfigImport`：both / main-only / backup-only / none 四组原始状态 + 下次新增落点仍在原位置；旧 Q15 断言保持 | 已修复 |
| C2 | 采样/验证后才出现另一实例更新或未完成改密/搬迁时，导入仍按旧验证结果提交 | 同上 | 采样前短全局锁记录基线（主/备 SHA 与存在性、rotate.json、move.plan）；提交锁内重核同一基线且无事务；`before-sampling` / `during-sampling` / `after-validation` 故障点 | `TestC1C2ConfigImport`：枚举中途、验证后 MoveVaultRoot 均拒绝且含“其他 FolderVault 实例更新”、配置保持新位置；rotate.json 存在时拒绝导入且配置不变 | 已修复 |
| C3 | 改密空箱中断后 rotate.json 被误删/续做不一致 | `Core/Rotation.cs`、`Services/VaultService.TempWorkspace.cs` | `RotationManifest.HasFixedContainerSet` 统一判断；空箱取消也保留 rotate.json；`RotateAllContainers` 尾复查取消；`RotationManifestSaved` 钩子 | `TestC3RotationResume`（空箱正常、空箱中断、额外容器阻止、重复恢复幂等、并发恢复、旧格式兼容）全通过 | 已修复 |
| S1 | 后台刷新与待处理锁队列交错，可能用旧锁表覆盖新登记 | `UI/MainForm.cs`、`Services/VaultService.Ledger.cs` | 后台先 `DrainPendingLocks()` 再捕获快照，失败保留队列；应用快照后锁表可读则再落盘；失败提示；`RefreshList(true)` 同步 | VaultTests 既有锁台账/刷新回归 + UiSmoke 全通过 | 已修复（UI 级新增自动化有限） |
| S2/S3 | 损坏/缺失索引标记成功写入后不复位；跨实例/旧代际快照覆盖新索引 | `Services/VaultService.Ledger.cs`、`Services/VaultService.cs`、`Core/Store.cs` | 快照携带 Owner、MutationSeq、IndexGeneration；应用前锁内复核代际与本地写入序号；Persist 写前递增序号并以磁盘为基线；成功写入统一复位标记；`ReadEffectiveIndexGeneration` | `TestS2IndexRecoveryFlags` 4 项永久回归 + Q11 跨实例快照用例 | 已修复 |
| T1 | 临时副本清理按旧指纹删除，期间被刷新/重登记的副本可能被删或旧值回写 | `Services/VaultService.TempWorkspace.cs` | 删除前在短索引锁内重读最新登记，核对记录版本/归属/保留意愿/轻量内容指纹（哈希仍在锁外）；复核+删除在锁内完成 | `TestT1CleanupRegistrationRace`（指纹期间刷新登记→跳过；下一轮清理成功）；Q19 旧断言按 T1 新语义更新并保留 | 已修复 |
| T2 | 卸载向导各阶段 `return` 而非取消异常，取消仍可能进入密码确认/数据删除；清理不传 ct | `UI/UninstallForm.cs`、`UI/BusyForm.cs`、`Services/VaultService.TempWorkspace.cs` | 阶段前后与最后一个操作后统一抛取消；取消不进入数据删除分支；`CleanupLeftovers(progress, ct)`；BusyForm 完成后复查取消 | `TestT2Cancellation`（取消令牌传入清理不删副本）；UiSmoke 全通过 | 已修复（向导点击级模拟未新增） |
| T3 | move.plan 读取失败/损坏被当成“无计划”，可能隔离或删除计划 | `Core/MoveJournal.cs`、`Services/VaultService.Recovery.cs`、`Services/VaultService.Move.cs` | `Inspect` 四态（Missing/Valid/Unreadable/Corrupt）；待办检查对后两者 `MovePending+CheckFailed+Issues`；续做只报告冲突、不隔离不删除 | `TestT3MoveJournalInspection`：缺失、正常待办、内容不完整、独占四态 + Uninstall 阻断 + 文件字节保持 | 已修复 |
| U1 | 重建 `Incomplete=true, Persisted=false` 仍被健康修复答复“重建完成” | `Services/VaultService.cs`、`VaultService.Rebuild.cs`、`Services/HealthCheck.cs`、`UI/MainForm.cs` | `RebuildOutcome`（Committed/Preview/Conflict/WriteFailed）+ `IsRebuildFixSucceeded/IsRebuildPartial/RebuildOutcomeTitle/FormatRebuildResult`；健康修复三处委托与主界面共用；写盘失败返回 WriteFailed | `TestU1RebuildOutcomeStates`：预览、健康修复拒绝声称已修复、恢复后已提交、写入失败、重试成功；I06 旧断言更新为新状态标题 | 已修复 |
| U2 | 取消转换补偿只收集成功项，失败/台账失败静默或仍提示“已恢复” | `UI/MainForm.cs` | 逐项记录解锁是否真的解除+台账是否同步；`RelockOutcome` 分已恢复/失败；补偿最多 3 轮重试并显示清单；失败不称已恢复；已锁文件只补台账登记 | UiSmoke `MainRowsSmoke` 转换中断恢复断言（反射参数适配）+ 新 `SafeToRetry` 标记用例 | 已修复（第 N 项取消的界面点击模拟未自动化） |
| U3 | 关窗/取消/冲突时未先按真实状态通知 `_onChanged`，取消不显示 Warnings、一律称可重试 | `UI/MoveVaultForm.cs`、`Services/VaultService.Move.cs` | `MoveResult.Conflict/SafeToRetry`；先按 committed/conflict 通知主窗，再决定关窗；失败弹窗含全部警告与分状态下一步；仅干净回退且用户关窗才静默关 | M2/U3 用例（提交前取消：SafeToRetry、非 Conflict、未提交）；UiSmoke 通过 | 已修复（冲突态 UI 点击未新增自动化） |
| M1 | 提交后清理旧副本/计划前未核实目标真实存在且身份一致 | `Services/VaultService.Move.cs` | `MoveTargetCheck/VerifyCommittedTargets/PendingUnverifiedTargets/IsMoveVolumeReady`（离线/缺失/不可读/不一致）；未全部核实保留 move.plan 与现场并报冲突；`MoveVolumeOnlineOverride` 钩子 | `TestM1MoveTargetVerification`（同卷/跨卷/预取消/目标缺失/离线/恢复/幂等/回退受阻恢复）全通过 | 已修复 |
| M2 | 预览/确认只给跨卷复制字节，同卷误报复制量、空箱未说明只改设置、无分卷余量 | `Services/VaultService.Move.cs`、`UI/MoveVaultForm.cs` | `MovePreview.TotalBytes/CopyBytes/VolumeHeadroom/EmptyVault`；`Describe()` 统一口径（含同卷/跨卷/混合/孤儿/空箱）；确认框直接用 `plan.Describe()` | `TestM2PreviewAndU3ResultFlags`：同卷/跨卷/孤儿/空箱预览与空箱执行 | 已修复 |
| V01 | README/CHANGELOG 含 U+000B；未发布变更混在 2.16.1；第二轮进度文档与事实有出入 | `README.md`、`CHANGELOG.md`、`docs/review/RECTIFICATION_2.16.1_第二轮整改进度.md` | 清除不可见控制字符；新增 2.16.2 小节单列本轮变更；README 头部更新；进度文档追加“勘误”（不改历史正文） | 控制字符扫描 0；版本 2.16.2 | 已修复 |
| V03 | 临时工作区一处取消未抛出 | `Services/VaultService.TempWorkspace.cs:333` | `ct.ThrowIfCancellationRequested()` | Release 非增量构建 0 错误 0 警告 | 已修复 |
| F1 | 已取消/未开始的搬迁仍全量读哈希确认 | `Services/VaultService.Move.cs` | 准备前取消立即返回（不建目录/不写计划/不读容器）；未写入任何 intent 事件的中止直接清计划返回 | 既有预取消/断点/旧计划恢复回归 + M2/U3 取消用例通过 | 已修复（未做 10 倍数据增长的读字节对照计时） |
| F2 | 重建多次加载全量索引/大字符串 | `Services/VaultService.Ledger.cs`、`VaultService.Rebuild.cs` | 沿用既有快照单次读取与基线比较路径，本轮 S2/S3 改造去掉刷新二次整读；bench 复测见性能报告 | `bench 500/5000/20000` 完成 | 部分优化（未新增整表字符串移除；以实测为准） |
| F3 | 搬迁成功/失败后在消息线程同步重复清点 | `UI/MoveVaultForm.cs` | 成功路径不再 `LoadCurrent/RefreshPreview`；失败先展示结果，仅走异步可作废预览 | UiSmoke 全通过 | 已修复 |
| F4 | 退出回调启动发后不管的后台清扫；卸载向导构造同步 Inspect | `UI/MainForm.cs`、`UI/UninstallForm.cs` | 退出不再启动进程退出后无法继续的后台任务，未完成清理由 pending.json 可重入登记交下次启动；卸载向导 Inspection 仍为同步（启动时已后台化） | UiSmoke 全通过 | 部分修复（卸载向导 Inspect 异步化未完成，列入限制） |

## 2. 测试与构建证据

| 项目 | 命令 | 结果 |
|---|---|---|
| 主工程 Release 非增量 | `dotnet build src/FolderVault/FolderVault.csproj -c Release --no-incremental` | 0 错误 / 0 警告 |
| VaultTests | 隔离根下 `dotnet run -c Release --no-build --project tests/VaultTests.csproj` | **942 通过 / 0 失败**（原 837） |
| UiSmoke | 隔离根下 `dotnet run -c Release --no-build --project tests/UiSmoke.csproj` | **222 通过 / 0 失败，UI SMOKE PASS** |
| xUnit | `dotnet test tests/UnitTests/FolderVault.UnitTests.csproj -c Release` | **71 通过 / 0 失败 / 0 跳过** |
| 合计 | — | **1235 项通过**（xUnit 71 / VaultTests 942 / UiSmoke 222） |
| bench | `dotnet run -c Release --no-build --project bench/Bench.csproj -- 500 5000 20000` | 完成，数据见性能验收报告 |

隔离环境：`TMP/TEMP=<work>/tmp`、`FOLDERVAULT_DATA=<work>/appdata`、`FOLDERVAULT_VAULTROOT=<work>/vaultroot`、`FOLDERVAULT_TEST_ROOTS=<work>;D:\APP\FolderVault\.screenshots`；所有持出均落在合成根。

## 3. 未验证 / 限制（如实记录）

- **F4 卸载向导 Inspect 同步**：`UninstallForm` 构造仍同步调用 `Uninstall.Inspect`（大目录下可能推迟窗口显示）；退出回调与启动清理已按要求处理。列入后续优化。
- **F1 定量对照**：仅实现快路径并复跑既有取消/回退/断点用例，未做“固定已开始项、未开始数据量 ×10”的读字节与中止时延对比计时。
- **F2**：未做空索引/增量修复分组 P95 与峰值工作集采样；仅给出 bench 索引 IO 复测数据。
- **U2/T2/U3 UI 点击级模拟**：未新增“解除第 N 项后取消 / 重新登记失败弹窗重试 / 卸载向导逐阶段点击取消 / 搬迁窗口冲突态逐按钮”的 WinForms 自动化；由服务层永久回归 + 共享格式化 + 既有 UI 冒烟覆盖。
- 真实断电、物理拔盘、写满、GUI 卸载点击、高对比度/读屏、多显示器 DPI、远端发布实测属既有待实机项。