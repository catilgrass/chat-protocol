# 10. 安全与端到端加密

本规范将安全视为**必选项**。安全分两层：

- **传输安全（TLS）**：保护链路，服务端可见明文。
- **端到端加密（E2EE）**：服务端不可读 body，`confidentiality = opaque`。

## 10.1 威胁模型

| 威胁                              | 对策                                  |
| --------------------------------- | ------------------------------------- |
| 被动网络监听                      | TLS 1.3（必需）+ E2EE                 |
| 恶意/被接管的服务端读取或篡改内容 | E2EE + 发送端签名                     |
| 服务端冒充发送方                  | 消息签名（设备身份密钥）              |
| 历史消息泄露（密钥泄露后）        | 前向保密（双棘轮 / MLS）              |
| 未来量子计算机破解密钥交换        | 混合后量子 KEM（X25519 + ML-KEM-768） |
| 元数据泄露（谁和谁、何时、多大）  | 本版本不解决，列为路线（见 10.9）     |

## 10.2 机密性模式

`capabilities.confidentiality` 取值：

| 值          | 含义                                                   |
| ----------- | ------------------------------------------------------ |
| `plaintext` | 仅 TLS；服务端可读、可降级、可搜索、可审核             |
| `opaque`    | 启用 E2EE；服务端仅透传与排序，MUST NOT 读取/改写 body |

- `opaque` 时，消息 MUST 携带 `enc` 信封，`body` 字段的含义由解密结果决定。
- 服务端 MUST NOT 要求客户端上传明文密钥。
- 协商为 `opaque` 后，服务端若检测到明文 body，MUST 拒绝（`error: encryption_required`）。

## 10.3 传输层

- 规范 TCP 绑定在 `opaque` 模式下 MUST 使用 TLS 1.3；`plaintext` 模式 SHOULD 使用 TLS。
- WebSocket / HTTP 绑定 MUST 使用 `wss://` / `https://`。
- 证书校验 MUST 开启；实现 SHOULD 支持公钥固定（pinning）。
- **TLS 不替代 E2EE**：它只防链路窃听，不防服务端。

## 10.4 身份与密钥

身份、绝对名称（公钥）与设备证书的完整定义见 [11-identity.md](./11-identity.md)。本节仅描述与加密相关的密钥使用。

> **实现参考（ROLA，MIT）**：账户/成员/密钥模型见 `modules/auth/src/account.rs`、`member.rs`、`key.rs`；签名握手与 `SecureStream` 见 `modules/auth/src/channel.rs`（需替换为混合 PQ 套件）。详见 [13.3](./13-reuse-rola.md)。

### 主体

- 每个 actor（用户）有长期**身份密钥**；每台设备有**设备密钥**。协议以 `device` 标识设备。
- 一个 actor MAY 有多台设备；消息加密面向**设备**，不面向 actor。

### 算法套件（目标形态，混合后量子）

| 用途          | 算法                                         |
| ------------- | -------------------------------------------- |
| 密钥封装 KEM  | X25519 **+** ML-KEM-768（混合，类似 X-Wing） |
| 签名          | Ed25519 **+** ML-DSA-65（混合）              |
| 对称加密 AEAD | XChaCha20-Poly1305                           |
| 密钥派生      | HKDF-SHA-256                                 |
| 哈希          | SHA-256                                      |

- 混合构造：任一经典或后量子分量安全，整体即安全；两者 MUST 同时参与，不可仅用其一。
- 套件以字符串标识，如 `x25519+mlkem768/xchacha20poly1305/ed25519+ml-dsa65`，通过能力协商确定。

### 预密钥包

每台设备发布预密钥包（Prekey Bundle）：

```json
{
  "device": "d_9a",
  "suite": "x25519+mlkem768/xchacha20poly1305/ed25519+ml-dsa65",
  "ik_sig": "<Ed25519+ML-DSA 身份公钥>",
  "spk": "<签名预共享 KEM 公钥>",
  "spk_sig": "<对 spk 的签名>",
  "opk": ["<一次性 KEM 公钥>", "..."],
  "expires": 1730000000000
}
```

- `spk` MUST 由身份密钥签名，`spk_sig` 供接收方校验。
- `opk`（一次性预密钥）每次取用后作废，提升前向保密。

## 10.5 密钥分发帧

预密钥通过 `kind: "keys"` 帧在服务端目录中发布/获取（服务端只做信箱，不参与密钥推导）：

```json
{ "v": 1, "kind": "keys", "op": "publish", "bundles": [ /* Prekey Bundle */ ] }
{ "v": 1, "kind": "keys", "op": "fetch", "actors": ["u_7"], "devices": ["d_2"] }
{ "v": 1, "kind": "keys", "op": "bundle", "bundles": [ /* 返回的 Bundle */ ] }
```

- 服务端 MUST NOT 能验证或伪造签名密钥材料；它只存转发。
- 客户端 MUST 校验 `spk_sig`；对未知设备采用 TOFU（首次信任）+ 可选 pinning，密钥变更 SHOULD 告警。

## 10.6 单聊加密

1. 发送方对每个接收设备取预密钥包，做混合 KEM 封装，得到共享密钥 `ss`。
2. 生成随机消息密钥 `MK`（32 字节）。
3. 对每台设备：`KEK = HKDF(ss, info)`，`wrapped = AEAD(KEK, MK)`。
4. 用 `MK` 加密 `{type, root, body}`，AAD 绑定 `conv,id,from,ts,sender_device,epoch`。
5. 发送方用自己的设备密钥对 `(header, iv, ct)` 签名，防服务端篡改/冒充。

**前向保密**：目标形态采用双棘轮（Double Ratchet）在会话内演进密钥；本版本 MAY 先用固定会话密钥，SHOULD 尽快升级。

## 10.7 群聊加密

- **目标形态**：采用 MLS（RFC 9420，Message Layer Security）管理群密钥，PQ 安全通过其 ciphersuite 提供；`epoch` 即 MLS epoch。
- **过渡形态**：Sender Keys + 对成员设备 fanout 包裹 `MK`。
- 群成员变更 MUST 触发密钥轮换（新 `epoch`），确保离开者无法解密后续消息。
- 服务端 MUST NOT 参与群密钥派生。

## 10.8 `enc` 信封

`opaque` 模式下消息形如：

```json
{
  "v": 1,
  "kind": "message",
  "conv": "c_123",
  "id": "01J...",
  "from": "u_42",
  "ts": 1730000000123,
  "seq": 1024,
  "enc": {
    "v": 1,
    "suite": "x25519+mlkem768/xchacha20poly1305/ed25519+ml-dsa65",
    "epoch": 3,
    "sender_device": "d_9a",
    "iv": "base64",
    "ct": "base64",
    "keys": [
      { "device": "d_2", "kem_ct": "base64", "wrapped": "base64" },
      { "device": "d_5", "kem_ct": "base64", "wrapped": "base64" }
    ],
    "sig": "base64"
  }
}
```

- 明文部分仅 `type`/`root`/`body` 被移除，改为密文 `ct`；信封元数据（`conv/id/from/ts/seq`）保持明文以便路由与排序。
- 解密后得到的明文即为 `{type, root, body}`，随后按 [04](./04-content-types.md) 做本地降级。
- `keys[]` 为每台接收设备的包裹条目；多设备与自身其他设备的同步同样通过包裹实现。

## 10.9 元数据保护（路线）

本版本不隐藏以下明文元数据：`conv`、`from`、`ts`、`id`、`seq`、密文长度。

未来方向：

- 密封发送者（sealed sender），隐藏 `from`。
- 消息填充（padding）以掩盖长度。
- 会话级混淆与批量投递。

## 10.10 能力协商补充

`capabilities` 中新增：

```json
{
  "security": {
    "suite": "x25519+mlkem768/xchacha20poly1305/ed25519+ml-dsa65",
    "key_epoch": 3,
    "prekey_dir": true
  }
}
```

- `suite` MUST 双方一致，否则降级/拒绝。
- `key_epoch` 用于群密钥轮换对齐。

## 10.11 实施路线（与目标形态解耦）

1. **阶段 A**：TLS 全链路，`plaintext`。
2. **阶段 B**：单聊 E2EE（混合 PQ KEM + AEAD + 签名 + 多设备），`opaque`。
3. **阶段 C**：群聊 E2EE（MLS）。
4. **阶段 D**：元数据保护（sealed sender / padding）。

规范以目标形态（B/C 完成）为准；阶段仅指导实现顺序。

## 10.12 未决

- MLS 具体 PQ ciphersuite（依赖 IETF MLS PQ 标准化）。
- 密钥透明日志（Key Transparency）与跨设备信任。
- 后量子签名与密钥体积对帧大小的压力（需与 `max_frame_bytes` 协调）。
