# 01. 术语

- **Peer（对端 / 后端实例）**
  一个 ChatProtocol 服务端实例。一个前端 MAY 同时绑定多个 peer，会话与序号按 peer 隔离。

- **Binding（绑定）**
  一段承载帧的传输通道（TCP 连接、WebSocket 连接、HTTP 轮询序列）。绑定只负责搬运字节，不改变语义。

- **Session（会话）**
  一次 `hello`/`welcome` 握手确立的逻辑连接，绑定到唯一 peer，由服务端分配 `session` 标识。

- **Conversation（会话 / 对话）**
  一组消息的逻辑容器，由 `conv` 标识，在同一 peer 内唯一。`conv` 对协议**不透明**；单聊、群聊的语义都由后端解释。

- **Frame（帧）**
  绑定层的最小传输单位：`u32 BE 长度 + UTF-8 JSON 载荷`。

- **Message（消息）**
  一条有类型、可被持久化与排序的内容或控制记录。见 [03-message-model.md](./03-message-model.md)。

- **Type（类型）**
  消息 body 的模式定义。

  - **Root type（根类型）**：`text`、`address`、`image`、`voice` 为内容根类型；`control` 为控制根类型。根类型 MUST 被所有实现支持，且 MUST NOT 声明降级目标。
  - **Derived type（派生类型）**：在根类型之上增加字段的类型（如 `video`、`file`、扩展类型）。派生类型 MUST 声明 `root`，其 body MUST 是根类型 schema 的超集。
  - **Extension type（扩展类型）**：由第三方以 JSON Schema 定义并注册的类型，用哈希标识。见 [06-extension-types.md](./06-extension-types.md)。

- **Degradation（降级）**
  接收方不支持某派生类型时，按该消息 `root` 声明的根类型解析其 body 的行为。降级由接收端本地完成。

- **Control message（控制消息）**
  根类型为 `control` 的消息，body 描述一个操作（撤回、已读、输入中等）。见 [05-control.md](./05-control.md)。

- **Capability（能力）**
  某端声明自己支持的类型、特性、会话种类与限制。见 [07-capabilities.md](./07-capabilities.md)。

- **Ephemeral（瞬时）**
  不分配序号、不被持久化、不进入历史的消息（如“正在输入”）。

- **Plaintext / Opaque（明文 / 不可读）**
  服务端是否能读取消息 body。由 `confidentiality` 能力表达，并为 E2EE 预留。

- **JCS**
  RFC 8785 JSON 规范化（JSON Canonicalization Scheme），用于扩展类型哈希与签名。

- **Account / 身份**
  一个公钥身份，绝对名称为其公钥指纹 `actor`。见 [11-identity.md](./11-identity.md)。

- **Agent（本地代理）**
  客户端侧常驻进程，持有身份、密钥、个人数据与连接状态；多个客户端通过本地绑定共享。见 [12-local-agent.md](./12-local-agent.md)。

- **Tenant（租户）**
  接入 Agent 的一个客户端应用实例。多个 tenant 可共享一条管道；一个 tenant 可被授权访问多个 account。

- **Grant（授权）**
  `tenant → account` 的访问许可，带作用域（`read`/`send`/`control`/`manage`）。

- **Local binding（本地绑定）**
  Agent 暴露给 tenant 的 IPC 承载（管道 / Unix 套接字）；帧与网络绑定一致。

- **Embedding（嵌入）**
  把服务端库链接进宿主进程、以内存调用代替 IPC 的方式。见 [12](./12-local-agent.md)。
