# 13. 复用 ROLA 现有实现

ROLA（RorolalaVCS）是我们自己的项目，采用 **MIT** 许可。本章把 ChatProtocol 中**已经很成熟、可以直接拿来用**的部分映射到 ROLA 的具体源码，供实现方照抄或直接链接。

> 约定：本章所有路径都**相对于 ROLA 项目根**（同一台机器上的 `rorolala-vcs` 目录）。它们不是 ChatProtocol 仓库里的文件。

## 13.1 复用分级

| 级别 | 含义 |
|---|---|
| **A 直接复用** | 逻辑/结构可原样复制或链接，语义一致 |
| **B 复用设计** | 规则或分层照搬，但数据类型/编码需要适配 |
| **C 仅参考** | 不直接使用，借思路 |
| **D 需新实现** | ROLA 里没有，ChatProtocol 必须自己做 |

## 13.2 总表

| ChatProtocol 章节 | ROLA 路径 | 级别 | 说明 |
|---|---|---|---|
| 02.3 / 08 帧 | `modules/protocol/src/frame.rs` | A | `u32 BE 长度 + 字节`；`MAX_FRAME = 16 MiB`；`write_frame(parts)` 零拷贝；`read_frame_into` 追加 |
| 02.4 / 08 同步交换 | `modules/protocol/src/sync.rs`、`sync_mut.rs`、`context.rs` | B | 在通道上按帧交换、带上下文的双端执行 |
| 06 / 07 能力协商 | `modules/protocol/src/capability.rs` | A | `Supported` / `Chosen` / `select()`，纯对称选择 |
| 03 / 05 操作版本 | `modules/protocol/src/action.rs` | B | `ID + API + VERSION` 的版本模型 |
| 03 载荷编码 | `modules/protocol/src/encode.rs` | D | ROLA 用 `bincode2`；本协议为哈希必须 JSON + JCS |
| 02 地址与绑定选择 | `modules/protocol/src/address.rs` | B | 地址 → 具体链路 |
| 11 身份/账户 | `modules/auth/src/account.rs`、`member.rs`、`key.rs` | A（模型） | account = 私钥文件、身份靠公钥；换加密套件即可 |
| 11 密钥查找/规则 | `modules/auth/src/locate.rs`、`rule.rs` | A | 按作用域查找密钥、规则收窄 |
| 10 安全通道/握手 | `modules/auth/src/channel.rs` | B | 签名握手 → `SecureStream`；需替换为混合 PQ 套件 |
| 08 / 09 / 12 传输 | `modules/daemon/src/transport.rs` | A（设计） | 地址决定 TCP 或 **spawn 子进程走 stdio**；上层只见 `Socket` |
| 07 / 12 服务端多租户 | `modules/daemon/src/registry.rs`、`namespaces.rs`、`begin.rs`、`preference.rs`、`preference_schema.rs` | B | 命名空间注册、会话建立、按 schema 校验的偏好 |
| 12.10 嵌入 / FFI | `app/ffi/src/lib.rs`、`app/ffi/README.md`、`utils/lazyffi/`、`utils/lazyffi-core/`、`utils/lazyffi-macros/` | A | `cdylib + staticlib`、`#[lazyffi]` 导出、自动生成 C 头 |
| 12.10 C# 绑定 | `modules/rola-sharp/README.md`、`modules/rola-sharp/RorolalaBinding.cs`、`modules/rola-sharp/Interfaces.cs` | A | 自动生成 `[DllImport]` 面 + 手写 OOP 包装 |
| 12.9 本地句柄 | `modules/desktop-pty/src/lib.rs`、`modules/desktop-pty/src/pty.rs` | B | 把进程/IO 句柄跨 C ABI 暴露（read/write/resize/close） |
| 12 共享管道多租户 | —— | D | ROLA 仅 TCP + 子进程 stdio，**没有** Unix socket / 命名管道 |

## 13.3 逐项说明

### 帧编解码 —— `modules/protocol/src/frame.rs`（A）

可直接复用的部分：

- 帧 = 4 字节大端长度 + 字节，`MAX_FRAME = 16 * 1024 * 1024`，与本规范 [02.3](./02-architecture.md) 的默认值一致。
- `write_frame(parts)` 把多段合并成一帧、不先拼接缓冲；`read_frame_into` 把内容追加到调用方缓冲区。两处都避免多余拷贝。
- 超长帧在读取前就拒绝，截断帧报 `UnexpectedEof`，与 [08.2](./08-binding-tcp.md)/[08.10](./08-binding-tcp.md) 一致。

**唯一差异**：帧里装的是 `bincode2` 编码的值（见 `modules/protocol/src/encode.rs`），而本协议要求载荷为 JSON + JCS（[06.4](./06-extension-types.md)）。所以**复用帧层，不复用载荷编码**。

### 能力协商 —— `modules/protocol/src/capability.rs`（A）

`Supported` / `Chosen` / `select` 与 [07](./07-capabilities.md) 的目标一致，可直接照搬规则：

- `protocol = min(ours.protocol, theirs.protocol)`；
- 每个 API 取“双方都支持、且 ≤ 共同协议”的最高版本；
- `select(a, b) == select(b, a)`，两端各算一次即可，不需要额外的协商往返；
- 无交集即失败（`NoCommonVersion`）。

建议把 [07](./07-capabilities.md) 的“服务端求交并下发 effective”改为“两端各自 `select`，`welcome` 仅回显结果做一致性校验”。

### 身份与账户 —— `modules/auth/src/account.rs`、`member.rs`、`key.rs`（A，模型）

与 [11](./11-identity.md) 的模型完全一致：**account 就是私钥，身份由公钥认定**。

- `modules/auth/src/account.rs`：account 指向 `.pem` 私钥文件，`get_pub_key()` 给出对外身份；
- `modules/auth/src/member.rs`：member 是公钥文件，即“对端是谁”；
- `modules/auth/src/key.rs`：PEM 读写与签名/验签。

**替换点**：ROLA 用经典签名（PEM 的 `SigningKey`/`PublicKey`）；本规范要求 `Ed25519 + ML-DSA-65` 混合（[10.4](./10-security.md)）。复用密钥文件组织、查找与 pinning 逻辑，换掉算法即可。

### 密钥查找与规则 —— `modules/auth/src/locate.rs`、`rule.rs`（A）

按作用域（Workspace / Vault / 用户）查找密钥、用规则收窄搜索。可对应 [12.6](./12-local-agent.md) 的本地密钥定位：Agent 在用户目录下定位身份与设备密钥时可直接照搬这套“作用域 + 规则”的结构。

### 安全通道与握手 —— `modules/auth/src/channel.rs`（B）

提供了“签名握手 → `SecureStream` → 在加密通道上跑统一帧协议”的完整骨架，与 [10](./10-security.md) 的结构一致。可复用其**分层**（握手 / 通道 / 帧），但加密套件必须替换为混合 PQ（X25519 + ML-KEM-768、XChaCha20-Poly1305）。

### 传输选择 —— `modules/daemon/src/transport.rs`（A，设计）

**这是 [12](./12-local-agent.md) 最该直接借用的一段**：

- 地址决定链路：`Link::Daemon` → TCP；`Link::Ssh` → spawn `ssh` 子进程，走它的 stdin/stdout；
- 统一为 `Box<dyn Socket>`，**上层从不询问是哪一种**；
- 连“登录脚本往 stdout 打印会污染协议”这类错误都在此处理。

对应到本协议：

- 后端绑定：TCP/WS → 直接对应 `Link::Daemon`；
- 本地绑定：`chatproto agent` → 可先按 `Link::Ssh` 的方式，**app spawn 子进程、走 stdio**；
- 若将来要“多客户端共享一条管道”，ROLA 没有对应实现，见 13.4。

### 服务端多租户 —— `modules/daemon/src/registry.rs`、`namespaces.rs`、`begin.rs`、`preference*.rs`（B）

ROLA 的 daemon 是“一机一守护、按命名空间注册多个 Vault”，与本规范 [12](./12-local-agent.md) 的“一个 Agent 服务多个租户”高度同构。可借鉴：

- `registry.rs` / `namespaces.rs`：命名空间到资源的映射（对应 tenant/account 到数据的映射）；
- `begin.rs`：连接建立与版本协商的入口；
- `preference.rs` + `preference_schema.rs`：带 schema 校验的持久化偏好（对应 Agent 配置）。

### FFI 工具链 —— `app/ffi/` + `utils/lazyffi*/` + `modules/rola-sharp/`（A）

这正是 [12.10](./12-local-agent.md) “服务端做成库、宿主直接内存调用”的现成落地：

- `app/ffi/src/lib.rs`：聚合成 `cdylib` + `staticlib`，把各 crate 的 `#[unsafe(no_mangle)]` 符号汇总成 `librorolala`；
- `utils/lazyffi/`、`utils/lazyffi-core/`、`utils/lazyffi-macros/`：`#[lazyffi]` 宏，自动生成 FFI 转换与导出；
- `app/ffi/README.md`：说明 C 头由根 `build.rs` 生成到 `ffi_bindings/`；
- `modules/rola-sharp/RorolalaBinding.cs`：由 `rorolala-dev-rsharp-bindgen` 从 C 头自动生成的 `[DllImport]` 面；
- `modules/rola-sharp/Interfaces.cs`：手写的 OOP 包装层（生成面是 `internal`，对外是包装）。

如果 ChatProtocol 的核心/服务端用 Rust 实现，这套工具链可**原样搬用**：Rust 出 `cdylib`，C#/C/其他语言按同一套 bindgen 生成绑定。

### 本地句柄 —— `modules/desktop-pty/src/lib.rs`、`src/pty.rs`（B）

把“进程 + 一对管道”通过 C ABI 暴露为 read/write/resize/close 的句柄。可参考它把**本地连接句柄**跨 FFI 暴露的形状（尤其当宿主语言不是 Rust 时）。

## 13.4 明确没有的：本地共享管道

ROLA 的本地承载只有 **TCP** 和 **子进程 stdio**，没有 Unix domain socket 或 Windows 命名管道。

因此 [12.3](./12-local-agent.md) 的“多客户端共享一条管道”属于**新实现**，需要自己处理：

- 端点路径与权限（Unix `0700` / Windows 管道 ACL）；
- 令牌与 `SO_PEERCRED` / 管道客户端身份；
- 单例与生命周期。

可复用的是**帧、握手、能力协商**（A/B 级），不复用的是**本地 socket 本身**。

## 13.5 需要替换/注意的差异

| 方面 | ROLA | ChatProtocol |
|---|---|---|
| 载荷编码 | `bincode2`（`modules/protocol/src/encode.rs`） | JSON + JCS（哈希/签名需要） |
| 签名套件 | PEM `SigningKey`/`PublicKey` | `Ed25519 + ML-DSA-65` |
| 加密通道 | `SecureStream`（经典） | 混合 PQ（X25519 + ML-KEM-768） |
| 本地共享 IPC | 无（仅 TCP / stdio） | 需新增 Unix socket / 命名管道 |

## 13.6 许可

ROLA 以 **MIT** 发布（见 ROLA 根的 `LICENSE`）。复制源码时保留其版权与许可声明即可。
