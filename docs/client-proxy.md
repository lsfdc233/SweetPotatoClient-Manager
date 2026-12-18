# 客户端代理（Tailscale / Headscale）

## 设计原则

**Manager 不内置、不打入安装包、不作为二进制分发 Tailscale。**

Tailscale 是系统级网络客户端，包含服务、虚拟网卡、控制协议和系统 DNS 交互；把它嵌入 WinUI 进程既增加更新/签名负担，也容易造成“两个 Tailscale”冲突。Manager 只做**外部客户端编排器**：

```text
Manager（工具页）
  → 调用本机官方 tailscale.exe
  → 读取 tailscale login 的 auth-id
  → 携带玩家名 + 登录 Cookie 上报 Bukkit
Bukkit 插件
  → 验证 Cookie
  → SSH 到 Headscale 主机
  → 确认/创建同名 Headscale 用户
  → headscale auth register --auth-id ... --user <玩家名>
Manager
  → 再查 tailscale status
  → 确认 BackendState=Running、IP 存在、ControlURL 为目标 Headscale
  → 在本机 hosts 写入 ce.lsfstudio.top → 100.64.0.1
```

目标登录服务器默认：

```text
https://ily.lsfstudio.top:10226
```

等效命令：

```powershell
tailscale login --login-server=https://ily.lsfstudio.top:10226
```

## 前置条件

- 本机已安装官方 Tailscale for Windows，且 `Tailscale` 系统服务正在运行。
- 可以从本机访问 Headscale 控制服务器。
- Manager 已登录 SweetPotato 登录服务器（有有效 Cookie）。

当前检测路径：

```text
C:\Program Files\Tailscale\tailscale.exe
```

同时在 `PATH` 中查找。未安装时只显示安装按钮并打开官方下载页，不自动下载/解压 Tailscale。

## 首次开启

1. 工具页读取 `tailscale status --json` 与 `tailscale debug prefs`。
2. 若已经连接且 `ControlURL == proxyLoginServer`：
   - 不重复登录；
   - 直接确认 IP，进入 DNS 覆盖。
3. 否则启动 `tailscale login --login-server=<proxyLoginServer>`。
4. 从 CLI 输出/注册 URL 中解析 `hskey-authreq-…`。
5. 调用 `POST /api/v1/proxy/register`：

```json
{
  "playerName": "LiSFeDCo_",
  "cookie": "…",
  "authId": "hskey-authreq-…",
  "timestamp": "…",
  "device": { "deviceId": "…" }
}
```

6. 服务端校验 Cookie 后通过 SSH 执行 Headscale CLI；成功返回 `registered`、`userName`、`userCreated`。
7. Manager 轮询 `tailscale status --json`，确认已连接目标 Headscale。
8. 写入 hosts：

```text
# SPCM-PROXY-BEGIN
100.64.0.1 ce.lsfstudio.top
# SPCM-PROXY-END
```

9. `ProxyEnabled=true` 写入 `config.yaml`。

Cookie 过期时管理器会重新登录后重试注册请求。

## 关闭

工具页“关闭并恢复 DNS”只移除上述 hosts 标记块并设置 `ProxyEnabled=false`，**不会退出 Tailscale，也不会断开现有 Tailscale 连接**。避免误断用户的其他组网。

## hosts 权限

修改系统 hosts 需要管理员权限。Manager 本身不要求以管理员身份运行：

- 已是管理员：直接写 hosts，保留 `.spcm.bak` 备份并刷新 DNS。
- 非管理员：生成一次性 PowerShell 助手，通过 `runas` 请求 UAC，只写入 Manager 标记块。
- 用户取消 UAC：不影响 Tailscale，工具页显示 DNS 覆盖未应用；可稍后重试。

## 不负责的事

- 不替代 Tailscale 登录页/浏览器认证。
- 不管理 Headscale ACL、Exit Node、子网路由或 MagicDNS。
- 不使用 Tailscale 官方 SaaS 登录；`--login-server` 指向指定 Headscale。
- 不做多账户切换/注销其他设备；当前目标是本机管理员注册一台设备。

## 验证

- 已安装且连接到目标 Headscale：状态显示 Running/IP/控制服务器。
- 已连接其他控制服务器：再次开启会尝试切换到目标服务器。
- 未安装或服务停止：给出明确状态和处理入口。
- 注册失败、Cookie 过期、Tailscale 未返回 auth-id：均给出可读错误，不写 hosts。
- UAC 取消不会破坏 hosts 其他条目。
