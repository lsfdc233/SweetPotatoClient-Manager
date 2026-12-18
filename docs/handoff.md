# 当前状态与交接

> 功能版本：`v0.3.2-03233`  
> 项目路径：`D:\lsfdc\Projects\SweetPotatoClient-Manager`  
> 整理时间：2026-12-18

## 1. v0.3.2-03233

- 开启代理**不修改 hosts / DNS**；删除 `HostsOverrideService` 与 hosts 相关配置、UI。
- 成功条件：隧道已连接且 `100.64.0.1:25565` TCP 可连接。
  - 系统 Tailscale 模式：Tailscale 已连接目标 Headscale 后直接 TCP 探测。
  - 内嵌 tsnet 模式：helper 通过 tsnet Dial `100.64.0.1:25565`，输出 `PROBE_OK` 才成功。
- 启动、安装、工具、关于页移除大段功能说明小字，仅保留必要状态/字段/按钮。
- 保留内嵌轻量 tsnet 客户端（`Assets/spcm-tsnet.exe`，约 22 MB，基于 `tailscale.com/tsnet`）。
- 系统 Tailscale 优先；没有时自动使用内嵌客户端；`proxyPreferEmbedded=true` 可强制内嵌。
- 内嵌模式保留本机回环转发（`proxyEmbeddedRelays`，默认 25555、25565），但不写 hosts。
- 验证：
  - 独立 helper 注册后 Running，输出 `PROBE_OK target=100.64.0.1:25565`。
  - 系统 Tailscale `100.64.0.1:25565` TCP 可达；Manager 开启成功并确认 hosts 未被修改。
  - 此前内嵌 Manager 全流程（AuthMe → proxy/register → Headscale → Running → relay）已验证。
  - 测试节点/用户、AuthMe 账号、MySQL 测试日志、内嵌状态已清理。
  - `dotnet build` 通过，`Tests/Updates.Tests.csproj` 全部通过。
- 构建产物：
  - `神秘红薯管理器 v0.3.2-03233.exe`：67.32 MB，SHA-256 `a4100f2ba6b693e1bd83b70531af03ed5f20637489b1d813ee2f17b1d70a8eb2`
  - `dist/SweetPotatoClient-Manager-v0.3.2-03233.zip`：96.82 MB，SHA-256 `42b2a72fe5d0af02a88b9ae40d8884ab37a4846fe81d4e4bf13c2adf35167ee5`
  - 应用目录 537 文件，含 helper 与许可；安装包/应用签名 Valid。

## 2. 服务端插件

- 源码：`D:\lsfdc\Services\神秘红薯服务器\spcm-bridge`
- 部署：`plugins\SweetPotatoManagerBridge.jar`
- 监听 `0.0.0.0:25555`，正式 TrustAsia 证书 `spcm-tls.p12`。
- MySQL `sweetpotato_manager`；表 `spcm_players` / `spcm_player_logs` / `spcm_sessions`。
- `/api/v1/proxy/register` 验证 Cookie 后 SSH 到 Headscale 创建用户并注册设备。
- SSH 源密钥 `headscale_id_ed25519`；运行时 SYSTEM 专用副本 `headscale_runtime_key`。
- 命令 `spcmbridge firewall` 已执行，公网 25555 入站规则已添加。
- 公网 `https://ce.lsfstudio.top:25555/api/v1/health` 正常。

## 3. 运行环境

- 服务器由 MCSManager 托管并自动重启，当前加载最新插件。
- 系统 Tailscale 1.106.6 已连接 `https://ily.lsfstudio.top:10226`，地址 `100.64.0.1`。
- 内嵌 helper 通过 stdin 与 Manager 绑定；Manager 退出会结束 relay。
- 不再需要 UAC 写 hosts；Manager 不修改 system DNS。
- 内嵌状态目录：`%LOCALAPPDATA%\SweetPotatoClient-Manager\proxy\tsnet\<玩家名>`。

## 4. 待办/注意

1. 推送 `v0.3.2-03233` commit/tag，发布 Release（便携 ZIP + 安装包）。
2. 内嵌模式是用户态 tsnet，只转发配置的本机端口，不提供全局系统 VPN/Exit Node/MagicDNS/子网路由。
3. 内嵌模式开启期间需保持 Manager 运行。
4. 不要提交 `tailscale/`、`signing/`、`dist/`、`PCL-CE/`、`git/` 或服务器 SSH 私钥。
