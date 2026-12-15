# A-11 设计方案：保险箱数据目录可自由迁移

- 日期：2026-12
- 状态：**已落地（随 2.14.0 发布）**
- 落地记录：核心层（`VaultRootPolicy`、`MoveJournal`、`VaultService.Move`、`AppPaths` 自定义根、扫描作用域、健康检查项、改密守卫）+ UI 层（`MoveVaultForm`、「工具 → 更改保险箱数据位置…」）+ 测试（xUnit 12 项、核心 37 项、UI 冒烟 7 项）全部完成；主工程 0 警告 0 错误。§11 的 4 个待确认问题按"建议"拍板，结论见 §11 末尾。
- 关联：`src/FolderVault/Core/Store.cs`（AppPaths）、`Services/VaultService.Hide.cs`、`Services/VaultService.Rebuild.cs`、`Services/VaultService.Restore.cs`、`Core/Rotation.cs`、`docs/format/FORMAT_2.12.0_容器格式v3.md`
- 结论摘要：**采用方案一（内置迁移向导 + 可配置根目录）**；自定义根目录下仍保留 `.fvaulthide-u-<账户键>` 这一层，扫描与识别逻辑按"目录作用域列表"扩展；迁移用「复制 → 全量 HMAC 校验 → 换索引 → 删旧」的顺序，任何时刻都至少有一份通过校验的数据。

---

## 1. 目标与非目标

### 目标

1. 用户可以把保险箱容器放到自己指定的文件夹（例如 `D:\VaultData`），不再强制留在各磁盘根目录的 `X:\.fvaulthide-u-<账户键>\`。
2. 已存在的容器能一键迁到新位置，全程可中断、可回滚、断电可恢复。
3. 迁完之后，隐藏、恢复、打开、改密、索引重建、健康检查、清理、卸载、备份说明——全部照常工作。

### 非目标

- 不改容器格式 v3（容器头里没有"自己在哪"的字段，移动文件本身是安全的，见 §2.3）。
- 不提供"把保险箱放到网络盘/U 盘/OneDrive 同步目录"的能力。
- 不改变"一个账户一套密钥"的模型；不引入云端同步或跨机器共享。
- 本次不引入新版索引/配置版本号（见 §3.1 的兼容约定）。

---

## 2. 现状调研：目录在代码里的真实位置

### 2.1 三层路径概念（先分清，后面全部依赖它）

| 概念 | 现在的值 | 说明 |
| --- | --- | --- |
| **数据目录** | `%LOCALAPPDATA%\FolderVault\` | 配置、索引、WAL、恢复日志、撤销清单。`AppPaths.Root` |
| **保险箱目录** | `X:\.fvaulthide-u-<账户键>\`（每卷一个，隐藏+系统属性，ACL 仅当前账户） | 放容器。`AppPaths.VaultDirFor()` |
| **容器文件** | `<保险箱目录>\<id>.fv` | 加密载荷。`.fvlock`（原地加密）**不在**这里，它留在原文件旁边 |

A-11 要改的是**第二层**；第一层（数据目录）不动，`.fvlock` 的落点也不动。

### 2.2 全链路调用点清单

| 位置 | 作用 | A-11 影响 |
| --- | --- | --- |
| `AppPaths.VaultDirFor` / `LegacyVaultDirFor` / `VaultDirsFor` / `IsVaultDirName` / `IsVaultDirectoryPath` / `IsOwnVaultDirectory` | 由源路径**推导**保险箱目录、识别保险箱路径 | 全部改为"配置根目录优先，空则沿用逐卷推导" |
| `VaultService.Hide.HideCore` | 隐藏时建目录、收紧 ACL、隐藏属性、算容器路径 | 目录来源改为 `VaultDirFor`；空间预检天然按容器卷（已正确） |
| `VaultService.Rebuild.EnumerateVaultDirScopes` | **扫描作用域的唯一入口**：重建索引、目录加固、`.fv.part` 清理、初始化防覆盖、改密收集容器 | 最关键的扩展点，改为"自定义根 + 各卷旧布局" |
| `VaultService.Rebuild.IsValidContainerMeta` | 校验容器所在目录属于本人 | 必须同时接受"自定义根"与"旧逐卷目录" |
| `VaultService.Unlock.CanInitialize` | 初始化前确认没有既有容器 | 扫描作用域同上 |
| `Rotation.CollectRotationContainers` | 改密必须覆盖**所有**容器（漏一个就永久锁死） | 同上；另需目录级历史账（§3.6） |
| `VaultService.Restore.RestoreCore` | 解密到"目标同卷的私有工作目录"再改名 | **不受影响**（工作目录跟着目标走，与容器在哪无关） |
| `Journal`/`VaultService.Recovery` | 隐藏/恢复中断的收尾，按 `VaultDirsFor(rec.Original)` 找容器 | 同样要接受自定义根 |
| `FileLock.Lock` | 拒绝锁定保险箱目录内部 | 识别规则要覆盖自定义根 |
| `HealthCheck.CheckVolumes` / `CheckContainers` | 卷可用性、容器在位率、HMAC 抽检 | 需要新增"根目录在位性"检查项 |
| `Audit.Log` 的 `VolumeOf(Root)`、`ConfigImport`、`EnvironmentCheck.CheckExclusions`、`Program.cs` 卸载提示、`MainForm` 备份说明、`GuideForm` 引导文案 | 文案与统计里写死了 `X:\.fvaulthide-u-<账户>` | 全部改为按当前配置动态取 |
| `tests/Program.cs`、`tests/MainFormSmoke.cs`、`bench/Bench.cs` | 依赖 `FOLDERVAULT_VAULTROOT` 测试钩子 | 钩子保持不变，新增"自定义根"用例 |

### 2.3 三个结构性耦合（决定了改造形状）

1. **目录是从源路径推导出来的，不是记住的。** `VaultDirFor(fullPath)` 只吃路径，静态无状态。而"用户选定的根目录"只能来自配置；配置里的密钥字段需要解锁才能用，但加固/防覆盖/重建都在**解锁之前**运行，所以根目录必须能在不解锁的情况下读到（§3.1）。
2. **索引和 `.fvlock` 台账里存的是容器绝对路径。** 搬家必须逐条改 `VaultItem.ContainerPath`，否则打开/恢复/改密全部指向旧位置。
3. **容器格式里没有"容器所在目录"。** `ContainerMeta` 只有 Id/名称/原路径/属主/ACL/时间戳/清单哈希，没有自身路径。所以**移动容器文件本身绝对安全**（不会让 HMAC 或元数据绑定失效），风险全部集中在"索引/台账/扫描范围"这三处。

---

## 3. 设计决策

### 3.1 D1：配置项 `VaultRoot`，空值＝沿用旧布局

```
VaultConfig {
  ...
  VaultRoot      : string   // 空 = 逐卷 .fvaulthide-u-<key>（当前行为）；非空 = 自定义根目录
  VaultRoots     : string[] // 历史根目录（迁移过的旧位置），仅供扫描与改密兜底
  VaultRootSerial: string   // 根目录所在卷的序列号，用于识别盘符漂移
}
```

- **读取方式**：新增 `Store.ReadVaultRootQuietly()`，只做一次宽松的 JSON 局部解析（读不到/解析失败一律当空），供 `AppPaths` 在解锁前使用；解锁后再以正式配置为准做一致性校验。
- **兼容性**：老配置没有这些字段 → 反序列化得到空值 → 行为与今天完全一致。**不提升 `Version`、不改任何既有字段语义。**
- **例外声明**：全局硬约束里"不改 config schema"针对 A-10；A-11 的落地必然新增上面三个可选字段，这是本专项唯一必要的 schema 变更，且是**纯追加、缺省即旧行为**。如果不接受这一点，A-11 无法实现（根目录没有其它可靠的存放处）。
- **备份/恢复联动**：根目录写进 `config.json`，所以"导出配置恢复副本"会一并带走它；`config.json.bak` 回滚也不会丢掉根目录。

### 3.2 D2：自定义根之下仍保留 `.fvaulthide-u-<账户键>` 一层

用户选的是**根目录**，容器实际落在 `<根目录>\.fvaulthide-u-<账户键>\`。

采纳理由：

- 现有所有"这是保险箱目录"的识别（`IsVaultDirName` / `IsVaultDirectoryPath` / `FileLock` 防误锁 / 引导文案 / 卸载说明）继续成立，不需要再造一套"标记文件"语义；
- 同一台机器上多个 Windows 账户选同一个根时天然隔离，不会互相覆盖 ACL、互相看不见却共用目录；
- 迁移后用户看到的仍是那个熟悉的隐藏目录名，只是位置换了。

被拒的替代方案：**直接使用所选目录**（容器散落在 `D:\VaultData\*.fv`）。拒绝理由：该目录不再匹配任何保险箱目录规则 → 用户可以把整个 `D:\VaultData` 拖进窗口"隐藏"，或被防误删锁误伤；多账户会互相看到。

**父目录不收紧、不隐藏**：程序只对自己创建的子目录做「隐藏+系统属性 + 仅当前账户 ACL」，用户选中的父目录保持原样（否则选 `D:\资料` 会把整个资料目录变成隐藏系统目录）。

### 3.3 D3：根目录合法性校验（与现有 `VaultService.Validate` 同一套语义）

按顺序执行，任一不过即拒绝并给出可操作的原因：

| # | 规则 | 复用/新增 |
| --- | --- | --- |
| 1 | 必须是绝对路径、去掉尾部分隔符、展开 8.3 短名 | `PathSafety.ExpandLongPath` |
| 2 | 任何一级不得是符号链接/目录联接，取最终真实路径再判断 | `PathSafety.EnsureNoReparsePoint` + `TryGetFinalPath` |
| 3 | 不得是 UNC/网络路径；所在卷必须 `DriveType.Fixed` 且 `IsReady` | `VaultService.Validate` 同款判断 |
| 4 | 文件系统必须是 NTFS（容器轮换用 `File.Replace`，ACL 捕获依赖 NTFS） | 同上 |
| 5 | 不得是卷根（`D:\`）、不得是用户主目录、`C:\Users\<名>` 根、Windows 用户库根 | `IsProtectedRootItem` + `IsUserLibraryRoot` |
| 6 | 不得落在 Windows / Program Files / ProgramData / AppData 等系统树内 | `BlockedTrees` |
| 7 | 不得是程序自身目录、其上级、其下 | `Validate` 里已有同款 |
| 8 | 不得与数据目录（`%LOCALAPPDATA%\FolderVault`）相同、互为父子或嵌套 | **新增** |
| 9 | 路径中不得出现 `.fvaulthide*` 段（不能指向某个已有保险箱目录内部） | `IsVaultDirectoryPath` |
| 10 | 根目录必须为空，或已含本程序的 `.fvaulthide-u-<当前账户键>` 子目录 | **新增**（迁移目标允许非空） |
| 11 | `根路径长度 + 40` ≤ 240 字符（为 `<id>.fv`、`.fv.part.<pid>.<ticks>` 留余量） | **新增** |

`AppPaths` 侧同步改：

```csharp
public static string VaultDirFor(string fullPath) =>
    CustomRoot is { Length: > 0 } r ? Path.Combine(r, UserVaultDirName)   // 新增分支
                                   : Path.Combine(Path.GetPathRoot(fullPath)!, UserVaultDirName);

public static IEnumerable<string> VaultDirsFor(string fullPath) =>
    // 自定义根优先，其次本卷新布局，最后本卷旧共用目录（去重）
```

### 3.4 D4：迁移＝"复制 → 全量校验 → 换索引 → 删旧"

核心不变式：**任何时刻，每个容器都至少有一份通过 HMAC 校验的副本存在。**

| 阶段 | 动作 | 失败/中断后果 |
| --- | --- | --- |
| 0 预检 | 已解锁、无未完成恢复日志、无遗留 `.fv.part`、源容器全部在位且可读、目标目录合法、目标卷剩余空间 ≥ 容器总大小 ×1.02 + 64 MB、当前没有正在进行的隐藏/恢复/改密 | 只提示，不写任何东西 |
| 1 计划 | 列出待搬项：索引中 `!Protected` 且容器在旧保险箱目录的项 + 旧目录里未入索引的孤儿 `.fv`。`.fvlock` 不搬（它在原文件旁边） | 只读 |
| 2 落日志 | 写 `journal/move-<guid>.bin`（用 `EncKey/MacKey` 加密，字段见 §3.5），阶段 `planned` | 写不进去就中止，什么都没动 |
| 3 搬运 | **同卷**：`File.Move` 原子改名；**跨卷**：复制 → `VerifyContainer` 全量 HMAC → 长度比对 → 记为 `copied` | 旧副本仍在，索引未改，删掉半成品即可回退 |
| 4 换指 | 全部 `copied` 后：逐条改 `VaultItem.ContainerPath` → `Persist()`（索引 WAL 保证原子）→ 阶段 `reindexed` | 索引写入失败：新副本删掉、旧副本保留、库回原样 |
| 5 删旧 | 删除旧容器；成功后清日志 | 删不掉：保留双份并记 `delete-pending`，下次启动重试（与恢复流程同一套语义） |
| 6 收尾 | 写 `VaultRoot = 新根`、`VaultRoots += 旧根`、`VaultRootSerial`；清空并移除旧空目录（先去掉隐藏/系统属性，仅当确实为空且目录名匹配 `.fvaulthide*`）；跑一次"重建扫描 + 健康检查"复核数量 | 配置写失败：回滚到阶段 4 之前（容器已在旧位或双份） |

关键实现细节：

- 全程持有 `Store.WithGlobalLock()`；UI 期间禁用添加/恢复按钮，只允许取消。
- **取消点只在阶段 3 的条目之间**，此时是纯复制，取消零风险。
- 阶段 4 一旦开始不再接受取消（必须走完或进入 `conflict`，与隐藏流程的处理方式一致）。
- 迁移完成后不重建索引（`ContainerPath` 已逐条改好，重建反而会把孤儿容器重复登记）。

### 3.5 D5：回滚日志 `move.json`

沿用 `Journal` 的加密写盘与启动扫描机制，新增 `Kind = "move"`：

| 字段 | 用途 |
| --- | --- |
| `Kind` / `Phase` / `At` | `move` / `planned｜copying｜copied｜reindexed｜delete-pending｜conflict` |
| `OldRoot` / `NewRoot` | 迁移前后根目录；启动时若配置仍是 `OldRoot` 而日志是 `reindexed`，说明崩在收尾前，按日志继续 |
| `Items[]` | 每项：`Id`、`From`、`To`、`Size`、`Sha256`（明文哈希，用于复核） |
| `Orphans[]` | 未入索引的孤儿容器同结构 |
| `Completed` | 已成功搬运的条目数（断点续跑用） |

启动时 `VaultService.RecoverJournal` 增一个分支：

- `planned`/`copying`：删掉 `To` 里未校验完的半成品，日志清除；
- `copied`/`reindexed`：按 `Completed` 续跑（先校验 `To` 的 HMAC，通过则改索引、删 `From`）；
- `delete-pending`：只重试删除；
- 任何一步发现"`From` 与 `To` 都不在"：标记 `conflict`，主界面提示"容器缺失"，走既有「移除失效记录 / 按磁盘重建」流程。

### 3.6 D6：扫描作用域从"逐卷枚举"改为"目录作用域列表"

`EnumerateVaultDirScopes` 是重建、加固、part 清理、初始化防覆盖、改密收集的**唯一入口**，改造只在这里做：

```
作用域 = [ 自定义根 \ .fvaulthide-u-<key>   (若已配置, 非 Legacy)
           自定义根 \ .fvaulthide            (若存在, Legacy)
           VaultRoots 历史根下的同类目录      (若存在, 仅扫描)
           各固定卷根 \ .fvaulthide-u-<key>  (若存在, 非 Legacy)
           各固定卷根 \ .fvaulthide          (若存在, Legacy) ]
```

同时 `IsValidContainerMeta` 的"目录必须是本人的"判断改为 `VaultDirsFor(原路径)` **加上**"当前/历史根目录集合"。

**目录级历史账（`VaultRoots`）**：`KnownVolumes` 记的是卷，只能保证"改密时不漏掉离线磁盘上的容器"。自定义根一旦被改回或来回迁移，旧根里的孤儿容器同样会漏轮换，所以额外记目录历史。它只在扫描与改密守卫里用，不参与"这是不是有效位置"的判断。

---

## 4. 迁移向导（UI）

入口：`工具 → 更改保险箱数据位置…`（原「工具」菜单不变，新增一项）。

| 步骤 | 界面 | 要点 |
| --- | --- | --- |
| 1 | 现状说明 | "现在容器放在：`D:\.fvaulthide-u-a1b2c3`（另有 C 盘、E 盘同款目录，共 37 个容器 / 4.2 GB）" |
| 2 | 选新位置 | 文件夹选择器 + 实时校验结果（复用 §3.3 的 11 条，逐条给红/绿） |
| 3 | 预检摘要 | 需搬 N 项 / 约 X GB；同卷=秒级改名，跨卷=预计 N 分钟（按实测带宽估）；目标盘剩余空间 |
| 4 | 进度 | 逐项进度条 + "已复制 12/37，校验通过 12"；取消按钮在阶段 3 可用 |
| 5 | 结果 | 成功：新位置、容器数、校验结果、旧目录是否已删除；失败：停在哪一步、数据现在在哪（旧位/双份）、下一步怎么做 |

失败/断电的人话（避免"数据没了"的错觉）：

- 复制中断 → "旧位置的数据完好无损，什么都没改，可以重来。"
- 换指后删除失败 → "两份都在。程序下次启动会继续删旧的那份，期间可以正常使用。"
- 旧目录非空（有别人的/无法识别的文件）→ 不删除，提示"目录里还有 N 个不属于本账户的文件，已保留"。

---

## 5. 同卷 vs 跨卷：行为差异与语义退化

| 维度 | 同卷（旧布局 / 自定义根与源同盘） | 跨卷（自定义根在另一块盘） |
| --- | --- | --- |
| 隐藏写入 | 源在同一目录改名为 `~fv~<id>.pending`（原子）；容器写在同一块盘 | 源改名不变（原子）；容器写到另一块盘：**多一次整份顺序写**（跨盘复制），失败/取消仍可由暂存回滚 |
| 空间要求 | 源卷：仅暂存（改名不占额外空间） | 源卷：同上；目标卷：`size × 1.02 + 64 MB`（`SpaceGuard` 已按容器路径算，天然正确） |
| 崩溃语义 | 靠日志 + "索引先落盘、再删源"，与现在一致 | 同上。**新增风险**：跨盘时"容器已写、源已删"跨两个设备，断电可能只完成一半——日志与"源暂存没删"这条线索保证下次启动能判定现场 |
| 隐藏耗时 | ≈ 加密吞吐 | ≈ `max(加密吞吐, 目标盘顺序写带宽)`，大文件更慢 |
| 恢复 | 工作目录与**目标**同卷改名，不受容器位置影响 | 同上，但跨盘解密读取多一次远端顺序读 |
| 改密轮换 | 同目录 `.part` + `File.Replace`（要求 NTFS） | 同样成立（临时文件与容器同目录） |
| 容器删除 | 即时 | 即时（删除不跨盘搬运） |
| 撤盘/盘符变化 | 卷离线 → 现有"离线卷"阻断项全部生效 | 同上；另需 `VaultRootSerial` 识别"盘符漂移"（`D:`→`E:`），提示重新指定，而不是把数据判为丢失 |

**结论**：跨卷不破坏"不丢数据"的保证（原子改名只发生在源同目录的暂存那一步），主要代价是**速度**与**双设备断电时的现场判定复杂度**，二者都由既有日志机制覆盖。文案上不承诺"秒级完成"，改为给出预计时间。

---

## 6. 连带改造清单

| 模块 | 文件 | 改动 |
| --- | --- | --- |
| 配置 | `Core/Store.cs`（`VaultConfig`、`AppPaths`） | 新增 3 个字段；`VaultDirFor`/`VaultDirsFor`/`IsVaultDirectoryPath` 支持根目录；新增 `ReadVaultRootQuietly()` |
| 校验 | 新增 `Core/VaultRootPolicy.cs` | §3.3 的 11 条规则，UI 与服务层共用一份 |
| 隐藏 | `VaultService.Hide.cs` | 目录来源切换；`SpaceGuard` 提示文案改为"目标盘" |
| 扫描 | `VaultService.Rebuild.cs` | `EnumerateVaultDirScopes` / `IsValidContainerMeta` 扩展 |
| 迁移 | 新增 `Services/VaultService.Move.cs` | 预检、计划、复制、校验、换指、删旧、日志续跑 |
| 日志 | `Core/Journal.cs`、`VaultService.Recovery.cs` | 新增 `move` 类型与恢复分支 |
| 改密 | `Core/Rotation.cs` | `CollectRotationContainers` 覆盖新作用域；`VaultRoots` 离线阻断 |
| 健康检查 | `Services/HealthCheck.cs` | 新增"根目录在位性 + 索引路径是否落在已知作用域"两项 |
| 清理 | `VaultService.Ledger.cs` | 失效登记预览里补"根目录下缺失"的说明 |
| 锁 | `Services/FileLock.cs` | 防误锁识别自定义根 |
| 环境体检 | `Services/EnvironmentCheck.cs` | 排除建议里列出当前根目录 |
| 卸载/备份 | `Program.cs`、`Uninstall.cs`、`MainForm` 备份说明 | 文案改为按配置取路径 |
| 引导 | `UI/GuideForm.cs`、`AddItemsForm` 拒绝文案 | "放在 `X:\.fvaulthide-u-<账户>`"→"放在你指定/默认的目录" |
| UI | 新增 `UI/MoveVaultForm.cs` + `MainForm` 工具菜单项 | 迁移向导（5 步） |
| 测试 | `tests/*` | §7 |
| 文档 | `README.md`、`CHANGELOG.md`、本文件 | 快速开始、操作对照表、FAQ |

**明确不改**：容器格式 v3、索引二进制结构（只改字段值，不改布局）、`IVaultService` 的既有方法签名（`Move` 是新增）、加密路径与 KDF。

---

## 7. 测试计划

**单元（xUnit）**

1. `VaultRootPolicy`：11 条规则的正反用例（含 8.3 短名、联接点、AppData、卷根、与数据目录互为父子、路径长度）。
2. 配置兼容：老 `config.json`（无 `VaultRoot`）读入后 `VaultDirFor` 仍返回逐卷路径。

**核心逻辑（tests/Program.cs，沿用手写 Check 风格）**

3. 自定义根下隐藏 → 容器落在 `<root>\.fvaulthide-u-<key>\`，目录为隐藏+系统、ACL 仅本人。
4. 同卷迁移：N 项搬迁后索引路径全改、旧目录删除、`config.VaultRoot` 正确。
5. 跨卷迁移（用两个测试根模拟）：复制+校验通过；中途取消 → 索引未改、旧容器完好。
6. 迁移中断续跑：在 `copied` 阶段人为中断 → 重启后按日志完成。
7. `delete-pending`：删除失败（占用文件）→ 双份保留、下次启动重试成功。
8. 根目录被改成非法路径（塞进 AppData / 指向 `.fvaulthide` 内部 / 网络盘）→ 一律拒绝，配置不改。
9. 切回默认布局：`VaultRoot` 清空后能扫到旧根里的历史容器（`VaultRoots` 生效），改密不漏。
10. 改密：自定义根 + 旧卷孤儿容器同时在位，轮换后两者都能用新密钥打开。
11. 重建：删掉索引后按自定义根重建，数量与迁移前一致（含孤儿）。
12. 健康检查：手动把某个容器改名 → 报"容器缺失"，并给"按磁盘重建"入口。
13. `.fvlock` 不受迁移影响（路径不变、台账不变）。

**UI 冒烟（UiSmoke）**

14. 迁移向导五个页面构建成功、按钮不重叠不越界（沿用现有 `Check` 风格）。
15. 工具菜单存在「更改保险箱数据位置…」且点击可打开向导。

**回归门槛**：以上全绿 + 现有 54/54、607/607、UI smoke 全绿、构建 0 警告 0 错误。

---

## 8. 风险与缓解

| 风险 | 影响 | 缓解 |
| --- | --- | --- |
| 索引/台账漏改一条 → 打开时报"容器丢失" | 用户以为数据没了 | 迁移后强制复核：数量比对 + 全量 HMAC 抽检 + 一次重建干跑（只比对不写入） |
| 迁移中改密/隐藏并发 | 路径竞争、改密漏容器 | 全程 `WithGlobalLock`；迁移期间 UI 禁用其它入口 |
| 用户把根目录放在备份软件/网盘同步目录 | 容器被同步/占锁，写入失败 | 预检识别常见同步目录（OneDrive/坚果云/Dropbox）→ 警告但允许（用户可能就要备份） |
| 盘符漂移（D:→E:） | 启动后"全部容器缺失" | `VaultRootSerial` 比对；不一致时提示"磁盘可能换了盘符"，提供"重新指定根目录"向导（只改配置+校验，不搬文件） |
| 旧目录非空/有别人容器 | 误删他人数据 | 只删"确认为空且名字匹配"的目录；否则保留并提示 |
| 配置回滚（`config.json.bak` 带回旧根） | 库能打开但扫描不到新位置 | 健康检查新增"索引路径不在已知作用域"项；`VaultRoots` 历史里有新根时自动补扫 |

---

## 9. 分批落地

| 批次 | 内容 | 验收 |
| --- | --- | --- |
| A-11a 核心层 | `VaultRootPolicy` + 配置字段 + `AppPaths` 分支 + 扫描作用域 | 单元 1–2 + 核心 3、9 全绿，默认布局行为零变化 |
| A-11b 迁移服务 | `VaultService.Move.cs` + `move` 日志 + 续跑 | 核心 4–8 全绿（含中断、取消、delete-pending） |
| A-11c UI 与兼容层 | 迁移向导 5 步 + 健康检查/清理/卸载/引导文案 | UI 14–15 + 核心 10–13 全绿 |
| A-11d 收尾 | README/CHANGELOG/FAQ、`版本号 +1`、RC 走查（含 200% DPI） | 全量测试 + 手动走查记录 |

每批独立可回滚：A-11a 只做"能读配置"，不改变任何既有行为；A-11b 不接 UI 时也能通过测试入口调用。

---

## 10. 被拒方案

| 方案 | 结论 | 理由 |
| --- | --- | --- |
| **方案二：允许用户手动搬目录，程序自适应** | 拒绝作为主路径，**降级为"修复数据位置"工具** | 程序无法区分"用户搬了目录"与"容器被删/被别的账户搬走"；自适应必然要重建扫描全盘 + 猜路径，猜错就是把记录指到别人的容器。折中：搬运后若索引路径全部失效，提供只读工具"重新指定根目录"（只改索引路径 + 全量 HMAC 校验，**不删任何文件**） |
| 直接使用所选目录（不加 `.fvaulthide-u-<key>` 一层） | 拒绝 | 见 §3.2：破坏目录识别、多账户冲突、可被误隐藏/误锁 |
| 把根目录写进容器头 | 拒绝 | 改容器格式即破坏 v3；且容器复制到别处（备份、换机）后头部就过期 |
| 用目录联接（junction）把旧路径指向新位置 | 拒绝 | 与"不支持符号链接/联接点"的既有安全策略冲突，且会让 ACL 与路径校验全部失真 |
| 允许网络盘/可移动盘作为根 | 拒绝 | 与 `Validate` 的"仅本机固定 NTFS"一致；跨机器语义、掉线、锁与 ACL 全部不可控 |

---

## 11. 待确认（评审时请拍板）

1. **配置字段例外**（§3.1）：接受"新增 3 个可选字段、不升版本"吗？
2. **根下是否保留 `.fvaulthide-u-<账户键>` 一层**（§3.2）：若希望用户直接看到 `D:\VaultData\*.fv`，需要额外设计"标记文件 + 目录识别"的替代方案，工作量 +30%。
3. **迁移时要不要一起搬孤儿容器**（旧目录里没入索引的 `.fv`）：建议搬（否则改密会漏），但这会让"搬迁数量"与"界面显示 N 项"不一致，需要在向导里单独说明。
4. **"修复数据位置"工具**是否本期一起做（用于用户已经手动搬完的情况）。

### 拍板结果（2026-12-15，用户确认按建议执行）

1. 接受：`config.json` 只追加 3 个可选字段、不升 `Version`；旧版本读到会忽略，旧布局行为不变。
2. 保留：自定义根目录下仍有一层 `.fvaulthide-u-<账户键>`，目录识别、多账户隔离、防误隐藏全部沿用。
3. 一起搬：迁移时把旧位置里未入索引的孤儿容器一起搬（否则改密会漏），向导里单独一行说明数量。
4. 本期不做：「修复数据位置」独立工具。需要时的路径是——用「更改保险箱数据位置…」重新指向原目录
   （预览阶段会显示「容器不在已知位置」），或先「从容器重建索引」。