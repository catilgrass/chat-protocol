# ChatProtocol 正式后端（C#）

一个可持久化、可配置、可部署的 ChatProtocol 后端，复用 `implementations/dotnet-testclient` 的协议引擎
（帧编解码、握手、能力协商、control、history、resume、tcp/ws/http 绑定）。

## 与测试服务端的区别

|      | `dotnet-testclient serve` | 本后端                               |
| ---- | ------------------------- | ------------------------------------ |
| 定位 | 一致性/联调测试           | 长期运行的正式后端                   |
| 存储 | 纯内存，重启即空          | JSON 快照，重启恢复                  |
| 配置 | 命令行                    | appsettings.json + 环境变量 + 命令行 |
| 退出 | —                         | 捕获 Ctrl+C/SIGTERM，退出前落盘      |

## 运行

```bash
dotnet run --project ChatServer -c Release
```

默认监听（见 `ChatServer/appsettings.json`）：

```
tcp://0.0.0.0:7480
ws://0.0.0.0:7481/chat
http://0.0.0.0:7481/chat
```

客户端连接示例：

```bash
chatproto connect tcp://127.0.0.1:7480 -c general --auth none --actor u_me
```

## 配置

优先级：默认值 → `appsettings.json` → 环境变量 `CHATPROTO_*` → 命令行。

```json
{
  "peer": "srv-a",
  "host": "0.0.0.0",
  "tcpPort": 7480,
  "httpPort": 7481,
  "enableTcp": true,
  "enableWebSocket": true,
  "enableHttp": true,
  "requireAuth": false,
  "echoToSender": false,
  "verbose": false,
  "maxFrameBytes": 16777216,
  "maxBodyBytes": 65536,
  "recallMaxAgeMs": 120000,
  "dataFile": "data/store.json",
  "snapshotIntervalMs": 5000
}
```

常用命令行：

```
--peer <id>              welcome 里的 peer 标识
--host <addr>            绑定地址
--tcp-port <port>        规范 TCP 绑定（0 = 随机端口）
--http-port <port>       WebSocket + HTTP 绑定
--no-tcp / --no-ws / --no-http
--require-auth           拒绝无法验证 auth 的 hello
--echo                   把消息回显给发送者（调试用）
--data <file>            快照文件
--snapshot-interval <ms> 自动落盘间隔（0 = 只在退出时保存）
```

环境变量：`CHATPROTO_PEER`、`CHATPROTO_HOST`、`CHATPROTO_TCP_PORT`、`CHATPROTO_HTTP_PORT`、
`CHATPROTO_REQUIRE_AUTH`、`CHATPROTO_ECHO`、`CHATPROTO_VERBOSE`、`CHATPROTO_MAX_BODY_BYTES`、
`CHATPROTO_DATA_FILE`、`CHATPROTO_SNAPSHOT_INTERVAL_MS`。

## 持久化

- 快照文件默认 `data/store.json`，写入是**原子**的（写 `.tmp` 再替换）。
- 启动时读取并 `Restore` 到内存存储，`seq`、已读位置、撤回状态、actor 全部保留。
- 周期性落盘（默认 5s）+ 退出时再落一次。
- 只持久化有 `seq` 的普通消息；`ephemeral`（如 `typing`）不落盘。
- 这是“够用”的持久化：崩溃最多丢最近一个间隔内的消息。需要强一致时，后续可替换成 SQLite
  等实现（存储接口已经集中在 `MessageStore`）。

## 结构

```
ChatServer/
  Program.cs          宿主：加载配置、恢复快照、起服务、自动落盘、优雅退出
  ServerConfig.cs     配置加载（文件/环境变量/命令行）
  SnapshotStore.cs    JSON 快照读写
  ChatServer.csproj   ProjectReference 到 ChatProto.Core + ChatProto.Server（不引用 Client）
```

## 说明

- 本后端只引用 `ChatProto.Core`（协议/编解码/加密/绑定）与 `ChatProto.Server`（服务端引擎），
  **完全不引用 `ChatProto.Client`**，客户端与服务端之间没有任何相互引用。
- 共享代码的注入点只有 `MessageStore.Restore` 与 `TestServer.Start(options, log, store)` 两个新增重载。
- 当运行时不支持 ML-DSA 时，混合身份验签会**安全地失败**（返回 false），不会让服务端崩溃；
  需要完整混合身份时请在支持 ML-DSA 的运行时上运行。
