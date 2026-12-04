# 02. 架构与绑定

## 2.1 分层

```mermaid
graph TD
    UI[前端 / UI / TTY / Stdout] --> FB[前端绑定]
    FB --> CP[ChatProtocol 语义层]
    CP --> BB[后端绑定]
    BB --> BE[后端 / MCP / 集群 / Socket]
    CP --- ENC[编码层: JCS JSON / 类型哈希]
    CP --- CAP[能力协商]
    CP --- SEM[消息与控制语义]
```

- **语义层**：类型、消息、控制操作、能力。传输无关。
- **编码层**：规范编码为 UTF-8 JSON，规范化使用 JCS；扩展类型哈希与未来签名都依赖它。
- **绑定层**：把帧搬运到具体传输上。规范绑定为裸 TCP；WebSocket / HTTP 为兼容绑定。

## 2.2 Peer 与多绑定

- 每个 `session` 绑定唯一 `peer`，由服务端在 `welcome` 中下发稳定的 `peer` 标识。
- 一个前端 MAY 同时持有多个 `session`，连接不同 `peer`（对应“一个客户端绑定多个协议”）。
- `conv`、`seq`、`id` 的作用域均为 **peer 内**；跨 peer 的合并由前端负责，协议不定义跨 peer 同步。
- 同一 peer 下 MAY 有多个 `session` 并发（例如同一用户多通道在线）。服务端按 `id` 去重，向前端所有相关 session 投递。

## 2.3 帧格式

所有绑定搬运同一种帧：

```
+---------------------+------------------------------------+
| len: u32 (big-endian)| payload: UTF-8 JSON, 恰好 len 字节 |
+---------------------+------------------------------------+
```

- `len` 为 payload 字节数，不含自身。
- 默认最大 payload 16 MiB，实际上限由握手 `limits.max_frame_bytes` 协商。
- 载荷编码规范为 JSON；规范化仅在需要哈希/签名的场景（类型 hash、未来的 E2EE）使用 JCS。普通传输 SHOULD NOT 做规范化。
- 编码协商：将来可协商 CBOR 等编码（通过 `capabilities.encodings`），本版本仅规定 JSON。

> **实现参考（ROLA，MIT）**：帧读写可直接复用 `modules/protocol/src/frame.rs`（`u32 BE 长度 + 字节`、`MAX_FRAME = 16 MiB`、`write_frame(parts)` 零拷贝、`read_frame_into`）。详见 [13](./13-reuse-rola.md)。

## 2.4 帧种类

帧载荷的顶层对象带 `v`（协议主版本，整数）与 `kind`。

| kind            | 方向  | 说明                                              |
| --------------- | ----- | ------------------------------------------------- |
| `hello`         | C → S | 建立会话，声明客户端能力                          |
| `welcome`       | S → C | 接受会话，下发 peer/session 与生效能力            |
| `message`       | 双向  | 一条消息（内容或控制）                            |
| `ack`           | S → C | 确认服务端已接收并分配序号                        |
| `history`       | S → C | 一批历史消息（翻页/补偿）                         |
| `caps`          | 双向  | 会话内能力变更（见 07）                           |
| `keys`          | 双向  | 发布/获取预密钥包（E2EE，见 10）                  |
| `local`         | 双向  | 本地代理控制（授权/健康/关闭），仅本地绑定，见 12 |
| `error`         | S → C | 协议错误                                          |
| `ping` / `pong` | 双向  | 心跳与保活                                        |

## 2.5 连接生命周期（规范绑定 TCP）

1. 建立 TCP 连接，E2EE 场景下 MUST 使用 TLS（见 10）。
2. 客户端发送 `hello`。
3. 服务端返回 `welcome` 或 `error`。
4. 双方按帧交换 `message` / `ack`。
5. `ping`/`pong` 保活；超时由实现决定。
6. 任一方可关闭连接；会话状态由服务端按 `session` 维护，短时断线 MAY 支持重连恢复（由 `capabilities.features.resume` 声明）。

```mermaid
sequenceDiagram
    participant C as Client
    participant S as Server
    C->>S: hello {capabilities}
    S->>C: welcome {peer, session, capabilities.effective}
    C->>S: message {id}
    S->>C: ack {id, seq, ts}
    S->>C: message {id, seq} (推送给其他成员)
```

## 2.6 握手帧

```json
// hello
{
  "v": 1,
  "kind": "hello",
  "client": { "name": "demo-web", "version": "0.1.0" },
  "capabilities": {/* 见 07-capabilities.md */},
  "auth": {/* 身份认证，见 11-identity.md */}
}
```

```json
// welcome
{
  "v": 1,
  "kind": "welcome",
  "peer": "srv-a",
  "session": "s_9f2c",
  "actor": "ad1_9f3c...",
  "capabilities": {/* 服务端能力 + 生效交集 */},
  "limits": { "max_frame_bytes": 16777216, "max_body_bytes": 65536 }
}
```

## 2.7 错误

```json
{
  "v": 1,
  "kind": "error",
  "code": "unsupported_type",
  "message": "...",
  "ref": "01J..."
}
```

`code` 取值由本规范与实现约定；`ref` 可选，指向相关消息 `id`。
