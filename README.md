# centrifugo-dotnet

[中文](#中文) · [English](#english)

`centrifugo-dotnet` 是一个面向即时通信联调的 .NET Framework 4.5.2 控制台示例项目。它演示如何登录主平台、获取 Centrifugo 连接票与频道订阅票、建立 `centrifuge-json` WebSocket 连接、订阅个人通知频道，并端到端验证 `notification.created` 推送。

项目同时包含一个轻量级 C# 客户端库，负责连接、订阅、心跳、断线重连和 publication 接收。

## 中文

### 功能

- 使用账号密码登录主平台
- 获取并刷新 Centrifugo 连接票
- 按频道获取订阅票
- 建立 Centrifugo v6 JSON WebSocket 连接
- 订阅个人通知频道：`$user:{userId}:notifications`
- 接收并打印实时 publication
- 向自己发送带唯一标记的通知，验证端到端推送
- 连接票过期前主动换票并重建会话
- 支持从 `App.config` 或命令行参数读取配置

### 项目结构

```text
.
├── App.config                         # 本地运行配置示例
├── PlatformApi.cs                     # 主平台 HTTP API 封装
├── Program.cs                         # 控制台联调入口与自测流程
├── centrifugo-dotnet.csproj           # 控制台项目
├── centrifugo-dotnet.slnx             # Visual Studio 解决方案
├── docs/
│   └── 连接逻辑.md                    # 主平台、浏览器和仿真客户端的票据与频道说明
└── src/
    └── Centrifugo.Client/
        ├── CentrifugoClient.cs        # Centrifugo JSON 客户端实现
        └── Centrifugo.Client.csproj
```

### 技术栈

- C# / .NET Framework 4.5.2
- `System.Net.WebSockets.ClientWebSocket`
- `Newtonsoft.Json 13.0.3`
- Centrifugo v6 JSON 协议
- 主平台 HTTP API

### 连通流程

```text
账号密码
  -> POST /api/sys/v1/auth/login
  -> access_token + user.id

access_token
  -> GET /api/rtm/v4/token
  -> 连接票 + Centrifugo WebSocket 地址

access_token + channel
  -> GET /api/rtm/v4/subscription-token
  -> 频道订阅票

WebSocket
  -> connect(连接票)
  -> subscribe(channel, 订阅票)
  -> 接收 publication

POST /api/rtm/v4/notices/self
  -> 主平台落库并通过 Centrifugo publish
  -> 客户端收到 notification.created
```

三种票据的用途：

| 票据 | 用途 | 是否可直接用于 Centrifugo |
| --- | --- | --- |
| 平台 `access_token` | 调用主平台登录与 RTM 接口 | 否 |
| 连接票 | 建立 Centrifugo 连接，包含用户信息 | 是 |
| 频道订阅票 | 订阅指定频道，按频道单独签发 | 是 |

连接票默认有效期通常为 600 秒。本项目在连接票接近过期时重新换票并重建连接。订阅票和连接票均不应硬编码到代码或公开仓库中。

### 环境要求

- Windows
- Visual Studio 或兼容 MSBuild 的构建环境
- .NET Framework 4.5.2 Developer Pack
- 可访问的主平台与 Centrifugo 服务

主平台与 Centrifugo 环境需要：

- `ITP_RTM_ENABLED=true`
- `ITP_CENTRIFUGO_TOKEN_SECRET` 与 Centrifugo 的 `hmac_secret_key` 一致
- `ITP_CENTRIFUGO_API_KEY` 与 Centrifugo 的 `http_api.key` 一致
- Centrifugo 已启动，并开放公开 WebSocket 地址

### 运行

#### 1. 配置运行参数

修改 `App.config`：

```xml
<appSettings>
  <add key="PlatformBaseUrl" value="http://127.0.0.1:8000" />
  <add key="CentrifugoWsUrl" value="ws://127.0.0.1:8010/connection/websocket" />
  <add key="Username" value="测试账号" />
  <add key="Password" value="测试密码" />
</appSettings>
```

请替换为实际联调地址和账号，不要提交真实生产账号或密码。

也可以直接传入命令行参数：

```powershell
centrifugo-dotnet.exe --platform http://127.0.0.1:8000 --ws ws://127.0.0.1:8010/connection/websocket --user 测试账号 --password 测试密码
```

命令行参数优先于 `App.config` 中的同名配置。

| 参数 | 对应配置 | 必填 |
| --- | --- | --- |
| `--platform` | `PlatformBaseUrl` | 是 |
| `--ws` | `CentrifugoWsUrl` | 否；未设置时使用主平台返回的地址 |
| `--user` | `Username` | 是 |
| `--password` | `Password` | 是 |

#### 2. 编译并运行

使用 Visual Studio 打开 `centrifugo-dotnet.slnx`，选择 `Debug` 配置并运行；或使用 MSBuild：

```powershell
msbuild centrifugo-dotnet.slnx /t:Build /p:Configuration=Debug
.\bin\Debug\centrifugo-dotnet.exe
```

### 验证结果

成功时控制台会输出：

```text
已登录 user.id=...
WebSocket ws://...
频道 $user:...:notifications
已连接 client=...
已订阅 $user:...:notifications
已请求自测通知 id=... push_delivered=true
收到 channel=$user:...:notifications event_type=notification.created
自测通过：已收到 notification.created
```

程序会继续保持连接；按 `Ctrl+C` 退出。

| 退出码 | 含义 |
| --- | --- |
| `0` | 收到本次标记的自测通知，联调通过 |
| `2` | 缺少平台地址或登录账号密码 |
| `3` | 登录、换票、连接、订阅或发送通知失败 |
| `4` | 等待超时或未收到本次标记的通知 |

### 作为库使用

示例中的 `Centrifugo.Client` 可用于其他 .NET Framework 项目：

```csharp
using (var client = new CentrifugoClient())
{
    client.Log = Console.WriteLine;

    client.ConnectionTokenProvider = async () =>
        (await platformApi.GetConnectionAsync(accessToken).ConfigureAwait(false)).Token;

    client.SubscriptionTokenProvider = async channel =>
        (await platformApi.GetSubscriptionAsync(accessToken, channel).ConfigureAwait(false)).Token;

    client.PublicationReceived += (sender, publication) =>
    {
        Console.WriteLine("channel=" + publication.Channel);
        Console.WriteLine(publication.Data);
    };

    await client.RunAsync(
        "ws://127.0.0.1:8010/connection/websocket",
        new[] { "$user:123:notifications" },
        cancellationToken);
}
```

连接前需要配置：

- `ConnectionTokenProvider`：每次连接前获取新的连接票
- `SubscriptionTokenProvider`：订阅每个频道前获取对应频道的订阅票
- `PublicationReceived`：处理接收到的实时数据

协议细节与频道边界请参考：[docs/连接逻辑.md](docs/连接逻辑.md)。

### 常见问题

**提示“即时通信未开启”**  
确认主平台的 `ITP_RTM_ENABLED=true`，并检查 `/api/rtm/v4/token` 是否返回 `enabled: true`。

**提示“订阅票为空”**  
确认频道名称正确，并确认换订阅票接口已返回有效 token。

**局域网或其他设备无法连接**  
不要在客户端使用 `127.0.0.1`；使用客户端能够访问的 Centrifugo 公网或局域网地址，并检查防火墙与代理配置。

**收到通知后浏览器会话被踢下线**  
联调账号应使用独立测试账号。平台启用单会话限制时，同一账号再次登录可能使现有会话失效。

**收到 `notification.created` 超时**  
检查通知是否落库、主平台是否配置实时通信 API Key、Centrifugo 是否收到 HTTP publish，以及客户端是否成功订阅个人通知频道。

### 安全说明

- 不要提交生产账号、密码、Centrifugo HMAC secret 或 HTTP API key。
- 建议在本机配置或受控部署环境中管理运行参数。
- 平台 `access_token`、连接票和订阅票均应动态获取，不应静态存储。
- 本项目是联调示例，不应作为生产 SDK 的完整实现；生产接入应增加证书校验、配置脱敏、重试策略和结构化日志。

## English

### Overview

`centrifugo-dotnet` is a .NET Framework 4.5.2 console sample for integrating with a platform that uses Centrifugo realtime messaging. It logs in to the platform, obtains a Centrifugo connection token and channel subscription token, subscribes to a personal notifications channel, sends a self-test notification, and verifies that `notification.created` is received in real time.

The repository also contains a small C# client library under `src/Centrifugo.Client` for Centrifugo v6 JSON protocol operations.

### Features

- Platform login with username and password
- Connection-token refresh
- Per-channel subscription tokens
- Centrifugo v6 JSON WebSocket connection
- Personal notification-channel subscription
- Publication event handling and reconnection
- End-to-end self-test with a unique notification marker
- Configuration through `App.config` or command-line arguments

### Requirements

- Windows
- Visual Studio or another MSBuild-compatible build environment
- .NET Framework 4.5.2 Developer Pack
- A reachable platform API and Centrifugo server

### Run

Update `App.config` or pass command-line options:

```powershell
centrifugo-dotnet.exe --platform http://127.0.0.1:8000 --ws ws://127.0.0.1:8010/connection/websocket --user TEST_USER --password TEST_PASSWORD
```

Command-line values take precedence over `App.config` values.

Build and run with Visual Studio, or use MSBuild:

```powershell
msbuild centrifugo-dotnet.slnx /t:Build /p:Configuration=Debug
.\bin\Debug\centrifugo-dotnet.exe
```

The program subscribes to `$user:{userId}:notifications`, sends a self-test notification through the platform API, and waits up to 20 seconds for the matching `notification.created` publication.

### Configuration

| Option | Setting | Required |
| --- | --- | --- |
| `--platform` | `PlatformBaseUrl` | Yes |
| `--ws` | `CentrifugoWsUrl` | No |
| `--user` | `Username` | Yes |
| `--password` | `Password` | Yes |

`CentrifugoWsUrl` takes precedence over the WebSocket URL returned by the platform. Do not use `127.0.0.1` when the client is running on another machine or the Centrifugo server is remote.

### Security

Do not commit real account passwords, Centrifugo secrets, or HTTP API keys. Obtain short-lived tokens dynamically and keep production secrets in local or deployment-specific secret management.
