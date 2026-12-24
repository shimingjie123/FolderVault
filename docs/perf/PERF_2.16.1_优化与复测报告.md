# FolderVault 2.16.1 第二轮性能优化与复测报告

日期：2026-12-24（工作区待提交）。基线：`master@08e8e57`（2.16.1）。关联 [第二轮综合复审](../review/REVIEW_2.16.1_综合复审.md)、[第二轮整改进度](../review/RECTIFICATION_2.16.1_第二轮整改进度.md) 与本目录下原始复测记录 [PERF_2.16.1_复测与优化](PERF_2.16.1_复测与优化.md)。

## 环境与命令

- Windows 10.0.26300，22 逻辑处理器；.NET SDK 10.0.404，运行时 10.0.15；Release 构建；全部使用隔离临时数据目录与合成样本，不触碰真实保险箱。
- 验证命令（均在 `D:\APP\FolderVault` 执行）：

```powershell
dotnet test -c Release tests\UnitTests\FolderVault.UnitTests.csproj --nologo
dotnet build tests\VaultTests.csproj -c Release --nologo
dotnet run -c Release --project tests\VaultTests.csproj --no-build
dotnet build tests\UiSmoke.csproj -c Release --nologo
dotnet run -c Release --project tests\UiSmoke.csproj --no-build
dotnet run -c Release --project bench\Bench.csproj -- 500 5000 20000
dotnet build src\FolderVault\FolderVault.csproj -c Release --nologo
```

- 最终结果：UnitTests **71 通过 / 0 失败**；VaultTests **837 通过 / 0 失败**（exit 0）；UiSmoke **222 项 `[PASS]` / 0 失败**（exit 0）；主工程 Release **0 警告 0 错误**。
- 说明：UI 自动化耗时不等同真实帧率；防抖 160 ms 计入端到端查询时延，单次测点为同机负载下的一次记录，P-B/Q21 已有重复轮次数据，P-D/P-A 为单轮功能+性能合并记录。

## P-A · 大文件搬迁与取消延迟

**改动**：`Services/VaultService.Move.cs` 读源前先报告“核对源文件”，按块与约 150 ms 节流报告字节进度；`ComputeFileSha256` 支持进度回调与取消；跨卷复制校验与容器校验传递取消令牌；文案区分核对、复制、校验、提交索引与配置、清理旧文件，并说明提交/清理阶段不可取消。

**验证**（`tests/Round2RegressionTests.cs`，24 MB 合成大文件，隔离目录）：

| 场景 | 观察 |
|---|---|
| 核对源文件阶段取消 | 首进度 **14 ms** 到达；从请求取消到安全结束总耗时 **92 ms**；不改索引 |
| 复制阶段取消 | 复制阶段进度 **36 ms** 到达；总耗时 **93 ms**；阶段序列为“核对源文件→复制”；无半成品或目标残留 |
| 校验阶段取消 | 收到取消后立即回退；源容器完整，恢复内容正确 |

**结论**：达到“先报告阶段再读盘、取消令牌贯穿提交前读取/校验、安全回退”的目标；真实慢盘/网络盘取消延迟仍需实机测量。

## P-B · 多选后排序与列表重绘

**改动**：`UI/MainForm.cs` 新增 `SelectedMainRows()`，虚拟模式下直接按 `SelectedIndices` 读取 `_virtualItems`，不再经 `_list.Items[idx]` 触发 `RetrieveVirtualItem` 与界面行构建；刷新恢复选中前先以稳定 `Key` 记录选中集合；排序期间屏蔽中间选择事件，`finally` 后只统一刷新一次状态栏和按钮（新增 `SelectionStatusUpdatesForTest` 计数）。

**验证**（`tests/UiReviewRegressionTests.cs` `TestMultiSelectSortPerformance`，5,000 行真实句柄列表，0/20/100/300/1,000 项选中后同步排序）：

| 选中行数 | 耗时（最新一轮） | 多轮观测范围 | 结果断言 |
|---:|---:|---:|---|
| 0 | 2.05 ms | 2–3 ms | Key 集合、焦点、工具栏、状态刷新=1 全部一致 |
| 20 | 5.79 ms | 6–7 ms | 同上 |
| 100 | 10.58 ms | 11 ms | 同上 |
| 300 | **34.47 ms** | 34–38 ms | 同上；远低于 100 ms 目标（原报告 421.53–582.50 ms） |
| 1,000 | 73.25 ms | 73–105 ms | 仅记录不作门槛；同上 |

`SelectedIndexChanged` 次数等于选中项数（事件仍由原生控件触发，但处理逻辑计数后直接返回），状态栏/工具栏刷新次数为 **1**。

**结论**：通过；业务身份与工具栏状态未因跳过逐项行构建而失真。

## P-C · 批量操作阻塞 UI

**改动**：`UI/MainForm.cs` 将 `RunAddFlow` 开头的路径匹配与磁盘/锁状态探测移到后台；逐项解除锁定改为后台可取消任务（`UnlockEntries`），只有 `Success && LedgerSynced` 才进入转换；补偿性重新锁定 `RelockUnfinishedTargets` 在后台执行并合并警告；`LockManagerForm` / `UninstallForm` 的阻塞调用改为异步进度框（锁等待等长操作不占 UI 线程）。

**验证**：现有 `UiReviewRegressionTests.cs` F05 用例在另一实例持索引锁 1.5 s 时窗口保持可用，UI 消息循环最大心跳间隔实测 **1.8 ms**（目标 <150 ms）；批量解锁失败/补偿路径由 Q08/Q13 回归用例覆盖（模拟台账保存失败后文件状态、台账与待办一致）。

**结论**：代码路径已完成后台化并保持失败补偿语义；原报告要求的“1/100/1,000 项含重复与离线 + 另实例持锁 1.5 s”专项 UI 心跳矩阵本轮**未单独建成自动化用例**，列为后续实机/专项补测项。

## P-D · 索引重建内存分配

**定位与改动**：

- `Core/ContainerV3.cs` `TryReadHeader`：每个容器原先 `new FileStream(..., bufferSize: 81920)` 固定分配约 80 KB；改为 `bufferSize: 1`，按头部、页脚、元数据帧分段直接读入小数组。
- `Core/Container.cs` `ReadWithHashes`：流缓冲 81920 → 16384。
- `Services/VaultService.Rebuild.cs`：移除未参与后续判定的 `byId` 大字典，候选仅保留所需字段。

**实测对比**（`VaultTests` `[PERF-REBUILD-F03]`，隔离合成样本，累计分配为本线程累计值，不是峰值常驻内存）：

| 规模 | 原报告基线 | 81920 缓冲对照（当前代码仅回退缓冲） | 最终改动（bufferSize=1） |
|---:|---|---|---|
| 500 项 | 87.6 ms / 44.87 MB | 221.4 ms / 44.86 MB | **212.6–247.4 ms / 5.75 MB** |
| 5,000 项 | 509.9 ms / 453.64 MB | 3,076.1 ms / 453.53 MB | **1,753.6–2,482.1 ms / 62.42 MB** |
| 10x 规模耗时比 | 约 5.8x | — | **8.27–10.08x（近线性）** |

**结论**：分配量显著下降（500 项 44.87 → 5.75 MB，约 **-87%**；5,000 项 453.64 → 62.42 MB，约 **-86%**），10 倍规模下耗时近线性；但本机当前 wall time 明显高于原报告基线（同机 81920 对照本身已退化到 3.0 s 级），受磁盘/IO/GC 环境负载影响，**本轮不宣称耗时改善**，仅确认内存分配目标达成且事务测试（Q05–Q07）全部通过。若需耗时结论，应固定机器负载按三轮中位数复测。

## P-E · 启动和退出阶段的临时副本清理

**改动**：

- `Services/VaultService.TempWorkspace.cs`：`CleanupLeftovers(progress, ct)` 不再包在 `Store.WithGlobalLock` 内；只在读取待处理快照时短暂持有索引锁；循环开始检查取消；哈希前与删除前分别复核路径归属、活动属主、保留标记，哈希后再次复核路径/属主/保留意愿与目录存在性；删除仍只在内容基线一致后执行。
- `UI/MainForm.cs`：启动清理移到窗口显示后后台执行并显示状态栏进度，新增 `_cleanupCts` 在释放时取消；退出阶段先提示“正在处理副本…”，再带进度后台调用；取消不误报“完成”。

**验证**（`TestPECleanupOutsideGlobalLock` 位于 `tests/Round2RegressionTests.cs`）：

- 另一线程持有 `Store.WithGlobalLock` 1.2 s 时，清理 300 个小文件 + 3 MB 大文件 + 保留目录：不等待全局锁（断言 <1200 ms），上报分段进度并安全完成，保留目录未被删除。
- 取消场景：剩余目录与登记保留，不把未处理项报告为已清理。

**结论**：锁拆分、进度、取消与保留语义通过自动化断言；原报告要求的“大量小文件/单个大文件/另一实例活动/用户保留”四类真实 UI 首屏时间、心跳与退出边界尚未做专门 UI 计时，列为待实机补测项。

## 基准与既有指标复核

- `bench/Bench.csproj -- 500 5000 20000` 本次实测：500 条主备全量快照 17.5/16.9 ms、含 WAL 读取 5.5/5.1 ms、保存时内部读取 10.7/10.4 ms；5,000 条分别 52.9/50.5、31.1/31.2、37.2/36.7 ms；20,000 条分别 93.4/91.1、92.6/87.9、98.5/100.2 ms；单线程 AES-256+HMAC 吞吐 374 MB/s。索引 IO 保持既有水平。
- Q21 搜索验证：30 次交替查询（含 160 ms 防抖）全部逐轮完成并断言结果数与最终状态，实测平均 192.55 ms、P50 191.70 ms、P95 **215.39 ms**、最大 222.29 ms（目标 P95 ≤300 ms）；同词全命中重复同步刷新 P95 0.00–0.03 ms（缓存命中，不算重新搜索）。
- Q12 阈值切换：真实句柄下 199→200→201→200→0→201 无异常、VirtualMode 与行数符合阈值、选中身份保持。

## 剩余风险与未完成测量

1. P-C 大列表（1/100/1,000 项）后台解锁/转换的 UI 心跳矩阵未单独自动化。
2. P-E 四类场景（大量小文件、单个大文件、活动实例、用户保留）的 UI 首屏/退出计时未专门测量。
3. P-D 耗时受本机 IO/GC 负载影响较大，且单轮采样；分配下降结论稳定。
4. 真实慢盘/网络盘、真实文件占用、真实跨卷拔插、真实多进程交错与断电容灾仍属可丢弃环境实机项；不触碰真实保险箱。
5. Q22 已统一到 `build.ps1 -EnsureInno`（CI/Release 共用，最低 Inno Setup 6.3）；真实 GitHub Actions 运行结果以本次推送后的 CI 为准。