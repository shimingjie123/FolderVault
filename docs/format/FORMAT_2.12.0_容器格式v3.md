# 容器格式 v3（2.12.0，A-01）

## 为什么改

v2 的布局是 `Magic(8) + IV(16) + CBC(元数据帧 + 内容) + HMAC(32)`。元数据帧虽然在明文流最前面，但要拿到它必须先解密整份容器，因为 HMAC 只认整条流。后果：

- 重建索引要把保险箱里所有容器从头读到尾。500 GB 就是读 500 GB。
- 改密预检、扫 `.fvlock` 台账同样要整份解密。
- 解密时 HMAC 还没验完就往输出写明文（v2 的 Encrypt-then-MAC 单遍实现）。

v3 只解决"读元数据"这一件事：**元数据独立认证、放在尾部；内容分块 AEAD**。

## 布局

```
偏移 0
┌──────────────────────────────────────────────┐
│ Header 48B                                   │
│   0..7   Magic = "FVLT" + 0x03               │
│   8      Alg = 1 (AES-256-GCM)               │
│   9      Flags = 0                           │
│   10..11 保留                                │
│   12..15 ChunkSize (uint LE, 1 MiB)          │
│   16..23 NoncePrefix (8B 随机)               │
│   24..47 保留（0）                           │
├──────────────────────────────────────────────┤
│ Chunk 0   ciphertext + 16B tag               │
│ Chunk 1   …                                  │
│ …                                            │
├──────────────────────────────────────────────┤
│ Meta      frame 的密文 + 16B tag             │
├──────────────────────────────────────────────┤
│ Footer 100B                                  │
│   0..7   "FV3F" + 4 个 0 字节                │
│   8..15  MetaOffset (long LE)                │
│   16..19 MetaLen (int LE)                    │
│   20..27 ChunkCount (long LE)                │
│   28..35 PlainLength (long LE)               │
│   36..67 PayloadHash (32B)                   │
│   68..99 FullHash (32B)                      │
└──────────────────────────────────────────────┘
```

- `frame` 就是 v2 的"4 字节长度 + JSON"元数据帧，原样加密进 Meta 块。
- 每个 chunk 的明文长度 = `min(ChunkSize, PlainLength - 已读)`；除最后一块外都是 1 MiB，不需要额外长度字段。

## 密钥与 Nonce

- AEAD 密钥：`HKDF-SHA256(ikm = EncKey || MacKey, info = "FolderVault/container/v3/aead", 32B)`。
  两把密钥都参与派生，只拿到其中一把不能解密 v3 容器；也避免把 AES-CBC 的密钥直接复用到 AES-GCM。
- 分块 nonce：`NoncePrefix(8B) || 序号(uint32 LE)`，序号从 0 开始。
- 元数据 nonce：`NoncePrefix(8B) || 0xFFFFFFFF`，不会与分块序号碰撞（分块上限 2^32-2）。
- 每个容器写入时生成新的随机 `NoncePrefix`；同一密钥下 nonce 不重复。

## AAD 与绑定

| 对象 | AAD |
| --- | --- |
| 分块 i | `Header(48) || i(uint32 LE)` |
| 元数据 | `Header(48) || Footer(100) || "FV3META"` |

因此：

- 改头部（算法、块大小、前缀）→ 分块与元数据都验不过。
- 调换分块顺序、跨容器拼接 → 序号/头前缀不同，验不过。
- 改尾部（长度、偏移、哈希）→ 元数据 tag 验不过。
- 删掉中间分块并挪动元数据 → 尾部结构自检 + 元数据 tag 都过不了。

## 读取路径

1. **只读头部**（`ContainerMeta.ReadBest` → `ContainerV3.TryReadHeader`）：
   读 48B 头、seek 到尾部读 100B、解密几 KB 元数据。校验：
   - 尾部魔数、字段范围；
   - `ChunkCount == ceil(PlainLength / ChunkSize)`；
   - `MetaOffset == 48 + PlainLength + ChunkCount*16`；
   - 元数据 GCM tag。
   返回 `Meta + FullHash + PayloadHash`，**不读任何内容块**。重建索引、扫描台账、改密预检走这条。
2. **完整解密**（`Crypto.DecryptStream` 自动分派）：
   同样先读元数据，然后按块 GCM 解密：每块验签通过才写 output；最后核对 `input.Position == MetaOffset`，
   并比对运行时计算的 `FullHash` / `PayloadHash` 与尾部记录。输出形状仍是"元数据帧 + 内容"，
   所有 v2 调用方（`FrameStripStream`、哈希核对、目录 tar 解包、崩溃恢复）不需要改。

## 哈希口径（与 v2 完全一致）

- `FullHash = SHA256(元数据帧 + 内容)` —— 索引里的 `Sha256`。
- `PayloadHash = SHA256(内容)` —— 索引里的 `PayloadSha256`（目录仍存空串）。

写入时先 `shaFull.Append(frame)`，再逐块更新 `shaFull`/`shaPayload`；读取时按同样顺序计算。因此：

- 索引里的旧哈希不用迁移；
- 改密把 v2 重写成 v3 后，`FullHash` 不变，旧记录照常通过校验（测试里专门断言了这一点）。

## 兼容与迁移

- 新容器一律 v3。
- 读取按魔数第 5 字节分派：`0x02` 走 v2，`0x03` 走 v3。v2 容器无需转换即可继续使用。
- 改密轮换：读旧容器（v2 或 v3）→ 解出"帧 + 内容" → 以 v3 重写 → 完整解密验收 → 原子替换。
- 尚未改密的旧容器，重建/预检仍要全量读取；这是迁移前的唯一性能回退。

## 边界与代价

- 分块 1 MiB：每块 16B tag。500 GB ≈ 51 万块 ≈ 8 MB 额外开销（0.0016%）。
- 单容器明文上限受 32 位块序号限制（约 4 PB），个人场景不构成约束。
- 元数据上限沿用 8 MiB（`ContainerMeta.MaxMetaBytes`）。
- 解密需要可 seek 的输入（`FileStream` / `MemoryStream`）；当前所有调用方都满足。非 seekable 流会直接报"容器文件已损坏"。
- 写入需要可顺序写、可 `Position` 的流；容器写入都是 `FileStream`。

## 测试覆盖（`tests/Program.cs · TestContainerV3`）

- 新容器魔数、头部读取与全量读取的 `FullHash` / `PayloadHash` 一致、3 MB 多分块内容一致。
- 内容区翻转 1 字节：头部读取仍成功，全量读取必须失败（证明"只读头部"确实没碰内容）。
- 尾部翻转 1 字节：头部读取必须失败（证明尾部在元数据 AAD 内）。
- 修复容器后可正常还原，内容逐字节一致。
- v2 容器仍是 v2 魔数，`ReadBest` 回退全量读取。
- v2 → v3 重写后 `FullHash` 保持不变（改密迁移的核心不变量）。
