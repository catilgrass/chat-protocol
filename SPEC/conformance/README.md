# 一致性测试向量

本目录提供跨语言实现共用的测试向量。任何语言的标准实现都必须能通过这些向量，才能声明“与规范一致”。

## 向量清单

| 文件 | 用途 |
|---|---|
| `type-hashes.json` | 扩展类型哈希与 JCS 规范化 |
| `messages.json` | 消息信封的解析、根类型与降级判定 |

## 1. 类型哈希（`type-hashes.json`）

对每个 vector：

1. 解析 `schema` 为 JSON 对象。
2. 用 JCS（RFC 8785）规范化，得到字节串。
3. 断言其等于 `canonical`（逐字节）。
4. 计算：

   ```
   hash = HEX( SHA-256( UTF8("chatproto-ext-v1") || 0x00
                      || UTF8(name)          || 0x00
                      || UTF8(canonical) ) )
   ```

5. 断言 `hash` 与该 vector 的 `hash` 完全一致（小写十六进制，64 字符）。

- `ext-neg-001` 与 `ext-001` 同名、schema 不同，哈希 MUST 不同。任意两个不同 `(name, canonical)` 产生相同哈希即视为实现错误。
- 实现 MUST 使用固定盐 `chatproto-ext-v1`；salt 参与拼接，因此盐不同必然互不兼容。

## 2. 消息与降级（`messages.json`）

对每个 vector：

1. 校验信封必填字段（见 `03-message-model.md`）。
2. 断言 `root` 属于 `{text, address, image, voice, control}`。
3. 断言 `expect.root == message.root`。
4. **降级测试**：假设接收方不支持 `message.type`（或其 `type_hash` 不匹配）：
   - 按 `root` 的 schema 解析 `body`；
   - 断言 `expect.degrade` 中列出的字段都能从 `body` 取到；
   - 忽略未知字段且不得报错。
5. 断言 `expect.seq_required`：
   - 服务端落库消息（`ephemeral=false`）MUST 分配 `seq`；
   - `ephemeral=true` 或 `expect.seq_required=false` 时 MUST 不分配 `seq`。

- `msg-extension-poll` 的 `type_hash` 与 `type-hashes.json` 的 `ext-001` 一致；实现可交叉引用验证哈希链路。
- `msg-control-read-aggregate` 使用聚合已读结构；单聊中 `readers` 取值 0 或 1。

## 3. 编码往返（可选但推荐）

- 将任一 vector 的 `message` 序列化为 UTF-8 JSON，再解析回对象，断言内容等价（键顺序无关，值相等）。
- 对帧（`02-architecture.md`）做 `u32 BE 长度 + payload` 的打包/解包往返，断言长度与字节一致。

## 4. 判定

实现满足以下全部条件，方可声明通过：

- 所有 `type-hashes.json` 向量通过（含负向向量）。
- 所有 `messages.json` 向量通过（含降级与 `seq` 规则）。
- 若实现 E2EE，`10-security.md` 的 `enc` 字段与 AAD 绑定规则须另有对应向量（后续补充）。
