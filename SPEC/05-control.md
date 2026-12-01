# 05. 控制消息（control）

## 5.1 定位

`control` 是一个根类型，用于承载**协议操作**与**会话状态变更**：撤回、编辑、已读、输入中等。

本规范**不定义任何管理语义**（禁言、踢人、邀请授权、封禁等）。管理操作由客户端发送自定义 control 操作，由服务端依据身份自行裁决是否执行；协议只负责传输意图与结果。

## 5.2 信封与正文

控制消息复用消息信封，`type = "control"`、`root = "control"`：

```json
{
  "v": 1, "kind": "message", "conv": "c_123",
  "id": "01J...", "from": "u_42", "ts": 1730000000300,
  "seq": 1028,
  "type": "control", "root": "control", "type_hash": null,
  "body": { "op": "recall", "target": "01J9Z..." }
}
```

`body.op` 为操作名。标准操作为固定字符串；自定义操作使用 `namespace/op` 形式（如 `acme/mute`）。

## 5.3 标准操作

每个标准操作声明两个属性：

- **stored**：是否持久化、是否进入历史、是否分配 `seq`。
- **ephemeral**：是否瞬时（不落库、不排序、尽力投递）。

| op | stored | ephemeral | body 字段 | 说明 |
|---|---|---|---|---|
| `recall` | 是 | 否 | `target` | 撤回目标消息 |
| `edit` | 是 | 否 | `target`, `type`, `body` | 编辑目标消息，见 5.5 |
| `read` | 否 | 否 | `up_to_seq` | 已读至某序号，群聊为聚合，见 5.6 |
| `typing` | 否 | 是 | `state`: `start`/`stop` | 正在输入 |
| `delivered` | 否 | 否 | `up_to_seq` | 已送达回执（可选实现） |

实现 MUST 支持 `recall` 与 `read`；MAY 支持其余。支持情况通过能力协商（见 07）。

```json
// recall
{ "op": "recall", "target": "01J9Z..." }
// read
{ "op": "read", "up_to_seq": 1024 }
// typing
{ "op": "typing", "state": "start" }
// edit
{ "op": "edit", "target": "01J9Z...", "type": "text", "body": { "text": "改后内容" } }
```

## 5.4 撤回

- 发送 `recall` 后，服务端 MUST 校验：目标存在、同一 `conv`、发起者有撤回权（权限由服务端按身份判定）、且在撤回时间窗内（`capabilities.features.recall.max_age_ms`）。
- 校验通过后，目标消息进入 `Recalled` 状态；服务端 MUST 向会话成员广播一条 `recall` control（可复用发起消息或生成新 `id`）。
- 撤回后 MUST NOT 再对该消息执行 `edit`；后续 `edit` 应返回 `error`。
- 撤销性、内容清空策略由实现决定，但协议保证“已撤回”这一事实对成员可见。

## 5.5 编辑

- `edit` 的 `type` MUST 与原消息 `root` 一致（不允许跨根改类型）。
- 编辑 MUST NOT 改变 `id` 与 `seq`；接收方以其最新 body 为准。
- 是否保留历史版本、是否限时，由后端决定并通过能力暴露。

## 5.6 已读（群聊聚合）

- 客户端发送 `read`，携带 `up_to_seq`：表示该成员已读至该序号。
- 群聊采用**聚合模式**：服务端维护每个成员的已读位置，并向下游广播**聚合结果**，而非逐人明细。
- 广播的 `read` 控制消息形如：

```json
{
  "op": "read", "up_to_seq": 1024,
  "aggregate": { "readers": 7, "participants": 12 }
}
```

- 单聊中 `aggregate.readers` 为 `0` 或 `1`，语义等价于“对方已读/未读”。
- 协议不提供逐成员已读明细；需要明细的后端可作为自定义扩展。

## 5.7 输入中

- `typing` 为瞬时消息：MUST NOT 分配 `seq`、MUST NOT 持久化。
- 服务端 MAY 合并、节流或丢弃 `typing`。
- 客户端 SHOULD 在 `state: "start"` 后于合理超时内发送 `stop`，超时未收到 `stop` 时接收方自行清除。

## 5.8 自定义 / 管理操作

- 操作名使用 `namespace/op`（如 `acme/mute`），其 body 由该命名空间的 schema 定义，通过扩展类型机制协商哈希（见 [06-extension-types.md](./06-extension-types.md)）。
- 协议 MUST NOT 内置禁言、踢人、邀请、角色等语义。
- 服务端收到自定义操作时：
  - 若该操作需要授权（几乎总是需要），由服务端依据身份自行判定；
  - 拒绝时 MAY 返回 `error`，`code` 如 `forbidden`；
  - 协议不规定授权模型，也不规定错误码集合。

## 5.9 未知操作

接收方收到不认识的标准/自定义 `op` 时：

- 若消息 `stored` 且进入历史，MUST 保留但不执行，MAY 向用户展示占位；
- 若消息 `ephemeral`，SHOULD 直接丢弃；
- MUST NOT 因未知 op 断开连接。
