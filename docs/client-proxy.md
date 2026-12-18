# 客户端代理（Tailscale / Headscale）

> v0.3.2-03233：开启代理**不修改 hosts**，仅建立并验证隧道，确保 `100.64.0.1:25565` 可连接。

> v0.3.2-03244：内嵌模式开启时通过 UAC 临时向回环接口添加 `100.64.0.1/32`，helper 以 `-bind-ip 100.64.0.1` 监听本机端口并经 tsnet 转发，普通程序可直接连接 `100.64.0.1:25565`。关闭时移除回环地址；仍不修改 hosts/DNS。

## 两种模式

### system 模式

本机官方 Tailscale 已安装且服务可用时：

```text
Manager → tailscale login --login-server=https://ily.lsfstudio.top:10226
→ 获取 hskey-authreq-...
→ 上报 /api/v1/proxy/register（玩家名 + Cookie）
→ Bukkit 插件 SSH 到 Headscale 创建用户并 auth register
→ Manager 确认 Tailscale 已连接目标 Headscale
→ TCP 探测 100.64.0.1:25565
→ 成功即开启；不修改 hosts
```

### embedded 模式

官方 Tailscale 不可用，或 `proxyPreferEmbedded: true` 时：

```text
Manager 启动 Assets/spcm-tsnet.exe（tailscale.com/tsnet）
→ 输出 AUTH_URL（hskey-authreq-...）
→ 上报 /api/v1/proxy/register
→ Bukkit 插件 SSH 注册 Headscale 设备
→ tsnet Running（获得 100.64.x.x）
→ 建立本机回环 relay（默认 25555、25565）
→ helper 通过 tsnet 直接探测 100.64.0.1:25565
→ 输出 PROBE_OK 才判定开启成功
→ 不修改 hosts
```

默认转发：

```text
100.64.0.1:25555 → 100.64.0.1:25555
100.64.0.1:25565 → 100.64.0.1:25565
```

监听地址由 `proxyEmbeddedBindIp` 控制（默认 `100.64.0.1`，需要 UAC 添加回环别名）；设为 `127.0.0.1` 可避免 UAC，但只能由本机回环地址访问。不会写入系统 DNS 或 hosts。`proxyEmbeddedRelays` 可调整端口。

## 内嵌客户端

- 源码 [`Native/spcm-tsnet/main.go`](../Native/spcm-tsnet/main.go)
- 构建 [`Native/build-spcm-tsnet.ps1`](../Native/build-spcm-tsnet.ps1)
- 运行时 `Assets/spcm-tsnet.exe`（约 22 MB，随便携版/安装包）
- 基于 `tailscale.com/tsnet`，BSD-3-Clause，许可 `Assets/spcm-tsnet.LICENSE.txt`
- 本地 `tailscale/` 源码只是构建输入，已被 `.gitignore` 忽略
- 状态目录：`%LOCALAPPDATA%\SweetPotatoClient-Manager\proxy\tsnet\<玩家名>`
- stdin 作为父子心跳；Manager 退出时 helper 自动退出
- 首次：tsnet 输出 `hskey-authreq-...`；已注册状态再次开启直接 Running

## 配置

```yaml
proxyLoginServer: https://ily.lsfstudio.top:10226
proxyEnabled: false
proxyDnsIp: 100.64.0.1
proxyEmbeddedRelays: "25555=25555,25565=25565"
proxyEmbeddedBindIp: 100.64.0.1
proxyPreferEmbedded: false
```

- `proxyPreferEmbedded: true`：强制内嵌 tsnet，不调用系统 Tailscale。
- `proxyEmbeddedRelays`：`本机端口=目标端口`，逗号分隔；必须全部监听成功才继续验证。
- `proxyEmbeddedBindIp`：内嵌 helper 的本地监听地址，默认 `100.64.0.1`；开启时通过 UAC 临时添加到回环接口。
- `proxyEnabled` 表示上次开启状态；Manager 退出后内嵌 helper 会结束，需要再次开启。
- 不再有 hosts / DNS 覆盖配置项；旧配置中的相关字段会被忽略。

## 成功条件

- 系统模式：Tailscale 已连接目标 Headscale，且 `100.64.0.1:25565` TCP 可连接。
- 内嵌模式：tsnet Running，全部本地 relay 监听成功，且 helper 输出 `PROBE_OK target=100.64.0.1:25565`。
- 任一条件失败会给出错误，不会标记代理开启成功。

## 边界

- 内嵌客户端是用户态 tsnet，不是完整系统 VPN；只通过临时回环别名暴露 `100.64.0.1:25565`（及配置端口），不创建 TUN、不注入其他 Tailnet 路由/MagicDNS/Exit Node/子网路由。
- 不修改 hosts，不改变系统 DNS。
- 开启内嵌代理期间需要保持 Manager 运行；退出 Manager 会结束 relay。
- 不替代 Tailscale 登录页/浏览器认证。
- 不在 Manager 中保存 Headscale SSH 私钥；SSH 只在服务端插件内使用。

## 实测记录

- 独立 helper：注册后 Running；`PROBE_OK target=100.64.0.1:25565`。
- Manager 内嵌全流程：AuthMe 登录 → `/api/v1/proxy/register` → Headscale 注册节点 → tsnet Running → 本机 35555 relay 请求登录服务器健康接口成功 → 35565 relay TCP 连通。
- 系统 Tailscale 本机 `100.64.0.1:25565` TCP 可达。
- 关闭代理后内嵌 helper 退出。
- 测试 Headscale 节点/用户、AuthMe 账号、MySQL 日志、内嵌状态已清理。
- 未修改 hosts。
