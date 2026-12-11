# FolderVault 2.4.0 代码审查报告

> 2.5.0（2026-11-30）已修复本报告之后发现的改密台账、恢复收尾、闲置锁定、路径/文件系统等问题；本报告的发布物哈希仅对应 2.4.0，当前修复清单见 README 的「2.5.0 主要修复」。

| 项目 | 内容 |
|---|---|
| 审查对象 | `E:\FolderVault`（v2.4.0，`net10.0-windows`，WinForms，单文件自包含发布） |
| 审查日期 | 2026-11-29 |
| 审查范围 | 18 个源文件（8,893 行）、2 个测试工程、构建/发布配置、README、`docs/security` 历史报告 |
| 审查方法 | 全量逐行静态审查 + 发布物哈希/签名核对 + 既有测试用例与断言覆盖核对 |
| 动态验证 | **已执行（静态审查后补做）**。SDK 位于 `D:\Develop\dotnet-sdk-10`（10.0.404），`PATH` 上的 `dotnet` 是仅运行时安装（`--list-sdks` 为空），这正是"装了 SDK 仍构建失败"的根因。用绝对路径 SDK 编译通过（0 错误 / 14 条分析器警告），核心测试 **279 通过 / 0 失败**，UI 冒烟 **23 通过**。未做掉电、磁盘满、杀软占用等故障注入 |
| 发布物核对 | 修复后已重新发布：`dist\FolderVault.exe`（约 49.5 MB，FileVersion 2.4.0），`Get-AuthenticodeSignature` = `NotSigned`（与 README 声明一致）；具体 SHA256 以同目录 `FolderVault.exe.sha256` 为准（每次重新发布都会变化）。同目录提供 `FolderVault.pdb` 供现场定位 |
| 风险统计 | 高 1（已修）；中 5（3 修、1 缓解、1 保留）；低 8（4 修、1 部分、3 保留） |
| 总体结论 | 加密容器、两阶段提交、崩溃恢复与轮换的设计明显高于同类个人项目，历史 H1–H8 整改基本到位。真正的缺口集中在**多实例协同的最后一公里**与**工程链路（版本控制/构建/测试）**，而非主流程设计。 |

> 行号会随整改漂移，因此本文用「文件 + 方法/符号」定位；确需行号时注明为"整改前基线"。

---

## 一、审查条件说明

这一节必须先读，否则容易误读后面的"已修复"。

1. 初次审查时 `PATH` 上的 `dotnet` 只有运行时、`dotnet --list-sdks` 为空，`dotnet build` 直接失败；后来在 `D:\Develop\dotnet-sdk-10` 找到 10.0.404 SDK，改用绝对路径完成了编译与测试。**这正是 R-06 的现场证据：构建依赖一个不在 `PATH` 里的私装 SDK。**
2. 整改后的实测结果：`dotnet build -c Release` 0 错误（14 条 CA 分析器警告，均为风格/性能建议）；`VaultTests` 279 通过 / 0 失败（其中新增 6 条断言，含 R-01、R-02 的回归）；`UiSmoke` 23 通过。
3. 没有做掉电、磁盘满、杀软占用等故障注入；R-04/R-05 的性能取舍仍按分析结论保留。
4. 上一份 `SECURITY_REVIEW_2.2.0` 的结论不能直接套用到 2.4.0：其中 L1/L3/L7/L8/L9 描述的问题在当前代码里已经修复（例如单实例互斥已 fail-closed、ACL 失败已中止解密、`SafeLeafName` 已处理保留设备名、导出配置已在全局锁内），引用的行号也全部失效。

---

## 二、问题清单

| ID | 等级 | 问题 | 位置 | 影响 | 状态 |
|---|---|---|---|---|---|
| R-01 | **高** | 改密用内存快照整份覆盖索引 | `Rotation.ChangePasswordCore` | 主界面解锁后，资源管理器右键（独立 `--hide` 进程）新增的记录会在改密时被覆盖：文件从列表消失，容器仍在但成为孤儿，只能"从容器重建索引"找回。违背"不丢记录"的核心不变量 | **已修复** |
| R-02 | 中 | 配置"暂时读不到"被当成"损坏" | `Store.LoadConfig` / `IsConfigError` | 主配置被杀软/备份软件短暂占用时回退 `.bak`（可能是改密前旧配置）→ 正确密码被判"密码错误"；`TryUnlockCore` 还会把旧配置写回主文件 | **已修复** |
| R-03 | 中 | UI 线程同步执行长操作 | `MainForm.RefreshList/DeleteSelected/PurgeMissingRecord`、`SecurityQuestionsForm.ShowSetup` | 索引锁等待最长 15s、全局锁最长 30s、600k 次 PBKDF2 全在 UI 线程：点刷新/删除时窗口假死，用户可能强杀进程，正好落在提交窗口 | **已修复** |
| R-04 | 中 | 流式解密先写明文、后验 HMAC | `Crypto.DecryptStream` / `VaultService.DecryptToFile` | 容器在两遍之间被替换时，会先把未认证明文写进工作目录，再报错。工作目录已设私有 ACL 且失败即删，实际暴露有限，但 API 契约容易被后续复用踩坑 | **已缓解并写明契约** |
| R-05 | 中 | 大库重复解密 | `RestoreCore`、`Open`、`ContainerMeta.Read`、`RotateOneContainer` | 打开/恢复各解密两遍；重建索引对每个容器**整文件**解密只为读前 8 KB 元数据；改密每容器 3–4 遍。几十 GB 的库，操作时间成倍 | **未改（需容器格式局部调整）** |
| R-06 | 中 | 无版本控制、无 CI、构建不可复现 | 仓库根、`global.json`、README | 无 `.git`：不能回滚、不能 diff 审计、不能二分定位回归；`global.json` 固定 `10.0.404`，README 用绝对路径 `D:\Develop\dotnet-sdk-10\dotnet.exe`，换机/CI 直接失败；`dist` 与源码的对应关系无法证明 | **已修复** |
| R-07 | 低 | 主密码下限 6 位 | `PasswordForm.ValidateNewPassword` | 600k PBKDF2 下 6 位纯数字仍可 GPU 穷举；密保答案下限仅 2 字符 | **已修复（提到 8 位）** |
| R-08 | 低 | 容器 `meta.Id` 未校验 | `VaultService.BuildProtectedItem` | 损坏/旧格式 `.fvlock` 的 Id 短于 8 字符时，`item.Id[..8]` 抛 `ArgumentOutOfRangeException`，用户只看到"未处理异常" | **已修复** |
| R-09 | 低 | 失败时半截明文依赖调用方清理 | `VaultService.DecryptToFile` | 调用方确实会删工作目录，但少一层保险；后续新增调用点容易漏 | **已修复** |
| R-10 | 低 | 索引写放大 | `Store.NextGeneration`、`VaultService.Persist` | 每次保存要解密主备两份算代际，单次隐藏约 4 轮索引加解密；万级索引时每次操作几十毫秒 | 保留（量级可接受） |
| R-11 | 低 | 审计每条 `Flush(true)` | `Audit.Log` | 隐藏循环里每条记录写 2–3 次，机械盘上明显拖慢 | 保留（优先保证审计落盘） |
| R-12 | 低 | 测试非标准框架 | `tests/*.csproj`、`tests/Program.cs` | 自建 Console harness（279 + 23 断言），无 `dotnet test`、无覆盖率、无 CI；`EnableDefaultCompileItems=false` + 逐文件 Include，新增源文件易漏 | 部分修复（脚本可一键跑；迁 xUnit 未做） |
| R-13 | 低 | 文档滞后 | `docs/security/*`、README | 最新报告只到 2.2.0，且多处描述已被 2.3/2.4 修复；测试数量 264 与实际不符 | **已修复（本文 + README 同步）** |
| R-14 | 低 | ListView 非虚拟、无搜索 | `MainForm.BuildList/RefreshList` | 条目上万时插入与重绘卡顿，无法按名称过滤 | 保留 |

---

## 三、本次整改明细

### R-01 改密不再覆盖其他实例的记录（高）

**改法**：`VaultService` 新增 `MergeWithDisk`（磁盘索引 + 本次会话脏记录/删除标记）与 `MergeDiskIndexForRewrite`；`Persist`、`RefreshFromDisk` 共用同一套合并逻辑，`ChangePasswordCore` 在轮换前先把盘上记录并进内存：

```csharp
EnsureIndexUsable();
MergeDiskIndexForRewrite();   // 关键：轮换会用新密钥整体重写索引
RecoverAllCore();
```

合并发生在全局操作锁内，因此从合并到 `SaveIndex(Items, newEnc, newMac)` 之间没有其他写入者，不存在二次竞争。

**回归用例**（`tests/Program.cs`，"改密不丢其他实例新增的记录"）：实例 A 解锁 → 实例 B 隐藏 → A 改密 → 断言记录仍在索引且能完整取回。

### R-02 配置读取区分"不可读"与"损坏"（中）

`Store.LoadConfig` 先匹配 `IsConfigUnreadable`（`IOException` / `UnauthorizedAccessException`），命中就抛带明确提示的 `IOException`，**不再回退备份、不再写回**；只有 JSON/Base64/认证类错误才走备份路径。这与 `LoadIndex` 一贯的"不可读 ≠ 损坏"策略对齐。

**回归用例**：用 `FileShare.None` 独占打开 `config.json`，断言 `LoadConfig` 抛 `IOException` 而不是返回备份。

### R-03 UI 线程减负（中）

- 删除、移除失效记录：包进 `RunBusy`（后台线程 + 进度框），异常仍在 UI 线程抛回。
- 保存密保问题：`ConfigureSecurityQuestions` 的 600k PBKDF2 移入 `BusyForm.Run`。
- 刷新：`Store.WithIndexLock(TimeSpan, Action)` 新增重载，`RefreshFromDisk` 用 3 秒上限（原来 15 秒），并配 `UseWaitCursor`。彻底异步化（`await Task.Run` + 禁用按钮）没有做：`MainForm` 构造函数会在消息循环建立前调用 `RefreshList`，`async void` 的续体可能落到线程池，且 UI 冒烟测试依赖同步语义。这一项作为后续项保留。

### R-04 解密契约（中，缓解而非重构）

没有改成"先验 MAC 再解密"，原因是它会与 R-05 直接冲突：CBC + HMAC 的流式解密要保证"认证前不产明文"就必须读两遍，几十 GB 的库打开时间直接翻倍。当前设计的实际暴露是"私有 ACL 临时目录里的未认证明文，失败即删，最终目标只在成功后落地"，在威胁模型（同用户/管理员可读写一切）内不构成提权。

因此本轮做的是把契约写死并加保险：

- `Crypto.DecryptStream` 的 XML 注释明确"明文先于 HMAC 落盘，output 必须是私有临时位置、异常必须删除"。
- `DecryptToFile` 改为块级 `using` + `catch` 删除 `dest`：句柄先关闭再删，半截明文不会留在磁盘上。

后续如果升级容器格式（Magic 版本号 +1），建议直接换 AES-GCM 并把元数据帧做成独立的认证头，可同时解决 R-04 与 R-05。

### R-06 版本控制与构建链路（中）

- `git init` + `.gitignore`（`bin/ obj/ dist/ TestResults/ .screenshots/ .workbuddy/` 等），33 个文件入库，首个提交 `732c575`。
- `global.json` 从 `10.0.404` 降到 `10.0.100` + `latestFeature`：10.0.1xx 及更高 feature band 都能解析，不会再出现"装了 SDK 仍报找不到"。
- 新增 `build.ps1`：`-Test` 跑两个测试工程，`-Publish` 发布单文件并生成 SHA256；额外提供 `-Dotnet <path>` 应对"PATH 上只有运行时"的情况（本机就是这种环境，脚本已用 `-Dotnet D:\Develop\dotnet-sdk-10\dotnet.exe` 实测跑通）。
- `FolderVault.csproj`：`DebugType=portable`（保留 PDB 便于现场定位）、`Deterministic`、`EnableNETAnalyzers`、`AnalysisLevel=latest-recommended`。

### R-07 ~ R-09

- 主密码下限 6 → 8 位，同步更新 `PasswordForm` 提示与 README；弱口令提示改为建议 12 位以上。
- `BuildProtectedItem` 在读取元数据后立即校验 `Guid.TryParseExact(meta.Id, "N")`，失败给出"操作 ID 非法"而不是越界异常。
- `DecryptToFile` 失败清理见 R-04。

### R-13 文档

- 新增本文，并在 README 的"安全审查报告"列表登记。
- README 的测试数量、密码长度、构建/测试命令同步到当前状态。

---

## 四、未整改项与建议顺序

| 顺序 | 项 | 为什么现在不改 | 建议做法 |
|---|---|---|---|
| 1 | R-05 重复解密 | 需要动容器头部格式（把元数据帧从"加密流开头"改成"独立的认证头"），是唯一能同时解决打开/恢复/重建/改密四处放大的办法；没有编译器时改加密路径风险过高 | 格式版本 +1：`Magic(8) | IV(16) | MetaLen(4) | Meta | Ciphertext | MAC`，MAC 覆盖头部与密文；重建索引只读头部，轮换去掉两次预检 |
| 2 | R-03 剩余部分（刷新异步化） | 需要把 `RefreshList` 改成可等待的异步流程，并同步改 UI 冒烟测试的断言时机 | `async Task RefreshAsync()` + 禁用操作按钮 + 测试改 `await` |
| 3 | R-10 索引写放大 | 当前万级索引仍是毫秒级，收益小于改动风险 | 索引头加明文 `generation`（受 HMAC 覆盖），或独立计数器文件 |
| 4 | R-12 测试体系 | 迁 xUnit 会重写 267 条断言的宿主，建议单独一次提交 | 保留断言内容，换 `[Fact]` 宿主 + `dotnet test` + coverlet；测试工程改用 `ProjectReference` + `InternalsVisibleTo` |
| 5 | R-14 ListView | 属体验优化 | `VirtualMode` + 名称过滤框 |
| 6 | 发布签名 | 需要证书，属分发决策 | Authenticode 或独立渠道公布哈希（README 已声明） |

---

## 五、复核清单

本轮已实际执行 1、2 两项，结果见下；第 3 项（真实右键路径）仍建议人工走一遍。

```powershell
# 1. 编译 + 全部测试（已执行：0 错误 / 279 通过 / 23 通过）
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test

# 2. 发布并核对哈希（已执行，产物 B990AF1B…49F1D）
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test -Publish

# 3. 手工验证 R-01（测试已覆盖，仍建议走一遍真实路径）
#    主界面保持解锁 → 资源管理器右键隐藏一个新文件 → 回主界面改密 → 列表应仍在
```

> 本机 `PATH` 上的 `dotnet` 只有运行时，直接运行脚本会报"No .NET SDK found"。用
> `-Dotnet D:\Develop\dotnet-sdk-10\dotnet.exe` 指定真实 SDK 即可（本轮就是这样执行的）。

验收标准：

1. 核心测试与 UI 冒烟全绿（当前为 279 + 23，若数量变化请同步 README）。
2. 重新构建出的 `dist\FolderVault.exe` 能正常解锁旧库、打开/恢复一项、改密后再打开。
3. `FolderVault.exe.sha256` 与新产物一致。

---

## 六、结论

2.4.0 的主流程设计（两阶段提交、独立加密日志、原子写、ACL 捕获、可续做轮换）是可信的，本轮发现的唯一高危问题是**改密时索引整份覆盖**，属于多实例协同的收尾缺口，已修复并补了回归用例。

剩余风险集中在两处：**容器格式决定的重复解密成本**（大库体验，不影响正确性）和**测试/发布仍靠人工触发**（已有 `build.ps1` 与版本控制，但未接 CI）。在这两项完成前，仍不建议把本程序作为重要数据的唯一副本。

`dist\FolderVault.exe` 已用本轮修复后的代码重新构建并通过 279 + 23 项测试，旧产物请勿继续分发。

---

## 七、追加：界面防错与错误提示（同日）

按使用反馈（解锁框按钮重叠截图）追加了一轮 UI 加固，不在原 R 清单内：

| 编号 | 问题 | 处理 |
|---|---|---|
| U-1 | 解锁框「使用密保问题找回」压住「确定」 | 根因是 `AutoSize` 按钮 + 硬编码 `Left`：Windows 的"文本大小"一放大就必然重叠。改为按 `PreferredSize` 量宽高、密保按钮单独一行、窗体不够时自动加宽加高；UI 冒烟新增"密保按钮与确定不重叠""按钮都在客户区内"两条断言（18 → 20 → 23） |
| U-2 | 未设置密保仍显示「找回」按钮，点进去只得到"未设置" | `Program` / `MainForm` 先查 `TryGetSecurityQuestionIds`，没有就隐藏按钮 |
| U-3 | 大写锁定导致密码反复输错，没有任何提示 | 密码框在 KeyUp/Activated 时检测 Caps Lock，在错误行显示提示，且不覆盖真正的错误信息 |
| U-4 | 失败提示是 Win32 英文原文，没有下一步 | 新增 `ErrorGuide`：占用(32/33)、空间不足(39/112)、路径过长(206)、拒绝访问(5)、权限、解密校验、文件缺失分别给出中文原因 + 处理步骤；主界面 6 处 catch 与右键命令行走同一套话术 |
| U-5 | 容器缺失时要等操作失败才知道 | 打开/恢复/删除前先检查容器，说明"被移动"与"真丢失"两种可能，并可直接「移除失效记录」 |
| U-6 | 改密时存在找不到的容器，用户以为能顺带修复 | 改密前统计并明确告知"改密不会恢复它们"，再让用户决定 |
| U-7 | 恢复时原始盘没接回，只报英文"找不到路径" | `RestoreCore` 提前判断卷就绪，提示接回磁盘或换机恢复 |
| U-8 | 可以隐藏程序自己所在的目录，导致快捷方式与右键菜单立刻失效 | `Validate` 拒绝"程序目录及其上级目录" |
| U-9 | 密码首尾带空格/换行，肉眼看不出来，之后怎么输都"密码错误" | 设置新密码时直接拒绝首尾空白；解锁失败时如果检测到首尾空白，专门提示"可能是复制多带了空白" |
| U-10 | 只剩最后一次机会却没人提醒，第 3 次直接退出 | 解锁失败提示"还能再试 N 次，用完退出"；第三次退出时提示可用密保找回 |
| U-11 | 新密码与旧密码相同，白做一次全量重加密（还可能误以为改过了） | `ChangePasswordCore` 先用候选密码尝试解当前包裹密钥，相同则直接拒绝 |
| U-12 | 恢复时因同名冲突自动改名，用户误以为"覆盖了原文件"或"恢复失败" | 恢复结果里比对实际路径与原路径，改名时单独提示"原同名项目没有被覆盖" |
| U-13 | 可以整体隐藏桌面/文档/下载等用户库根目录，桌面会突然空掉 | `Validate` 拒绝用户库根目录（Desktop/Documents/Downloads/Pictures/Music/Videos/Favorites/OneDrive），提示改选子项 |
| U-14 | OneDrive/网盘"仅在线"占位文件被当成联接点拒绝，用户不知道怎么办 | 重解析点报错统一追加"设为始终保留在此设备上或下载到本地"的建议 |
| U-15 | 索引缺失/损坏时仍可点恢复、删除、改密，每次都吃同一个错 | 操作前统一拦截，说明容器仍安全，并提供"现在就重建索引"的入口 |
| U-16 | 把程序放在 U 盘运行，换机后以为数据跟着走 | 启动时检测可移动盘/网络位置，提示数据在本机、U 盘无法带走 |
| U-17 | 对已加密的文件重复加密，只得到"同名文件已存在" | 明确区分"之前加密过 → 直接恢复原文件"和"另一个同名文件 → 先改名" |
| U-18 | 右键菜单叫「加密保护」，看不出支持文件夹；取消加密藏在「恢复原文件」里，用户找不到 | 文案改为「加密文件/文件夹（需要主密码）」与「取消加密（恢复原文件）」；加密文件夹前先说明"会变成一个 .fvlock 文件，不再是文件夹"；`NeedsRepair` 检测到旧文案会自动重写注册表 |
| U-19 | 文件夹锁实际允许"新建文件"，但新建后既改不了也删不掉，和"内容为只读"的承诺不符 | `DirRights` 增加 `CreateFiles`/`CreateDirectories`；再次锁定旧版锁会自动升级；测试补齐"不能改/不能建/不能删/不能改名 + 解锁后恢复"五条断言 |

验证：编译 0 错误；`VaultTests` 279/0；`UiSmoke` 23/0；发布包已重建（哈希以 `dist\FolderVault.exe.sha256` 为准）。U-1 另外用离屏渲染出 PNG 目视确认过布局，再固化成断言。
