# 12. 本地代理与嵌入

本章定义 ChatProtocol 的两种**非网络承载**：

- **客户端侧：本地代理（Local Agent）** —— 一个进程，持有身份、密钥与个人数据，多个客户端通过 IPC 共享。
- **服务端侧：嵌入库（Embedding）** —— 一个库，链接进宿主进程，直接内存调用。

二者是**非对称**的，这是刻意的：秘密需要进程边界保护，吞吐需要省掉进程边界。

## 12.1 定位

```mermaid
graph LR
    App[客户端 App<br/>UI] -->|前端绑定: IPC| Agent[Local Agent<br/>身份/密钥/个人数据]
    Agent -->|后端绑定: TCP/WS| Net[网络]
    Net -->|后端绑定| Lib[ChatProtocol 服务端库]
    Lib -->|前端绑定: 内存调用| Host[服务端宿主<br/>业务]
```

- **前端绑定**：应用与协议引擎之间的边。客户端用 IPC 实现，服务端用进程内函数调用实现。
- **后端绑定**：协议引擎与对端之间的边。二者都用网络绑定（[08](./08-binding-tcp.md)/[09](./09-binding-ws-http.md)）。
- 本章的 IPC 承载仍然是“字节流 + 帧”，帧定义与 [02](./02-architecture.md) 完全一致。

## 12.2 术语

- **Agent（本地代理）**：客户端侧常驻的协议引擎进程，持有该机器上的身份、密钥、个人数据与连接状态。
- **Account（账户/身份）**：一个公钥身份，见 [11](./11-identity.md)。绝对名称是公钥指纹 `actor`。
- **Tenant（租户）**：一个接入 Agent 的**客户端应用实例**（如 `mycli`、`tui`、`web-bridge`）。
- **Grant（授权）**：`tenant → account` 的访问许可，带作用域（scopes）。
- **Local binding（本地绑定）**：Agent 暴露给租户的 IPC 承载。
- **Embedding API（嵌入接口）**：服务端库暴露给宿主的进程内接口。

> 关键区分：**account 是“谁”，tenant 是“哪个 App”**。多个 tenant 可以共用一条管道；一个 tenant 可以被授权访问一个或多个 account。

## 12.3 端点与单例

- Agent MUST 绑定一个**每用户唯一**的端点：
  - Unix：`$XDG_RUNTIME_DIR/chatproto/agent.sock`，回退 `~/.local/share/chatproto/agent.sock`；
  - Windows：`\\.\pipe\chatproto-<user SID>`。
- **绑定成功即单例**：端点被占用说明已有 Agent 在运行，新进程 MUST 退出或转为连接方。
- 端点所在目录 MUST 仅当前用户可访问（Unix `0700`）。

Agent 在绑定成功后 MAY 写入 **agent 描述文件**（同目录 `agent.json`），退出时删除：

```json
{
  "v": 1,
  "endpoint": "...",
  "pid": 12345,
  "protocol": 1,
  "started_at": 1730000000000
}
```

客户端可以据此发现端点；也 MAY 直接按固定规则连接而不读该文件。

## 12.4 帧承载

- 本地绑定是**任意可靠、有序的字节流**，帧格式沿用 [02.3](./02-architecture.md)：
  `u32 大端长度 + UTF-8 JSON`。
- 不启用 TLS（进程间）；安全依赖 OS 文件权限 + 令牌 + 对端凭据（见 12.6）。
- `limits.max_frame_bytes` / `max_body_bytes` 由 Agent 在 `welcome` 中给出。

> **实现参考（ROLA，MIT）**：stdin/stdout 承载可照 `modules/daemon/src/transport.rs`（地址决定 TCP 或 spawn 子进程走 stdio，上层只见 `Box<dyn Socket>`）；帧读写见 `modules/protocol/src/frame.rs`。详见 [13.3](./13-reuse-rola.md)。

## 12.5 握手

每条 IPC 连接在握手前只处理 `hello` / `welcome` / `error`。

```json
// App -> Agent
{
  "v": 1,
  "kind": "hello",
  "tenant": {
    "id": "mycli",
    "name": "My CLI",
    "version": "0.3.0"
  },
  "token": "<本地令牌>",
  "accounts": ["ad1_9f3c..."],
  "capabilities": {/* 该租户支持的类型/特性 */},
  "resume": { "session": "…", "cursors": { "c_1": 42 } }
}
```

```json
// Agent -> App
{
  "v": 1,
  "kind": "welcome",
  "session": "a_7f21",
  "tenant": "mycli",
  "agent": { "version": "1.0.0", "protocol": 1 },
  "grants": [
    { "account": "ad1_9f3c...", "scopes": ["read", "send", "control"] }
  ],
  "capabilities": {/* 生效能力 */},
  "limits": { "max_frame_bytes": 16777216, "max_body_bytes": 65536 }
}
```

规则：

- `tenant` 与 `token` 必填。缺失或令牌不匹配 MUST 返回 `error: local_unauthenticated` 并关闭。
- 请求的 `accounts` 必须落在 `grants` 内；越权账户 MUST 被拒绝或从生效集合中剔除。
- 一个连接**只绑定一个 tenant**；多租户通过开多条连接实现。
- `resume` 语义与网络绑定一致（见 [08.6](./08-binding-tcp.md)）。

## 12.6 认证与本地安全

- **令牌**：Agent 生成一个每用户令牌，存于仅当前用户可读的文件（Unix `0600`；Windows 用户目录）。客户端读取并放入 `hello.token`。
- **对端凭据**：平台允许时，Agent SHOULD 额外校验连接方身份（Unix `SO_PEERCRED`；Windows 管道客户端令牌 / 命名管道 ACL）。
- **威胁模型**：同一 OS 用户下的进程之间隔离有限。本规范**不承诺**防御“同用户恶意程序”——它只能保证跨用户隔离与“密钥不离开 Agent 进程”。
- Agent MUST NOT 通过回环 TCP 暴露本地绑定，除非另有强认证；默认只用管道 / Unix 套接字。

## 12.7 租户与授权

- Tenant 首次连接时**没有默认授权**。Agent 通过授权策略决定是否授予：
  - 策略由 Agent 实现（配置文件、系统凭据库、或交给一个“同意提供方”）；
  - 协议只定义请求/结果帧。
- 授权相关帧使用 `kind: "local"`：

```json
{ "v": 1, "kind": "local", "op": "grant.request", "account": "ad1_9f3c...", "scopes": ["send"] }
{ "v": 1, "kind": "local", "op": "grant.result",  "account": "ad1_9f3c...", "granted": true }
```

- **scopes**（最小集合）：
  | scope     | 含义                                 |
  | --------- | ------------------------------------ |
  | `read`    | 接收并解密该账户的消息               |
  | `send`    | 以该账户发送消息 / 控制操作          |
  | `control` | 修改已读、输入中、撤回等状态         |
  | `manage`  | 变更授权、增删设备（高级，MAY 拒绝） |
- **密钥永不跨 IPC**：Agent MUST NOT 把私钥、预密钥、会话密钥交给 tenant；只提供服务。
- 隔离要求：路由、订阅、日志、持久化 MUST 按 tenant/account 分命名空间，tenant A MUST NOT 观察到 tenant B 的任何消息或元数据。

## 12.8 生命周期

1. **按需启动**：App 先尝试连接端点；失败则 spawn Agent，带退避重试直到连接成功。
2. **就绪**：Agent 绑定端点后即可接受连接；`agent.json` 可作为发现提示。
3. **空闲退出**：无连接且空闲超过 `idle_timeout` 时，Agent SHOULD 退出；有活跃连接时 MUST NOT 退出。
4. **EOF 退出**：连接关闭即释放该 tenant 会话；不代表账户离线。
5. **优雅关闭**：`kind: "local", op: "shutdown"` 请求关闭（需 `manage` scope）；Agent 应先在途消息落盘后退出。
6. **崩溃恢复**：Agent 崩溃由 App 重启；持久化状态恢复见 [10](./10-security.md) 与实现存储。
7. **版本协商**：`hello`/`welcome` 中交换协议版本；不兼容 MUST 拒绝。

## 12.9 Agent 职责边界

Agent 拥有：

- 身份密钥、设备证书、预密钥、E2EE 会话；
- 后端连接、断线重连、离线队列、`seq` 游标；
- 类型注册表与能力协商；
- 个人数据（历史、联系人、配置）及其存储。

Tenant（客户端 App）拥有：

- UI、通知、用户同意与设置；
- 视图状态；
- 是否发送、如何渲染（降级策略）。

Agent MUST 是“无 UI、只认帧”的组件，攻击面尽量小。

## 12.10 服务端嵌入

服务端不通过 IPC，而是**把库链接进宿主进程**。

- **能力**：接收帧/消息、分配 `seq`、幂等、路由、存储、能力协商、control 处理。
- **线程安全**：库 MUST 可被多线程并发调用；不得要求宿主用全局锁包裹所有调用。
- **I/O 归属**：网络 I/O 由宿主负责（或由库提供的可选传输层负责），库核心是纯内存操作。
- **推送模型**：库 SHOULD 同时支持“宿主主动 poll 事件”与“库回调事件”，由宿主选择。
- **内存所有权**：跨 ABI 传递的数据 MUST 明确分配方与释放方。

### FFI / C ABI 指导

当宿主不是库的原生语言（如 C# 库被 C/Rust/Go 调用，或反之）：

> **实现参考（ROLA，MIT）**：`app/ffi/`、`utils/lazyffi/`、`utils/lazyffi-core/`、`utils/lazyffi-macros/` 提供现成的 `cdylib + staticlib` + `#[lazyffi]` 导出 + 自动生成 C 头；`modules/rola-sharp/` 展示了自动生成 `[DllImport]` 面 + 手写 OOP 包装的 C# 用法。可直接搬用。详见 [13.3](./13-reuse-rola.md)。

- 导出 **opaque handle**，而非暴露内部结构；
- 导出 `abi_version()`；
- 返回码 + 最近错误串，不使用异常跨边界；
- 跨边界数据使用“调用方提供缓冲区 + 返回所需长度”或“返回需显式 `free` 的指针”；
- 回调 MUST 在文档化的线程上发生，或改为轮询以避免重入问题。

本节的嵌入接口属**实现/SDK 定义**，不属于线协议；线协议仍以 [02](./02-architecture.md)–[09](./09-binding-ws-http.md) 为准。

## 12.11 消息路由与多租户（客户端侧）

- 每条连接在握手后绑定 `tenant` 与一组 `account`。
- Agent 按 `(conv, account)` 维护订阅；只有被该 tenant 授权且订阅的 `conv` 的消息才会投递给它。
- 同一 account 的多个 tenant（例如同一用户的 CLI 与 TUI）各自独立连接，互不影响视图。
- Agent MUST NOT 让 tenant 指定任意 `from`；`from` 只能是被授权的 account。

## 12.12 与其它文档的关系

- 帧与握手：复用 [02](./02-architecture.md)；本地绑定只是另一条字节流。
- 能力：复用 [07](./07-capabilities.md)，`welcome.capabilities` 为生效交集。
- 身份：复用 [11](./11-identity.md)，Agent 是身份密钥的唯一持有者。
- 消息与控制：完全复用 [03](./03-message-model.md)/[05](./05-control.md)，语义不因承载而变。

## 12.13 未决

- 授权“同意提供方”的具体形态（系统弹窗 / 配置文件 / 首次信任）。
- 端点命名的跨平台细节与降级路径。
- 一个 tenant 同时操作多个 account 的 UI 约定（协议已允许多账户授权）。
- Windows 管道客户端身份的可靠获取方式。
