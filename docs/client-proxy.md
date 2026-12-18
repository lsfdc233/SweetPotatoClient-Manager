# 客户端代理（Tailscale / Headscale）

## 两种模式

v0.3.2 起优先使用系统 Tailscale，没有可用系统客户端时使用 Manager 随包分发的轻量 tsnet 用户态客户端。

### system 模式

条件：本机安装官方 Tailscale for Windows，服务可用。

```text
Manager（工具页）
  → 调用本机 tailscale.exe
  → tailscale login --login-server=https://ily.lsfstudio.top:10226
  → 读取 hskey-authreq-...
  → 携带玩家名 + 登录 Cookie 上报 Bukkit
Bukkit 插件
  → 验证 Cookie
  → SSH 到 Headscale 主机
  → 确认/创建同名 Headscale 用户
  → headscale auth register --auth-id ... --user <玩家名>
Manager
  → 再查 tailscale status
  → 确认 BackendState=Running、IP 存在、ControlURL 为目标 Headscale
  → hosts: ce.lsfstudio.top → 100.64.0.1
```

### embedded 模式

条件：系统 Tailscale 未安装或服务不可用，或配置 `proxyPreferEmbedded: true`。

```text
Manager
  → 启动 Assets/spcm-tsnet.exe（tailscale.com/tsnet 用户态客户端）
  → 输出 AUTH_URL（hskey-authreq-...）
  → 携带玩家名 + Cookie + auth-id 上报 /api/v1/proxy/register
Bukkit 插件
  → 验证 Cookie → SSH Headscale → 创建用户 → auth register
tsnet
  → 进入 Running，获得 100.64.x.x
  → 建立本机回环 relay
Manager
  → 确认 READY 与所有 relay 成功
  → hosts: ce.lsfstudio.top → 127.0.0.1
```

默认转发：

```text
127.0.0.1:25555 → 100.64.0.1:25555
127.0.0.1:25565 → 100.64.0.1:25565
```

**为什么不是 100.64.0.1**：tsnet 是用户态网络栈，不创建系统 TUN/路由，系统应用不能直接访问 100.64.0.1；因此用回环端口转发 + hosts 指向 127.0.0.1。系统 Tailscale 模式仍然使用 100.64.0.1。

## 内嵌轻量客户端

- 源码 [`Native/spcm-tsnet/main.go`](../Native/spcm-tsnet/main.go)
- 构建脚本 [`Native/build-spcm-tsnet.ps1`](../Native/build-spcm-tsnet.ps1)
- 运行时 `Assets/spcm-tsnet.exe`，约 22 MB，随便携版和安装包分发
- Go 包：`tailscale.com/tsnet`（BSD-3-Clause；许可随包 `Assets/spcm-tsnet.LICENSE.txt`）
- 本地参考源码 `tailscale/` 只作为构建输入，已被 `.gitignore` 忽略，不提交上游仓库
- 状态目录：`%LOCALAPPDATA%\SweetPotatoClient-Manager\proxy\tsnet\<玩家名>`
- 使用 stdin 作为父子进程心跳：Manager 退出时 stdin 关闭，helper 自动退出
- 首次使用：tsnet 生成 `hskey-authreq-...` 并输出 `AUTH_URL`；注册成功后自动进入 Running
- 已有状态：再次开启直接进入 Running，无需重新注册

## 配置

```yaml
proxyLoginServer: https://ily.lsfstudio.top:10226
proxyEnabled: false
proxyAutoDns: true
proxyDnsHost: ce.lsfstudio.top
proxyDnsIp: 100.64.0.1
proxyEmbeddedRelays: "25555=25555,25565=25565"
proxyPreferEmbedded: false
```

- `proxyPreferEmbedded: true`：强制使用内嵌 tsnet，不调用系统 Tailscale。
- `proxyEmbeddedRelays`：`本机端口=目标端口`，逗号分隔；必须全部监听成功才写 hosts。
- `proxyAutoDns: false`：只建立代理，不修改 hosts。
- 需要其他端口时自行增加映射。

## hosts 权限

修改系统 hosts 需要管理员权限：

- Manager 已是管理员：直接写 hosts、备份 `.spcm.bak` 并刷新 DNS。
- 非管理员：生成一次性 PowerShell 助手，通过 `runas` 请求 UAC，只写 Manager 标记块。
- 用户取消 UAC：内嵌客户端连接和 relay 保持运行，工具页显示 DNS 覆盖失败，可稍后重试。
- 关闭代理只移除标记块；系统模式不执行 `tailscale down`；内嵌模式会结束 helper 并释放端口。

## 边界

- 内嵌客户端是用户态 tsnet，不是完整系统 Tailscale。
- 不创建 TUN/系统路由/MagicDNS/Exit Node/子网路由；只转发配置的本机端口。
- 开启代理期间需要保持 Manager 运行；退出 Manager 会结束 relay（游戏连接也会断开）。
- 不替代 Tailscale 登录页/浏览器认证。
- 不在 Manager 中保存 Headscale SSH 私钥；SSH 只在服务端插件内使用。
- 不自动修改 Headscale ACL、Exit Node 或路由策略。

## 实测记录

- 独立 tsnet helper：首次输出 `hskey-authreq-...`；通过 Headscale 注册后进入 Running，IP 100.64.0.8。
- Manager 全流程：AuthMe 登录 → `proxy/register` → Headscale 创建用户/注册节点 → tsnet Running → relay 成功。
- `127.0.0.1:35555` relay 请求 `https://ce.lsfstudio.top:25555/api/v1/health` 返回 ok。
- `127.0.0.1:35565` relay TCP 连通。
- 关闭代理后内嵌 helper 进程结束；测试节点/用户/DB/状态已清理。
- hosts 写入路径走 UAC，本机测试时未以管理员身份实际批准 UAC；逻辑覆盖正常路径、备份和取消。
