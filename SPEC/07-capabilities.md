# 07. 能力协商

## 7.1 原则

- 客户端与服务端是**非对称**的：服务端 offer 自己能做什​​么，客户端 declare 自己能做什么。
- 服务端计算并下发**生效能力**（effective capabilities），后续通讯以生效能力为准。
- 能力协商是建立会话的一部分，且在会话中 MAY 通过 `capabilities.update` 动态更新。

## 7.2 能力对象

```json
{
  "protocol": 1,
  "types": {
    "roots": ["text", "address", "image", "voice", "control"],
    "derived": ["video", "file"],
    "extensions": { "acme/poll": "3f9c...e1" }
  },
  "features": {
    "recall": { "max_age_ms": 120000 },
    "edit": true,
    "reply": true,
    "read": "aggregate",
    "typing": true,
    "mentions": true,
    "resume": true
  },
  "conversations": {
    "kinds": ["direct", "group"],
    "history": { "page_size_max": 100 },
    "group": { "max_participants": 500 }
  },
  "confidentiality": "plaintext",
  "security": {
    "suite": "x25519+mlkem768/xchacha20poly1305/ed25519+ml-dsa65",
    "key_epoch": 0
  },
  "encodings": ["json"],
  "transports": ["tcp", "ws", "http"]
}
```

字段说明：

| 字段                                   | 说明                                                                  |
| -------------------------------------- | --------------------------------------------------------------------- |
| `protocol`                             | 协议主版本                                                            |
| `types.roots`                          | 支持的根类型；实现 MUST 声明全部五种                                  |
| `types.derived`                        | 支持的标准派生类型                                                    |
| `types.extensions`                     | 支持的扩展类型 `名字 → 哈希`                                          |
| `features.recall.max_age_ms`           | 撤回时间窗；`null` 表示无限                                           |
| `features.read`                        | `"aggregate"`（本版本唯一取值）或 `false`                             |
| `features.typing`                      | 是否支持输入中                                                        |
| `features.reply`                       | 是否支持引用                                                          |
| `features.mentions`                    | 是否支持提及                                                          |
| `features.resume`                      | 是否支持断线重连恢复                                                  |
| `conversations.kinds`                  | 支持的会话种类                                                        |
| `conversations.group.max_participants` | 群成员上限                                                            |
| `confidentiality`                      | `plaintext` \| `opaque`；见 7.4 与 [10-security.md](./10-security.md) |
| `security`                             | 加密套件与密钥 epoch；见 [10-security.md](./10-security.md)           |
| `encodings`                            | 支持的载荷编码，本版本为 `json`                                       |
| `transports`                           | 支持的绑定                                                            |

## 7.3 协商流程

1. 客户端发送 `hello`，携带自己**能发送/能渲染**的能力。
2. 服务端将客户端能力与服务端**能中继/能存储**的能力求交，得到生效能力。
3. 服务端在 `welcome` 中返回完整能力对象，并在其中给出 `effective`：

```json
{
  "v": 1,
  "kind": "welcome",
  "peer": "srv-a",
  "session": "s_9f2c",
  "capabilities": {
    "server": { "...": "服务端完整能力" },
    "client": { "...": "回显的客户端能力" },
    "effective": {
      "types": {
        "roots": ["text", "address", "image", "voice", "control"],
        "derived": ["video"],
        "extensions": { "acme/poll": "3f9c...e1" }
      },
      "features": {
        "recall": { "max_age_ms": 120000 },
        "edit": true,
        "read": "aggregate",
        "typing": true
      },
      "conversations": {
        "kinds": ["direct", "group"],
        "group": { "max_participants": 500 }
      },
      "confidentiality": "plaintext"
    }
  },
  "limits": { "max_frame_bytes": 16777216, "max_body_bytes": 65536 }
}
```

- 发送方 MUST NOT 发送 `effective` 中不支持的类型/特性。
- 接收方收到 `effective` 之外的派生类型时，MUST 按 `root` 降级（因为根类型永远被支持）。
- 根类型永远在 `effective` 中，协商不能关闭根类型。

> **实现参考（ROLA，MIT）**：`modules/protocol/src/capability.rs` 的 `Supported` / `Chosen` / `select` 即本节建议的对称选择（`protocol = min`，每个 API 取双方共有且 ≤ 协议的最高版本，`select(a,b) == select(b,a)`），可直接照搬。详见 [13.3](./13-reuse-rola.md)。

## 7.4 机密性

本版本仅定义两个取值：

| 值          | 含义                                            |
| ----------- | ----------------------------------------------- |
| `plaintext` | 服务端可读 body；可做降级、搜索、索引、内容审核 |
| `opaque`    | 服务端不可读 body；仅透传与排序；降级由端点完成 |

- `enc` 信封与 E2EE 见 [10-security.md](./10-security.md)。`opaque` 即启用端到端加密。
- 若 `confidentiality = opaque`，服务端 MUST NOT 依赖 body 内容做任何决策。

## 7.5 群聊能力

- `conversations.kinds` 含 `group` 时，服务端 MUST 支持群聊所需的成员管理事件（加入/退出）与聚合已读。
- 协议**不**定义成员角色与权限模型；成员管理、邀请、禁言、踢人等由后端实现，客户端通过自定义 control 表达意图（见 05）。

## 7.6 动态更新

能力变更使用独立的 `caps` 帧，不复用需要 `conv` 的消息信封：

```json
{
  "v": 1,
  "kind": "caps",
  "capabilities": { "...": "该端更新后的完整能力对象" }
}
```

- 任一端 MAY 在会话中发送 `caps` 变更自身能力（例如临时禁用某类型）。
- 服务端 MUST 重新计算生效能力，并以 `caps` 帧下发 `effective`。
- 生效能力降低时，进行中的发送 MAY 失败并返回 `error`。

## 7.7 限制 `limits`

| 字段               | 说明                     |
| ------------------ | ------------------------ |
| `max_frame_bytes`  | 单帧最大字节数           |
| `max_body_bytes`   | 单消息 body 最大字节数   |
| `max_participants` | 群成员上限（若支持群聊） |
| `max_extensions`   | 协商扩展类型数量上限     |

超出限制 MUST 返回 `error`（`code` 如 `frame_too_large`/`body_too_large`）。

## 7.8 未决

- `encodings` 的 CBOR 支持。
- 逐成员已读明细作为扩展。
- 能力对象的签名与防篡改（随 E2EE 一起设计）。
