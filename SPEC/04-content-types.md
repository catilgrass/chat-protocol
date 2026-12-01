# 04. 内容类型与降级

## 4.1 四个内容根类型（强制支持）

所有实现 MUST 支持四个内容根类型。它们没有降级目标（`root == type`）。

### text

```json
{ "type": "text", "root": "text", "body": { "text": "你好", "lang": "zh" } }
```

| 字段   | 必填 | 说明            |
| ------ | ---- | --------------- |
| `text` | 是   | 纯文本，UTF-8   |
| `lang` | 否   | BCP 47 语言标签 |

### address（纯 HTTP 链接）

```json
{
  "type": "address",
  "root": "address",
  "body": { "url": "https://example.com/a", "title": "示例" }
}
```

| 字段    | 必填 | 说明             |
| ------- | ---- | ---------------- |
| `url`   | 是   | 绝对 HTTP(S) URL |
| `title` | 否   | 展示标题         |

`address` 是**纯链接**，不承载地理坐标、邮寄地址等语义。需要这些语义时使用扩展类型。

### image

图片既可以**引用链接**，也可以**内联为对象**（见 4.2）。

```json
{
  "type": "image",
  "root": "image",
  "body": {
    "url": "https://cdn.example/i/a.webp",
    "width": 1280,
    "height": 720,
    "mime": "image/webp",
    "alt": "示例图片",
    "thumbnail_url": "https://cdn.example/i/a.thumb.webp"
  }
}
```

```json
{
  "type": "image",
  "root": "image",
  "body": {
    "data": { "base64": "iVBORw0KGgo...", "mime": "image/png" },
    "width": 64,
    "height": 64,
    "alt": "表情"
  }
}
```

| 字段               | 必填   | 说明                      |
| ------------------ | ------ | ------------------------- |
| `url`              | 二选一 | 图片绝对 URL              |
| `data`             | 二选一 | 内联对象，见 4.2          |
| `width` / `height` | 否     | 像素尺寸                  |
| `mime`             | 否     | MIME 类型（`url` 形式时） |
| `sha256`           | 否     | 内容完整性校验            |
| `alt`              | 否     | 替代文本                  |
| `thumbnail_url`    | 否     | 缩略图 URL                |

`url` 与 `data` MUST 至少存在其一。同时存在时 `url` 为规范来源，`data` 为降级副本。

### voice

```json
{
  "type": "voice",
  "root": "voice",
  "body": {
    "url": "https://cdn.example/v/a.m4a",
    "duration_ms": 4200,
    "mime": "audio/mp4",
    "transcript": "转写文本（可选）"
  }
}
```

| 字段          | 必填   | 说明                      |
| ------------- | ------ | ------------------------- |
| `url`         | 二选一 | 音频绝对 URL              |
| `data`        | 二选一 | 内联对象，见 4.2          |
| `duration_ms` | 否     | 时长                      |
| `mime`        | 否     | MIME 类型（`url` 形式时） |
| `sha256`      | 否     | 内容完整性校验            |
| `transcript`  | 否     | 语音转写                  |

`url` 与 `data` MUST 至少存在其一。

## 4.2 内联对象（inline data）

`image` / `voice` 允许把小体积内容直接作为对象随消息传输，而不是只给一个链接：

```json
"data": {
  "base64": "iVBORw0KGgo...",
  "mime": "image/png",
  "size": 1234,
  "sha256": "..."
}
```

| 字段     | 必填 | 说明                           |
| -------- | ---- | ------------------------------ |
| `base64` | 是   | 标准 Base64（无换行）内容      |
| `mime`   | 是   | MIME 类型                      |
| `size`   | 否   | 原始字节数                     |
| `sha256` | 否   | 原始字节的 SHA-256（十六进制） |

设计意图：

1. `image` / `voice` 是 IM 的**绝对必要元素**，因此被定为根类型，不可降级。
2. 但只要客户端能接收字节，就能“接收”图片/语音——即便它无法渲染，也能保存为 Base64 对象。
3. 小图/短语音 MAY 内联；大内容 SHOULD 走 `url`，服务端可下发体积阈值与协议上限。

约束：

- 内联内容受 `limits.max_body_bytes` 限制；超出 MUST 报 `body_too_large`。
- 同时提供 `url` 与 `data` 时，`url` 为规范来源，`data` 为降级副本；接收方任选其一即可展示。
- 未来可协商二进制内联（非 Base64）编码，由 `capabilities.encodings` 扩展。

## 4.3 标准派生类型

规范定义以下标准派生类型。实现 MAY 不支持；不支持时按 `root` 降级。

### video（root = address）

```json
{
  "type": "video",
  "root": "address",
  "body": {
    "url": "https://cdn.example/v/a.mp4",
    "title": "示例视频",
    "mime": "video/mp4",
    "width": 1920,
    "height": 1080,
    "duration_ms": 12300,
    "poster_url": "https://cdn.example/v/a.jpg"
  }
}
```

不支持 `video` 的接收方按 `address` 解析，得到 `url` 与 `title`。

### file（root = address）

```json
{
  "type": "file",
  "root": "address",
  "body": {
    "url": "https://cdn.example/f/a.pdf",
    "title": "报告.pdf",
    "name": "报告.pdf",
    "size": 204800,
    "mime": "application/pdf"
  }
}
```

## 4.4 降级规则

1. 消息信封的 `root` MUST 为五种根之一。
2. 派生/扩展类型的 `body` MUST 是 `root` schema 的超集：根类型的所有必填字段必须在 body 中存在且同义。
3. 接收方不认识 `type`（无该类型或其 `type_hash` 不匹配）时：
   - MUST 按 `root` 的 schema 解析 body；
   - MUST 忽略不认识的字段；
   - MUST NOT 因未知字段而拒收。
4. 降级在**接收端本地**完成，服务端无需理解 body。
5. 若消息带 `enc`（E2EE），服务端 MUST NOT 尝试降级或改写 body；降级由持有明文密钥的端点完成。

> 结论：因为 body 是根 schema 的超集，**任何实现都能对本协议的任何消息做本地降级**，无需服务端参与，也无需类型注册表的完整信息。

## 4.5 扩展类型

任意可降级的上级类型都以扩展类型实现，见 [06-extension-types.md](./06-extension-types.md)。

示例：扩展类型 `acme/poll` 声明 `root = text`，body 在 `text` 基础上增加 `options` 数组；不支持投票的客户端降级为显示 `text` 中的标题。
