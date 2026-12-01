# 08. 裸 TCP 规范绑定

本绑定是 ChatProtocol 的**规范绑定**：其他所有绑定都必须能映射为相同语义。

## 8.1 传输

- 在可靠、有序的字节流上运行，规范为 TCP。
- `confidentiality = opaque` 时 MUST 使用 TLS 1.3；`plaintext` 时 SHOULD 使用 TLS。
- 默认端口由实现约定（建议 `7480` 明文 / `7481` TLS），不属协议规定。

## 8.2 帧

沿用 [02-architecture.md](./02-architecture.md) 的帧：

```
+----------------------+----------------------------------------+
| len: u32 (big-endian)| payload: UTF-8 JSON, 恰好 len 字节     |
+----------------------+----------------------------------------+
```

- `len` 不含自身 4 字节。
- `len > limits.max_frame_bytes` 时接收方 MUST 返回 `error: frame_too_large` 并关闭连接（不读取超长载荷以防内存耗尽）。

## 8.3 握手

1. 连接建立后，客户端 MUST 在 `handshake_timeout`（建议 10s）内发送 `hello`。
2. 服务端 MUST 在 `welcome_timeout`（建议 10s）内回复 `welcome` 或 `error`。
3. 超时未完成握手，任一方 MUST 关闭连接。
4. 握手完成前，除 `hello`/`welcome`/`error` 外的帧 MUST 被忽略或拒绝。

## 8.4 保活

- 任一方 MAY 发送 `ping`，对端 MUST 尽快回复 `pong`。
- 建议：客户端每 30s 发送一次 `ping`；发送方在 10s 内未收到 `pong` 视为连接失效并重连。
- 心跳用于探测半开连接，不承担业务逻辑。

## 8.5 连接内有序性

- TCP 保证字节有序；实现 MUST 按帧接收顺序处理。
- 跨连接的逻辑顺序以消息 `seq` 为准，不以到达顺序为准。

## 8.6 断线重连与恢复

当 `capabilities.features.resume = true`：

1. `welcome` 携带 `resume_token`（服务端签名或随机串）。
2. 客户端重连后，在 `hello` 中携带 `resume_token` 与各会话的 `last_seq`：

```json
{ "v": 1, "kind": "hello", "client": { "...": "..." },
  "resume": { "token": "...", "cursors": { "c_123": 1024, "c_9": 88 } } }
```

3. 服务端校验 token 与游标：
   - 有效：保留原 `session`，通过 `history` 帧补发 `seq > last_seq` 的消息。
   - 无效/过期：返回 `error: resume_expired`，客户端 MUST 执行完整同步。
4. 未启用 resume 时，重连即新建会话，客户端通过历史拉取补偿。

## 8.7 多连接

- 同一 peer 下，一个客户端 MAY 建立多条 TCP 连接（多绑定）。
- 消息按 `id` 去重；任一条连接送达即视为送达。
- 服务端 MAY 要求同一 `session` 只占用一条主连接，其余为只读备份；由实现能力声明。

## 8.8 背压与流控

- 接收方处理能力不足时：
  - 优先丢弃 `ephemeral` 消息（如 `typing`）；
  - 对普通消息 MUST 有界缓冲，超限时 MUST 关闭连接并返回 `error: slow_consumer`；
  - MUST NOT 静默丢弃普通消息。
- 实现 SHOULD 提供应用层发送队列上限与超时。

## 8.9 关闭

- 任一方关闭前 SHOULD 发送 `error`（如非正常原因）。
- 关闭后服务端按会话保留状态一段时间（`resume` 窗口），过期回收。

## 8.10 错误处理

| 场景 | 行为 |
|---|---|
| 帧 JSON 解析失败 | `error: malformed_frame`，可继续或关闭 |
| 帧超过上限 | `error: frame_too_large`，关闭 |
| 握手前发消息 | 忽略或 `error: handshake_required` |
| 会话超时无心跳 | 关闭并回收 |
| 未知 `kind` | `error: unknown_kind`，忽略该帧 |
