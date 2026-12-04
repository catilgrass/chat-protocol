# ChatProtocol 规范

- 状态：**Draft（草案）**
- 版本：`0.0.1`
- 关键词：MUST / MUST NOT / SHOULD / SHOULD NOT / MAY，含义遵循 [RFC 2119](https://www.rfc-editor.org/rfc/rfc2119)。

本规范描述 ChatProtocol 的**目标形态**。实现可以分阶段推进，但协议语义以本文档为准，不以阶段为准。

## 范围

ChatProtocol 是一套语言无关、传输无关的聊天语义协议，用于连接任意前端与任意后端。

- 它定义**语义层**（消息、类型、控制操作、能力协商）与**规范编码**（规范化 JSON 与类型哈希）。
- 它定义**规范绑定**（裸 TCP），并提供 WebSocket / HTTP 作为兼容绑定（browser 等无法直连 TCP 的场景）。
- 它**不**定义账户系统、鉴权、管理权限、多设备历史同步策略等业务策略，这些由后端自行决定。

```
前端/UI/TTY/Stdout ──绑定──> ChatProtocol 语义层 ──绑定──> 后端/MCP/集群/Socket
```

## 文档

| 文档                                             | 内容                                         | 状态 |
| ------------------------------------------------ | -------------------------------------------- | ---- |
| [01-terminology.md](./01-terminology.md)         | 术语定义                                     | 草案 |
| [02-architecture.md](./02-architecture.md)       | 分层、peer、帧格式、连接生命周期             | 草案 |
| [03-message-model.md](./03-message-model.md)     | 消息信封、ID、序号、幂等、生命周期           | 草案 |
| [04-content-types.md](./04-content-types.md)     | 内容根类型、标准派生类型、降级规则           | 草案 |
| [05-control.md](./05-control.md)                 | `control` 根、标准控制操作、瞬时/状态语义    | 草案 |
| [06-extension-types.md](./06-extension-types.md) | 扩展类型命名空间、JSON Schema、哈希计算      | 草案 |
| [07-capabilities.md](./07-capabilities.md)       | 握手中的能力协商、非对称能力、群聊能力       | 草案 |
| [08-binding-tcp.md](./08-binding-tcp.md)         | 裸 TCP 规范绑定                              | 草案 |
| [09-binding-ws-http.md](./09-binding-ws-http.md) | WebSocket / HTTP 兼容绑定                    | 草案 |
| [10-security.md](./10-security.md)               | 机密性、E2EE 信封、ML-KEM 路线               | 草案 |
| [11-identity.md](./11-identity.md)               | 身份=公钥、认证、设备证书、展示元数据        | 草案 |
| [12-local-agent.md](./12-local-agent.md)         | 本地代理（IPC/多租户）与服务端嵌入（库/FFI） | 草案 |
| [13-reuse-rola.md](./13-reuse-rola.md)           | 可复用的 ROLA 现有实现（相对路径对照）       | 草案 |
| [conformance/](./conformance/README.md)          | 一致性测试向量                               | 草案 |

## 设计原则

1. **根类型最小且强制**：`text`、`address`、`image`、`voice` 是所有 IM 的交集，任何实现 MUST 支持，因此它们不可降级。
2. **降级在接收端完成**：派生类型声明 `root`，其 body 是根类型 schema 的超集；接收方不认识派生类型时按根类型解析。服务端无需理解 body。
3. **控制与内容分离**：内容消息承载用户内容；`control` 消息承载状态变更与协议操作。
4. **协议不定义管理权限**：任何越权判断（撤回他人消息、禁言、踢人）由服务端依据身份裁决，协议只负责传输意图。
5. **传输无关**：同一份帧可跑在裸 TCP、WebSocket、HTTP 上；语义不随绑定变化。
6. **承载不对称**：客户端以本地代理进程（IPC）保护身份、密钥与个人数据；服务端以嵌入库（进程内调用）获取吞吐。二者共享同一份线协议，但 embedding 方式不同，见 [12](./12-local-agent.md)。
