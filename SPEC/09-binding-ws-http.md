# 09. WebSocket / HTTP 兼容绑定

这两种绑定用于无法直连 TCP 的环境（浏览器、受限网络等）。它们承载**完全相同的帧语义**，仅搬运方式不同。

## 9.1 通用要求

- MUST 使用 `wss://` / `https://`。
- 载荷编码与 [02](./02-architecture.md) 一致（UTF-8 JSON），`v`、`kind` 等字段不变。
- 握手（`hello`/`welcome`）、`ack`、`history`、`caps`、`keys`、`error` 语义与 TCP 绑定完全一致。
- 消息 `id` 幂等与 `seq` 排序规则不变。

## 9.2 WebSocket 绑定

- 子协议标识：`chatproto.v1`（`Sec-WebSocket-Protocol`）。
- **一条 WebSocket 消息 = 一帧**，消息边界由 WebSocket 提供，因此**不使用** TCP 的 `u32` 长度前缀。
- WebSocket 消息类型 RECOMMENDED 为 text（UTF-8 JSON）；binary 亦可，载荷内容相同。
- 保活：使用 WebSocket 协议层 ping/pong；应用层 `ping`/`pong` 帧可选。
- 断线重连与 `resume` 语义与 8.6 相同。
- 多连接：一个页面 MAY 打开多条 WS 连接到不同 peer（对应多绑定）。

```mermaid
sequenceDiagram
    participant C as Browser
    participant S as Server
    C->>S: WS 建连 (subprotocol chatproto.v1)
    C->>S: frame hello
    S->>C: frame welcome
    C->>S: frame message
    S->>C: frame ack
```

## 9.3 HTTP 绑定

HTTP 无服务端主动推送，采用 **发送用 POST + 接收用长轮询（或短轮询）**。

### 发送

```
POST /chat/frames
Content-Type: application/json
```

- 请求体为**单个帧对象**或**帧数组**（批量）。
- 响应体为**帧数组**，包含对该批次的即时响应（如 `ack`、`error`）。
- 批量发送 MUST 保证数组中帧的自洽；`id` 幂等仍然生效，重复提交幂等。

### 接收

```
GET /chat/frames?cursor=<cursor>&wait=<ms>&max=<n>
```

- 长轮询：`wait` 为最长等待毫秒数（服务端 MAY 截断），有数据立即返回。
- 短轮询：`wait=0`，立即返回当前可用帧（可能为空数组）。
- 响应：

```json
{ "frames": [ /* 帧数组，按到达顺序 */ ], "cursor": "next-cursor", "has_more": true }
```

- `cursor` 为不透明的恢复游标，等价于 `(session, 各 conv 的 seq)` 的压缩表示。
- 客户端 MUST 持久化最新 `cursor`，重连后带上以续传。

### 语义差异

| 方面 | TCP/WS | HTTP |
|---|---|---|
| 服务端推送 | 原生 | 长轮询近似 |
| 帧边界 | 长度前缀 / WS 消息 | JSON 对象/数组 |
| 瞬时消息 | 可靠送达 | MAY 丢失，`typing` 等可丢 |
| 保活 | ping/pong | 长轮询本身 |
| 恢复 | resume token | cursor + id 幂等 |

- 瞬时（`ephemeral`）消息在 HTTP 绑定下 MAY 被丢弃或合并，客户端 MUST NOT 依赖其可靠送达。
- 普通消息 MUST 通过 `cursor` 与 `id` 幂等保证不丢不重。

## 9.4 绑定一致性

- 同一客户端 MAY 同时使用 TCP 与 HTTP 绑定连接同一 peer；三者共享 `session` 语义与 `seq`。
- 在任一绑定上收到的消息，按 `id` 去重后即为同一逻辑消息。
- 所有绑定 MUST 暴露相同的生效能力与限制。

## 9.5 错误与限流

- HTTP 返回非 2xx 时，响应体 SHOULD 为 `{ "error": "<code>", "message": "..." }`。
- 超出 `max_frame_bytes`、`max_body_bytes` 或请求批量上限时 MUST 返回 4xx 与对应 `code`。
- 限流使用 429；客户端 SHOULD 按 `Retry-After` 退避。
