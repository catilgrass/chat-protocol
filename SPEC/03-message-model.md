# 03. 消息模型

## 3.1 信封

`kind: "message"` 的帧载荷为消息信封。所有消息（内容与控制）共用同一信封。

```json
{
  "v": 1,
  "kind": "message",
  "peer": "srv-a",
  "conv": "c_123",
  "id": "01J9Z6YQ7K3V2S8N4B1T0C5D6E",
  "from": "u_42",
  "ts": 1730000000123,
  "seq": 1024,
  "type": "text",
  "root": "text",
  "type_hash": null,
  "body": { "text": "hello" },
  "reply_to": null,
  "mentions": [],
  "ephemeral": false,
  "enc": null
}
```

## 3.2 字段

| 字段          | 必填     | 说明                                                               |
| ------------- | -------- | ------------------------------------------------------------------ |
| `v`           | 是       | 协议主版本                                                         |
| `kind`        | 是       | 固定 `"message"`                                                   |
| `peer`        | 否       | 所属 peer；单 peer 客户端可省略，多 peer 前端 SHOULD 携带          |
| `conv`        | 是       | 会话标识，peer 内唯一，对协议不透明                                |
| `id`          | 是       | 消息全局标识，由发送方生成，见 3.3                                 |
| `from`        | 是       | 发送者 `actor`（身份公钥指纹，见 [11-identity](./11-identity.md)） |
| `from_device` | 否       | 发送设备 id，多设备归因                                            |
| `ts`          | 是       | 发送方时间戳，毫秒 Unix 时间                                       |
| `seq`         | 服务端   | 服务端为该 conv 分配的单调序号，见 3.4                             |
| `type`        | 是       | 类型名。根类型名或 `namespace/name` 扩展类型名                     |
| `root`        | 是       | 降级目标根类型：`text`/`address`/`image`/`voice`/`control`         |
| `type_hash`   | 扩展必填 | 扩展类型哈希；根类型与标准类型为 `null`                            |
| `body`        | 是       | 类型定义的 body                                                    |
| `reply_to`    | 否       | 被引用消息的 `id`                                                  |
| `mentions`    | 否       | 被提及的 actor id 列表（群聊）                                     |
| `ephemeral`   | 否       | 为 `true` 时不分配 `seq`、不持久化、不进入历史                     |
| `enc`         | 否       | E2EE 信封；见 [10-security.md](./10-security.md)                   |

约束：

- `root` MUST 是五种根类型之一。`type != root` 时即为派生/扩展类型，其 `body` MUST 是 `root` schema 的超集（见 [04-content-types.md](./04-content-types.md)）。
- `type` 为扩展类型（含 `/` 命名空间）时 MUST 携带 `type_hash`。
- 未知顶层字段 MUST 被忽略（向前兼容）。

## 3.3 消息标识 `id`

- `id` 由**发送方**生成，SHOULD 为 UUIDv7 或 ULID，保证 peer 内全局唯一。
- 服务端 MUST 以 `id` 为幂等键：重复提交同一 `id` MUST NOT 产生第二条消息，MUST 返回与原提交一致的 `ack`（含首次分配的 `seq`）。
- 客户端重连补发、多绑定重复投递都依赖此幂等性。

## 3.4 序号 `seq` 与排序

- 客户端发往服务端的消息 `seq` MUST 缺省或为 `null`。
- 服务端接收后 MUST 为同一 `conv` 分配严格单调递增的 `seq`，并在 `ack` 与后续投递中携带。
- 会话内消息顺序以 `seq` 为准；`ts` 仅作展示参考，不用于排序。
- 客户端 SHOULD 以 `(conv, seq)` 判断是否漏收，并通过 `history` 拉取补偿。

## 3.5 投递确认 `ack`

```json
{
  "v": 1,
  "kind": "ack",
  "id": "01J...",
  "conv": "c_123",
  "seq": 1024,
  "ts": 1730000000150
}
```

- `ack` 表示服务端**已持久化**并分配 `seq`，不是“已送达对端”。
- 对端已读通过 `control` 的 `read` 操作表达（见 [05-control.md](./05-control.md)），群聊为聚合已读。

## 3.6 消息生命周期

```mermaid
stateDiagram-v2
    [*] --> Sent: 客户端提交
    Sent --> Persisted: 服务端 ack(seq)
    Persisted --> Recalled: control/recall
    Recalled --> [*]
    note right of Persisted
      已读由 control/read 聚合表达
      不改变消息本身状态机
    end note
```

- **Sent**：发送方已提交。
- **Persisted**：服务端已分配 `seq` 并可被历史拉取。
- **Recalled**：被 `control/recall` 撤回，内容按实现策略清空或标记，`recall` 之后 MUST NOT 再进行编辑。
- 编辑（`control/edit`）改变 body 但保持同一 `id` 与 `seq`，是否保留历史版本由实现决定。

## 3.7 引用与提及

- `reply_to` 指向同 `conv` 内消息 `id`；被引用消息被撤回后，引用关系保留但目标内容按撤回策略处理。
- 引用是**单条消息引用**，本协议**不定义线程（thread）模型**。需要分支讨论时用独立 `conv` 实现。
- `mentions` 仅列表，通知与权限由后端决定；协议不定义“谁可被提及”。

## 3.8 历史拉取

`kind: "history"` 帧承载一批消息：

```json
{
  "v": 1,
  "kind": "history",
  "conv": "c_123",
  "messages": [/* 消息信封数组，按 seq 升序 */],
  "has_more": true
}
```

翻页游标、回溯范围与可达性由后端决定；协议只约定帧形状与 `seq` 升序。
