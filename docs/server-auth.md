# 服务器登录、上报与 Cookie

> 代码基线：`main`，覆盖 Manager 与 Bukkit 插件 `SweetPotatoManagerBridge`。

## 配置字段

`Config/config.yaml` 增加：

```yaml
repository: https://git.lsfstudio.top:21619/LiSFeDCo/SweetPotatoClient.git
serverAddress: ce.lsfstudio.top:25555
serverTls: true
serverCookie: ""
serverCookieExpiresAt: ""
deviceId: "随机 UUID"
serverCertificateSha256: "CEFB9FAE45D8A534C8C3A1F100BFA2515F51AE95F78FC18BEE4A2A276A78825C"
```

- `repository` 是整合包 Git 仓库地址；旧版 API 地址会被转换为默认 Git 地址。
- `serverAddress` 只保存 `host:port`，支持 IPv6 `[::1]:25555`。
- `serverTls=true` 生成 `https://host:port`；`false` 生成 `http://host:port`。
- `serverCookie` 登录成功后写入；`serverCookieExpiresAt` 为服务端 UTC 到期时间。
- 玩家名或服务器地址/TLS 改变会清除旧 Cookie。

## 首次启动 / 初始化

1. **整合包与仓库弹窗**
   - 整合包路径
   - Git 仓库地址（默认 `https://git.lsfstudio.top:21619/LiSFeDCo/SweetPotatoClient.git`）
2. **玩家与服务器弹窗**
   - 玩家名
   - 服务器地址（默认 `ce.lsfstudio.top:25555`）
   - TLS（默认开启）
   - 开发人员模式

两次确认写入 `config.yaml`。配置未完成时不会自动弹登录密码框。

## 每次启动

`MainWindow` 初始化完成后调用 `EnsureServerSessionAsync`：

1. `POST /api/v1/report`，`boot=true`，发送玩家名、UTC 时间、设备信息；如果已有 Cookie，一并发送供服务端判断是否可复用。
2. 服务端响应：
   - `authenticated=true`：已完成本次上报，随后用 Cookie 调 `POST /api/v1/session` 验证。
   - `login_required`：Manager 弹窗输入 AuthMe 密码，`POST /api/v1/login`（`boot=true`）。
   - `registration_required`：Manager 引导调用 `POST /api/v1/register`（`boot=true`）。
   - `cookie_expired`：Manager 清除 Cookie，弹窗重新登录。
3. 登录/注册成功后，Manager 写入 Cookie，并用 `POST /api/v1/session` 上报玩家名 + Cookie。
4. 后续非 boot 通信必须同时上报玩家名和 Cookie；服务端返回 `cookie_expired` 时 Manager 重走登录。

每次启动都会有一条 `report` 日志和递增的 `reportNumber`；登录尝试每次产生 `loginNumber` 和登录日志。

## 设备信息

`device_json` 包含：`deviceId`（本地生成并写入配置）、`machineName`、`os`、`osArchitecture`、`processArchitecture`、`appVersion`、`clientVersion`。IP 取 TCP 对端地址（插件默认 `trustProxy=false`）。

## TLS

默认服务器使用自签证书。Manager 的 `HttpClientHandler` 优先接受系统信任链；自签时只接受 `serverCertificateSha256` 固定的证书。默认证书：

```text
CN=ce.lsfstudio.top
SAN: ce.lsfstudio.top, localhost, 127.0.0.1
SHA-256: CEFB9FAE45D8A534C8C3A1F100BFA2515F51AE95F78FC18BEE4A2A276A78825C
```

## 关于页

“关于”页新增“SweetPotato 登录服务器”卡片：

- 编辑 `host:port`
- 开启/关闭 TLS
- 预览生成的 `https://` / `http://` 地址
- 保存并重新连接；地址或 TLS 变化清空旧 Cookie

## 服务端

参见服务器目录 `spcm-bridge/README.md`。接口：

```text
GET  /api/v1/health
POST /api/v1/report
POST /api/v1/login
POST /api/v1/register
POST /api/v1/session
```

MySQL 表：`spcm_players`、`spcm_player_logs`、`spcm_sessions`。密码日志仅写随机盐 + SHA-256，Cookie 只写 SHA-256 哈希。

## AuthMe / online-mode

- 当前服务器 `online-mode=false`，使用 AuthMe：`isRegistered`、`checkPassword`、`registerPlayer`。
- `online-mode=true`：上报和 `/login` 直接签发 Cookie，不要求 AuthMe 密码；`/register` 返回 `registration_not_required`。实际进服由正版验证负责。
- AuthMe 通过反射调用，不硬绑定具体版本；AuthMe 未就绪返回 `503 authme_unavailable`。
