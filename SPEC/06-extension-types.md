# 06. 扩展类型

## 6.1 目标

扩展类型让任意第三方定义可降级的新消息类型，并依靠哈希保证“双方指的是同一种类型”。

- 扩展类型**必须**声明降级目标根类型（`root`）。
- 两个实现只有在该类型的 **schema 哈希完全一致** 时，才可认为它们是同一类型。

## 6.2 命名空间

- 类型名格式：`namespace/name`，例如 `acme/poll`、`org.example/sticker`。
- `namespace` SHOULD 为反向域名或全局唯一标识；协议不做强制注册，只做命名空间隔离。
- 不带 `/` 的名字保留给协议标准类型（如 `text`、`video`、`control`），扩展类型 MUST NOT 使用。

## 6.3 Schema

- 使用 JSON Schema（建议 2020-12）子集描述 `body`。
- 为保证可降级，schema MUST 包含：

  ```json
  {
    "type": "object",
    "x-root": "text",
    "properties": { "...": {} },
    "required": ["..."]
  }
  ```

- `x-root` 取值 MUST 为内容根类型之一（`text`/`address`/`image`/`voice`）。
- 若 `x-root` 为 `text`，则 schema MUST 要求 `text` 字段；为 `address`/`image`/`voice` 时同理要求对应根类型的必填字段。
- 允许的 JSON Schema 关键字由一致性测试向量约束；实现 SHOULD 至少支持：`type`、`properties`、`required`、`items`、`enum`、`oneOf`、`anyOf`、`$ref`（同文档内）。

## 6.4 哈希计算

扩展类型哈希 MUST 按以下方式计算，输出小写十六进制：

```
salt    = UTF8("chatproto-ext-v1")
name    = UTF8(type_name)                 // 例如 "acme/poll"
schema  = UTF8(JCS(schema))               // RFC 8785 规范化后的 schema
sep     = 0x00

type_hash = HEX( SHA-256( salt || sep || name || sep || schema ) )
```

- `salt` 固定为 `chatproto-ext-v1`（随协议主版本变化时更新）。
- `JCS(schema)` 为对 schema JSON 对象做 RFC 8785 规范化的字节串。
- 分隔符 `0x00` 防止拼接歧义。
- 任一处（name、schema 任一字段、salt）不同，哈希即不同。

示例（示意，哈希值以实际计算为准）：

```
type_name = "acme/poll"
schema    = {"type":"object","x-root":"text","properties":{...},"required":["text"]}
type_hash = "3f9c...e1"   // 64 位十六进制，共 64 字符
```

## 6.5 协商

- 双方在能力协商中各自提供支持的扩展类型集合：`{ "<type_name>": "<type_hash>", ... }`。
- 只有**同名且同哈希**的类型才可被用于发送与渲染。
- 若发送方使用了接收方不支持或哈希不一致的扩展类型，接收方 MUST 按该消息 `root` 降级解析 body（body 本就是根 schema 超集）。
- 同名不同哈希视为**不同类型**，MUST NOT 互通。

## 6.6 版本演进

- 修改扩展类型的 schema MUST 产生新哈希；这等价于“新类型版本”。
- 允许同一 `namespace/name` 在协商中出现多个哈希，代表多个兼容/不兼容版本；双方取交集。
- 已发布哈希 MUST 视为不可变。

## 6.7 与服务端的关系

- 服务端 MAY 不理解扩展类型 body（尤其在 `confidentiality = opaque` 时）。
- 服务端 MUST 能透明转发、存储与按 `seq` 排序它，无需校验扩展 schema。
- 若服务端需做降级、搜索或索引，则要求 `confidentiality = plaintext` 且实现了解该扩展；否则不得改写 body。
