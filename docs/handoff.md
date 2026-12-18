# 当前状态与交接

> 功能版本：`v0.3.2-03222`  
> 项目路径：`D:\lsfdc\Projects\SweetPotatoClient-Manager`  
> 整理时间：2026-12-18

## 1. v0.3.2-03222

- 玩家端无需安装官方 Tailscale：Manager 内置 `Assets/spcm-tsnet.exe`（基于 `tailscale.com/tsnet` 的用户态轻量客户端，约 22 MB）。
- 客户端代理选择：
  - 有可用系统 Tailscale：使用官方 CLI + hosts `ce.lsfstudio.top → 100.64.0.1`；
  - 否则或 `proxyPreferEmbedded=true`：使用内嵌 tsnet + 本机回环 relay + hosts `ce.lsfstudio.top → 127.0.0.1`。
- 默认内嵌 relay：`25555=25555,25565=25565`；可通过 `proxyEmbeddedRelays` 调整。全部 relay 监听成功才写 hosts。
- Manager 启动内嵌 helper 后解析 `hskey-authreq-...`，通过 `/api/v1/proxy/register` 上报玩家名 + Cookie；服务端插件 SSH 到 Headscale 创建用户并 `headscale auth register`。
- 已验证 Manager 全流程：AuthMe 登录 → 内嵌节点注册（100.64.0.8）→ 本地 35555 relay 访问登录服务器健康接口 → 35565 relay TCP 连通 → 关闭代理后 helper 退出。
- 测试 Headscale 节点/用户、AuthMe 测试账号、MySQL 测试日志、内嵌状态已清理。
- 内嵌源码：`Native/spcm-tsnet/main.go`；构建：`Native/build-spcm-tsnet.ps1`；许可：`Assets/spcm-tsnet.LICENSE.txt`；上游 `tailscale/` 本地源码已 `.gitignore`。
- 构建产物：
  - `神秘红薯管理器 v0.3.2-03222.exe`：67.30 MB，SHA-256 `7693e9c5dcdf8ea5225adf742cc78dd64a18da7a9066bf13621a487feab807a4`
  - `dist/SweetPotatoClient-Manager-v0.3.2-03222.zip`：96.82 MB，SHA-256 `da9c6c8beabe4db3f3c6424dcfef8de1332fa5f2b60e5a182ecea45d300c10ba`
  - 应用目录 537 文件（含 helper 与许可），安装包签名 Valid。

## 2. 服务端插件

- 源码：`D:\lsfdc\Services\神秘红薯服务器\spcm-bridge`
- 部署：`plugins\SweetPotatoManagerBridge.jar`
- 监听 `0.0.0.0:25555`，TLS 使用 TrustAsia 正式证书 `spcm-tls.p12`。
- MySQL `sweetpotato_manager`；表 `spcm_players` / `spcm_player_logs` / `spcm_sessions`。
- `/api/v1/proxy/register` 验证 Cookie 后 SSH 到 Headscale（`81.70.182.215:213`），执行用户查询/创建、设备注册。
- SSH 源密钥 `headscale_id_ed25519`，插件运行时生成 SYSTEM 专用副本 `headscale_runtime_key`。
- 管理员命令：`spcmbridge firewall`（已执行，TCP 25555 入站规则已添加）。
- 公网 `https://ce.lsfstudio.top:25555/api/v1/health` 已用系统信任的正式证书验证返回 ok。

## 3. 运行状态

- 服务器由 MCSManager 托管并自动重启；当前已加载最新插件（含代理注册与 firewall 命令）。
- 当前系统 Tailscale 1.106.6 已连接 `https://ily.lsfstudio.top:10226`，地址 `100.64.0.1`。
- 内嵌 tsnet 使用独立节点状态；系统 Tailscale 与内嵌模式互不覆盖。
- 内嵌 helper 通过 stdin 与 Manager 进程绑定；Manager 退出会结束 relay，因此开启内嵌代理期间需保持 Manager 运行。
- hosts 写入需要 UAC；当前开发机未批准写入测试，但系统模式下由 `HostsOverrideService` 支持管理员/非管理员 UAC 两条路径。

## 4. 待办/注意

1. 推送 `v0.3.2-03222` commit、tag，构建并发布 Release（便携 ZIP + 安装包）。
2. 服务器插件源码/文档已更新；本轮未修改服务器插件 JAR 的新增需求（v0.3.2 仅 Manager 侧内嵌客户端）。
3. hosts 覆盖首次使用需确认 UAC。
4. 内嵌模式只转发配置端口，不提供全局系统 VPN、Exit Node、MagicDNS 或子网路由。
5. 不要提交 `tailscale/`、`signing/`、`dist/`、`PCL-CE/`、`git/` 或服务器 SSH 私钥。
