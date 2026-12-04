# ChatProtocol 测试客户端（单文件 exe + bat 启动器）

按 [catilgrass/chat-protocol](https://github.com/catilgrass/chat-protocol) 的 `SPEC/`（草案 v0.0.1）实现的
**测试用客户端 + 参考测试服务端**。发布产物是**一个自包含 exe**，不依赖已安装的 .NET，也不需要任何附属文件；
同目录再附两个 `.bat` 启动器，双击即可用。

```
dist\chatproto.exe          35.9 MB   win-x64, self-contained single file
dist\start.bat                       双击 → 菜单（一致性测试 / 自测 / 起服务端 / 连上去）
dist\chatproto.bat                   命令行包装器，转发任意参数
```

> **仓库里不含 `dist\`**：`dist/`、`bin/`、`obj/` 都在 `.gitignore` 里，36 MB 的二进制不进版本库。
> 跑一次 `pwsh build\publish-single-exe.ps1`（离线用 `-Offline`）就会生成上面三个文件；
> 也可以直接 `dotnet run --project src\ChatProtoTestClient -c Release -- conformance` 免构建验证。
> 想让人直接下载 exe，建议挂到本仓库的 GitHub Releases 而不是提交进树。

它既能连别人的服务端，也能自己起一个服务端，所以即使手上还没有任何 ChatProtocol 实现，也能立刻跑通并验证协议。

---

## 1. 快速开始

### 只想点鼠标

双击 `dist\start.bat`，出现菜单：

```
   1   conformance    run the spec conformance vectors
   2   selftest       built-in server + client, tcp/ws/http
   3   serve          start the built-in test server
   4   connect        connect and chat (interactive)
   5   fuzz           send malformed frames to a server
   9   help           list every command and option
   0   exit
```

- `1` 直接看一致性测试结果；`2` 跑完整端到端自测。
- `3` 起服务端（固定监听 `7480` / `7481`，`--echo` 会把消息也回显给自己，单客户端就能看效果）；
  再开一个 `start.bat` 选 `4`，端点直接回车用默认 `tcp://127.0.0.1:7480` 即可聊天。
- `4` 会在同目录生成 `chatproto-identity.json`，让 `actor` 跨次运行保持稳定（多客户端联调时更好用）。

> 菜单项之所以能这么省事，是因为它只是把命令行原样传给 `chatproto.exe`。
> 批处理里的提示文字刻意只用 ASCII：`.bat` 里写中文时，控制台代码页不同就会乱码。

### 想敲命令

`chatproto.bat` 是薄的参数转发器，**任意命令都能用**，也会正确返回退出码（可放进脚本/管道）：

```bat
:: 1) 规范一致性测试（向量已内嵌，离线可跑）
chatproto.bat conformance

:: 2) 端到端自测：起内置服务端 + 真客户端，跑全三种绑定
chatproto.bat selftest

:: 3) 自己起一个测试服务端
chatproto.bat serve --tcp-port 7480 --http-port 7481 --echo

:: 4) 连上去聊天（另一个终端）
chatproto.bat connect tcp://127.0.0.1:7480 -c general --auth hybrid
```

两个 `.bat` 都会**先定位自己所在目录**，所以从任何工作目录调用、或给它们建快捷方式都不会找不到 exe；
直接敲 `chatproto.exe ...` 当然也可以（等价）。

服务端启动后会打印可用的三个地址：

```
tcp://127.0.0.1:7480                     规范绑定（u32 大端长度 + UTF-8 JSON）
ws://127.0.0.1:7481/chat                 WebSocket 绑定，子协议 chatproto.v1
http://127.0.0.1:7481/chat               HTTP 绑定（POST + 长轮询）
```

进入 REPL 后，**不带 `/` 的行直接当文本消息发送**：

```
hello world
/address https://example.com 示例
/image https://cdn.example/a.webp 一只猫
/ext acme/poll poll-schema.json {"text":"午饭吃什么","options":["面","饭"]}
/typing start
/read
/quit
```

`/help` 列出全部命令。也可以用脚本批量发送（见 `examples/scenario.txt`）：

```bat
chatproto.exe connect ws://127.0.0.1:7481/chat -c general --script examples\scenario.txt
```

---

## 2. 命令一览

| 命令 | 作用 |
|---|---|
| `conformance` | 跑规范一致性向量 + 编解码/密码学自检（161 项） |
| `selftest` | 起内置服务端，用真客户端跑 TCP/WS/HTTP 全流程（110 项） |
| `serve` | 起内置测试服务端 |
| `connect` | 连接服务端：交互 REPL / 一次性发送 / 脚本场景 |
| `fuzz` | 对服务端发畸形与敌意帧，检查它按 §8.10 应答且不崩（15 项） |
| `hash` | 按 §6.4 计算扩展类型哈希 |
| `canon` | 打印 RFC 8785 (JCS) 规范化结果 |
| `render` | 解析消息信封并展示按根类型降级后的样子 |
| `keygen` | 生成 Ed25519 + ML-DSA-65 身份、actor、设备证书与 `auth` 负载 |
| `verifydoc` | 校验身份文档：`actor` 复算 + 签名 + 设备证书 |
| `sig` | 裸 Ed25519 签名/验签（调试 auth 用） |
| `vectors` | 打印内嵌的一致性向量 |
| `ulid` | 生成消息 id（ULID / UUIDv7） |

每个命令都有 `--help`。

### connect 常用参数

```
-c, --conv <id>        会话 id（默认 general）
--auth none|ed25519|hybrid   身份认证模式（hybrid = Ed25519 + ML-DSA-65）
--identity <file>      复用/保存身份，使 actor 跨进程稳定
--script <file>        跑场景脚本而不是交互
--send <text>          发一条就退出（- 表示读 stdin）
--auto-read            收到消息自动回已读
--trace                打印双向原始帧
--json                 只输出紧凑 JSON（便于管道处理）
--insecure             跳过 TLS 证书校验
```

### serve 常用参数

```
--listen <ep[,ep]>      例：127.0.0.1:7480, ws://127.0.0.1:7481/chat
--peer <id>             welcome 里的 peer 标识
--require-auth          拒绝无法验证 auth 的 hello
--echo                  把消息也回显给发送者（单客户端调试方便）
--lax                   放宽一致性校验（用来测客户端容错）
--latency <ms>          每个入站帧的额外延迟
--verbose               打印每帧
```

---

## 3. 实测结果

```
conformance   161 passed, 0 failed
selftest      110 passed, 0 failed   (tcp / ws / http 各 36 项 + 跨绑定一致性)
fuzz           15 passed, 0 failed
```

`conformance` 覆盖：

- **JCS（RFC 8785）**：数字按 ECMAScript `Number::toString` 序列化（含 `1e+21`、`5e-324`、`-0`、`2.2250738585072014e-308` 等 30 个边界）、字符串按 `JSON.stringify` 转义、对象按键的 UTF-16 码元排序、拒绝 NaN/Infinity 与孤立代理项、规范化幂等。
  期望值由独立的 ES6 实现（Node.js）生成后内嵌，不是"自己算完自己对"。
- **扩展类型哈希**：规范自带的 `ext-001`~`ext-003` 与负向向量 `ext-neg-001`，逐字节核对 `canonical` 与 `hash`；同名不同 schema 必须不同哈希。
- **消息信封与降级**：7 条 `msg-*` 向量，校验必填字段、`root` 合法、`expect.root` 一致、降级后能读到 `expect.degrade` 列出的字段、`seq` 规则（含 `read`/`typing` 不落库所以无 `seq`）。
- **帧编解码**：长度前缀按字节而非字符计、超长帧不读取负载就拒绝、截断帧报错、干净 EOF 返回 null。
- **Ed25519**：RFC 8032 §7.1 TEST 1–3 的推导/签名/验签，加上篡改必须失败、签名确定性。
- **身份链（SPEC/11）**：`actor = "ad1_" + SHA-256(JCS(identity_pubkey))` 可复算、身份文档签名、设备证书签名、auth 签名字节布局逐字节核对、换 peer 必须失败、超时必须失败、换 device 必须失败。

`selftest` 每种绑定都验证：握手与能力交集（五个根类型必须全在）、`seq` 单调、**同一 id 重发只回原 seq 且不产生第二条消息**、消息扇出、四根类型 + 派生类型 + 带哈希的扩展类型、扩展类型在另一端降级渲染、`typing` 无 `seq` 且 `ephemeral=true`、`read` 广播聚合值、`recall` 生效、撤回后再 `edit` 报 `already_recalled`、ping/pong、history 按 `seq` 升序、缺 `conv` → `invalid_message`、未知 kind → `unknown_kind`、超长 body → `body_too_large`、**断线重连 resume 保留 session 并补发离线消息**。

`fuzz` 覆盖：超长长度前缀、非 JSON 负载、JSON 数组当帧、零长帧、握手前发消息、错误版本、能力缺根类型、伪造身份文档、未知 kind（且之后连接仍可用）、两个帧合并成一次写入、一个帧拆成逐字节写入、重复 id、缺字段、撤回不存在的目标，最后确认服务端仍能正常服务。

---

## 4. 规范覆盖情况

| SPEC | 内容 | 状态 |
|---|---|---|
| 02 | 分层、帧格式、连接生命周期、握手、错误帧 | 完整 |
| 03 | 信封、ULID/UUIDv7、`seq` 分配、`id` 幂等、`ack`、历史、引用/提及 | 完整 |
| 04 | 四个内容根类型、内联 `image`/`voice`、`video`/`file` 派生类型、接收端降级 | 完整 |
| 05 | `recall`/`edit`/`read`(聚合)/`typing`/`delivered`、未知 op 保留、自定义 `ns/op` | 完整 |
| 06 | 扩展类型命名空间、JCS schema、SHA-256 哈希、同名不同哈希不互通 | 完整 |
| 07 | 客户端声明 / 服务端 offer / `effective` 交集、`caps` 动态更新、`limits` | 完整 |
| 08 | 裸 TCP 绑定、握手超时、ping/pong、有序性、背压、`resume` | 完整 |
| 09 | WebSocket（子协议 `chatproto.v1`）、HTTP（POST + 长轮询）、跨绑定一致性 | 完整 |
| 10 | `enc` 信封透传、`keys` 帧（publish/fetch/bundle）、机密性协商字段 | **部分**：不作 E2EE 加解密（阶段 B/C），只保证不破坏信封 |
| 11 | 身份=公钥、`actor` 指纹、设备证书、`auth` 签名、元数据键 | 完整 |

### 未实现：端到端加密（§10.6–10.7）

E2EE 需要 X25519 + ML-KEM-768 混合 KEM、双棘轮/MLS、以及规范尚未定稿的 MLS PQ ciphersuite。测试客户端目前**原样透传 `enc` 信封**（不解析、不降级、不改写），并在能力里如实声明 `confidentiality: plaintext`。规范 §10.11 本身就把它列为阶段 B/C，因此这不影响上面任何一致性结论。

---

## 5. 规范留白处的实现约定

草案里有几处没有定义，实现必须选一种。这里明确记录，便于对接其他实现：

1. **拉取历史没有请求帧**（§3.8 只定义了服务端 → 客户端的 `history`）。
   本实现约定客户端发 `{"v":1,"kind":"history","conv":"c_1","from_seq":0,"limit":100}` 作为请求，
   服务端用 §3.8 的 `history` 帧回应。这是 `kind` 层的复用，不改任何既有帧形状。

2. **`auth` 的 `peer_or_empty`**（§11.3）。
   客户端在发 `hello` 时还没收到 `welcome`，因此不知道 peer id，只能签**空 peer**。
   测试服务端先按 peer 绑定校验，失败再按空 peer 校验一次（并记日志）。若你的服务端强制 peer 绑定，
   就需要一次"先拿 peer、再握手"的额外往返，草案对此没有说明。

3. **混合签名如何拼接**（§10.4 只说算法，不说编码）。
   约定为 `Ed25519 签名(64B) || ML-DSA-65 签名(3309B)`，两者覆盖同一段字节。
   `auth.suite` 写 `"ed25519"` 时则只发前 64 字节，供还没上 ML-DSA 的服务端先行联调。

4. **HTTP 绑定的会话标识**。
   约定 `POST /chat/frames` 用 `X-ChatProto-Session` 头（或 `?session=`）指向会话，
   `GET /chat/frames` 用 `?session=`/`?cursor=`；`cursor` 按规范视为**不透明字符串**，客户端只回传不解释。

5. **服务端如何拿到身份文档**（§11.3 只说"若本地无该 actor，向客户端索取"）。
   为省一次往返，本测试客户端把 `identity_document`（含设备证书）直接放进 `hello`。
   这是 hello 的**新增可选字段**，按 §3.2 "未知顶层字段 MUST 被忽略" 的向前兼容原则，
   不认识它的服务端会安全忽略。

6. **控制操作先校验再 ack**。
   §3.5 说 `ack` 表示"服务端已持久化并分配 seq"。因此 `recall`/`edit` 的目标不存在、越权、
   超时窗等情况必须**先返回 `error`，不能先 ack 再报错**。
   （这一条是本项目 fuzz 用例 `recall of a missing target` 抓出来后修正的。）

---

## 6. 源码与构建

```
src/ChatProtoTestClient/
  Json/Jcs.cs            RFC 8785 规范化（含 ECMAScript 数字格式化）
  Json/Js.cs             无反射的 JSON 读写辅助
  Protocol/              帧编解码、信封、内容类型与降级、控制操作、能力、类型哈希、ULID
  Crypto/Ed25519.cs      RFC 8032 实现（BCL 没有 Ed25519）
  Crypto/Identity.cs     身份、actor、设备证书、auth 签名
  Crypto/IdentityStore.cs 身份持久化
  Bindings/              TCP / TLS、WebSocket、HTTP 三种绑定
  Server/                参考测试服务端（自带 HTTP/1.1 + RFC 6455 最小实现）
  Client/                客户端会话状态机、事件、重连
  Cli/                   各命令与 REPL
  Assets/                内嵌一致性向量（离线可用）
launcher/                 两个 bat 启动器（发布时会被复制到 dist\）
examples/                 场景脚本与扩展类型 schema 示例
build/publish-single-exe.ps1     单文件发布脚本（含复制启动器）
build/make-offline-runtime-packs.ps1  离线构建用的运行时包生成脚本
```

有网络时直接发布即可：

```powershell
pwsh build\publish-single-exe.ps1
```

**离线也能发布。** 单文件打包需要读取各框架的 `RuntimeList.xml`，而它藏在
`Microsoft.*.App.Runtime.win-x64` 包里。若 nuget.org 不可达，`-Offline` 会用本机已装的
.NET 运行时**就地生成**这些包（只作为构建输入，不随产物分发）：

```powershell
pwsh build\publish-single-exe.ps1 -Offline
```

发布脚本最后会把 `launcher\*.bat` 一并拷进输出目录，所以 `dist\` 出来就是可直接双击使用的一组文件。
启动器本身只是转发参数，不含任何逻辑，想改默认端口/默认 `--conv` 直接编辑 `launcher\start.bat` 即可。

开发时直接用 SDK 跑：

```powershell
dotnet run --project src\ChatProtoTestClient -c Release -- conformance
```

### 关于 Ed25519

.NET 10 的 BCL 提供 ML-DSA / ML-KEM，但**没有 Ed25519 和 X25519**。规范的身份链要求
`ed25519 + ml-dsa-65` 混合签名，所以本项目自带了一份 RFC 8032 实现，并用 RFC 官方测试向量
与自造的篡改/确定性用例验证。

它用 `BigInteger` 做域运算、标量乘是朴素 double-and-add，**不是常数时间**——这是协议测试工具，
不要用它保护真实密钥。生产实现请换用常数时间的库。

---

## 7. 已知限制

- 只实现了 `confidentiality: plaintext`（E2EE 见 §4）。
- `encodings` 只支持 `json`（§7.8 把 CBOR 列为未决）。
- 逐成员已读明细、sealed sender、消息填充等 §10.9 / §7.8 列为未决或路线图的内容未实现。
- 测试服务端把消息放在内存里，不持久化，重启即清空；它面向联调与一致性验证，不是生产服务端。
- 单文件发布目标为 `win-x64`；改 `-r` 可为其他平台发布（需要对应运行时包）。
