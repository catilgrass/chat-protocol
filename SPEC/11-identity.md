# 11. 身份

## 11.1 原则

1. **身份自持**：账户就是一对（一组）密钥。身份由**公钥**认证，不需要任何服务器分配或背书。
2. **绝对名称即公钥**：一个账户的绝对名称就是它的身份公钥，全局唯一、自证、不可伪造。
3. **展示可协商**：昵称、头像、签名等元数据是**展示层**，由持有者与服务器协商，可因 peer 而异，不具权威性。
4. **服务器只是目录与转发**：服务器可以为公钥分配本地别名、托管资料，但不能定义身份，也不能冒充身份。

## 11.2 密钥与绝对名称

### 身份密钥

- 每个 actor 有一对**身份密钥**（identity key），算法见 [10-security.md](./10-security.md)：`Ed25519 + ML-DSA-65` 混合签名。
- 身份公钥是**权威身份**。

### 绝对名称

- 账户的**绝对名称（Absolute Name）就是身份公钥本身**。
- 为便于在字段中传递，定义其**规范指纹** `actor`：

  ```
  identity_pubkey  = JCS({ "ed25519": "<b64>", "ml-dsa-65": "<b64>" })
  actor            = "ad1_" + HEX( SHA-256( UTF8(identity_pubkey) ) )
  ```

- `actor` 是绝对名称的压缩形式，用于 `from`、`mentions`、`welcome` 等字段。它 MUST 由公钥可复算：

  ```
  MUST  actor == "ad1_" + HEX(SHA-256(JCS(identity_pubkey)))
  ```

- 任何持有完整 `identity_pubkey` 的一方 MUST 校验上述等式；不匹配即拒绝。
- 完整公钥通过身份文档 / 预密钥包交换（见 11.3、[10-security.md](./10-security.md)）。

> 说明：绝对名称是公钥；`actor` 是它的确定性短标识。这样既满足“名字就是公钥”，又避免每条消息携带数 KB 的公钥。由于本规范**不提供身份轮换**，`actor` 一旦确定即永久稳定。

### 身份文档

```json
{
  "v": 1,
  "actor": "ad1_9f3c...",
  "identity_key": { "ed25519": "<b64>", "ml-dsa-65": "<b64>" },
  "devices": [{ "device": "d_9a", "cert": "<设备证书，见 11.4>" }],
  "ts": 1730000000000,
  "sig": "<identity_key 对以上内容的签名>"
}
```

- `sig` MUST 由该身份私钥对 `v/actor/identity_key/devices/ts` 的 JCS 规范化字节签名。
- 接收方据此确认：“`actor` 确实是这把身份公钥的指纹，且这些设备被它认可”。

## 11.3 认证

身份靠**持有私钥**证明，不靠用户名密码。

客户端在 `hello` 中携带 `auth`：

```json
{
  "v": 1,
  "kind": "hello",
  "client": { "name": "demo-cli", "version": "0.1.0" },
  "capabilities": { "...": "..." },
  "auth": {
    "actor": "ad1_9f3c...",
    "device": "d_9a",
    "nonce": "base64",
    "ts": 1730000000000,
    "sig": "base64"
  }
}
```

- `sig` 由**设备私钥**对下列字节签名：

  ```
  "chatproto-auth-v1" || 0x00 || peer_or_empty || 0x00
  || protocol_version || 0x00 || nonce || 0x00 || ts || 0x00 || device
  ```

- 服务端 MUST：
  1. 校验 `actor` 与身份公钥一致（若本地无该 actor，向客户端索取身份文档）；
  2. 校验设备证书（11.4）由该身份密钥签发；
  3. 校验 `sig` 由该设备公钥对上述字节有效；
  4. 校验 `ts` 在允许窗口内（建议 ±120s）；
  5. 缓存 `nonce` 防重放（窗口内）。
- 任一失败 MUST 返回 `error: unauthorized` 并关闭。
- 更强的防重放 MAY 采用服务端先发 nonce 的挑战-响应；本版本以 `ts + nonce` 为准。

### 服务端身份

- 服务端 MAY 在 `welcome` 中携带 `server_identity` + 签名，供客户端固定（pinning）。
- 客户端 SHOULD 结合 TLS 证书固定来确认服务端身份。

## 11.4 设备证书（多设备）

一个 actor 可有多台设备；每台设备由身份密钥签发**设备证书**：

```json
{
  "v": 1,
  "actor": "ad1_9f3c...",
  "device": "d_9a",
  "device_key": { "ed25519": "<b64>", "ml-dsa-65": "<b64>" },
  "name": "alice-laptop",
  "issued": 1730000000000,
  "expires": 1761536000000,
  "sig": "<identity_key 对以上内容的签名>"
}
```

- 设备被信任，当且仅当 `cert.sig` 能由 `actor` 对应的身份公钥验证。
- 消息由**设备私钥**签名；接收方先验设备证书，再验消息签名，最后把 `from` 归到 `actor`。
- 撤销设备：identity key 签发一条撤销记录并提升群密钥 epoch；被撤销设备不得再收到后续密钥。

### 消息中的设备归属

- 消息信封新增可选字段 `from_device`（明文），供多设备归因与回执。
- `opaque` 模式下 `from_device` MUST 被消息签名覆盖（见 10.6 的 AAD）。

## 11.5 展示元数据（与服务器协商）

绝对名称不可变，但展示层是协商出来的。资料是一个**带命名空间的键值映射**（`metadata`）：

```json
{
  "actor": "ad1_9f3c...",
  "metadata": {
    "identity.nickname": "Alice",
    "identity.avatar": {
      "type": "image",
      "body": { "url": "https://.../a.png" }
    },
    "identity.bio": "在写聊天协议",
    "identity.status": "online",
    "contact.phone_numbers": ["+8613800000000"],
    "contact.emails": ["alice@example.com"],
    "contact.websites": ["https://alice.example"],
    "timezone": "Asia/Shanghai"
  }
}
```

### 推荐键

下列键为规范推荐的标准键；服务器与客户端 SHOULD 识别它们，但均为可选。

| 键                      | 类型     | 说明                                             |
| ----------------------- | -------- | ------------------------------------------------ |
| `identity.nickname`     | string   | 昵称，展示用，不唯一                             |
| `identity.avatar`       | image    | 头像，复用 `image` 根类型（`url` 或内联 `data`） |
| `identity.bio`          | string   | 简介 / 个性签名                                  |
| `identity.status`       | string   | 状态文本（在线、忙、自定义）                     |
| `contact.phone_numbers` | string[] | 电话号码，建议 E.164 格式                        |
| `contact.emails`        | string[] | 邮箱地址                                         |
| `contact.websites`      | string[] | 个人网站，绝对 HTTP(S) URL                       |
| `timezone`              | string   | IANA 时区名，如 `Asia/Shanghai`                  |

### 规则

- 键为点分命名空间，每段 SHOULD 为小写字母/数字/下划线。
- 未列出的键 MAY 使用；第三方扩展 SHOULD 使用自有命名空间前缀（如 `acme.foo`）。
- 接收方 MUST 保留不认识的键，MAY 忽略其显示。
- 只有持有者本人可写；服务器 MAY 过滤、改写或拒绝。
- `contact.*` 属敏感信息，服务器 MAY 仅对特定关系可见或完全隐藏；可见性策略由后端决定。
- 资料是 **peer 内**的，不同 peer 可有不同昵称/头像。
- 更新资料走 `control` 操作（建议 `profile.update`，是否标准由后续版本决定）。
- **昵称不唯一、可重复**：UI MUST 以 `actor` 指纹（或其派生短码）作为真实身份锚点，避免重名冒充。

## 11.6 别名（handle）

- 服务器 MAY 为 actor 分配本地别名（如 `@alice`），映射到 `actor`。
- handle 是便捷别名，**不具权威性**、可变更、可重用；所有解析最终 MUST 落到 `actor`（公钥指纹）。
- 冲突、抢注、保留名等策略由服务器决定，协议不规定。

## 11.7 地址形式

| 形式         | 示例                | 说明                                       |
| ------------ | ------------------- | ------------------------------------------ |
| 绝对名称     | `ad1_9f3c...`       | 公钥指纹，全局、自证                       |
| 完整公钥     | identity document   | 仅握手/密钥目录交换                        |
| 本地别名     | `@alice`（peer 内） | 服务器分配，非权威                         |
| 跨 peer 引用 | `peer:actor`        | 仅前端内部合并使用；协议字段仍只传 `actor` |

- 协议字段（`from`、`mentions`）MUST 使用 `actor`。
- 前端合并多 peer 时，用 `peer + actor` 作为去重键。

## 11.8 与其它文档的衔接

> **实现参考（ROLA，MIT）**：account = 私钥文件、身份靠公钥的模型对应 `modules/auth/src/account.rs`、`member.rs`；密钥定位与规则见 `modules/auth/src/locate.rs`、`rule.rs`。详见 [13.3](./13-reuse-rola.md)。

- [02](./02-architecture.md)：`welcome` 的 `user.id` 改为 `actor`；`hello` 携带 `auth`。
- [03](./03-message-model.md)：`from` 为 `actor`；新增可选 `from_device`。
- [05](./05-control.md)：资料更新为 control 操作。
- [10](./10-security.md)：身份文档、设备证书、消息签名共同构成“`from` 可验证”的链条。

> 示例中的 `u_42`、`u_1` 均为可读占位符；真实实现中 `from` 使用 `actor` 指纹形式。

## 11.9 生命周期

- **创建**：本地生成身份密钥与设备密钥，无需注册；首次连接服务器即完成“登记”。
- **登记**：向服务器提交身份文档与初始资料；服务器存储并分配可选 handle。
- **新增设备**：由身份私钥签发新设备证书，服务器更新身份文档。
- **设备撤销**：身份私钥签发撤销记录；受影响会话提升 epoch。
- **身份密钥丢失**：等同于该身份不可恢复（这正是“自持身份”的代价）。

> **不提供身份轮换。** 绝对名称就是公钥，身份密钥不能更换；需要“新身份”时只能创建新账户（新公钥 = 新 `actor`）。这避免了轮换链、信任迁移与历史签名验证的一连串复杂性。设备可以增删，但身份本体固定。

## 11.10 未决

- `profile.update` 是否升为标准 control 操作。
- 跨 peer 的身份联邦（同一个人在两个后端）——建议暂不实现。
- handle 的保留字与命名策略（完全交给服务器）。
