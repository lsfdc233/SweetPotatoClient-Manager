# 服务端内置 tsnet 节点（Bukkit 替代本机 Tailscale）

> 版本：插件 1.1.0；Manager 仍为 v0.3.2-03244（本次未发布新的 Manager 版本）  
> 部署时间：2026-12-18

## 目标

本机官方 Tailscale 需要 TUN/系统路由，会和代理/VPN 冲突；本机 100.64.0.1 实际上只需要把 25565 暴露给组网内玩家。

现在由 Bukkit 插件运行一个用户态 tsnet 节点：

- 插件启动 `spcm-tsnet.exe -serve`；
- tsnet 在 tailnet 内监听 `25565`；
- 收到连接后转发到本机 `127.0.0.1:25565`（Minecraft）；
- 不创建 TUN、不修改系统路由、不占用系统网络接口，因此可以和代理共存；
- 玩家仍然连接 `100.64.0.1:25565`。

测试节点 `100.64.0.10 / spcm-hina` 的上游问题（此前无法连接 .1）也随服务端迁移解决。

## 生产部署结果

Headscale 节点表（2026-12-18 21:51）：

```text
id 1  lsfdc-PC  given_name lsfdc-pc    100.64.0.15  Server  offline  ← 原官方 Tailscale 节点（保留作为回退）
id 15 lsfdc-pc  given_name lsfdc-pc-1  100.64.0.1   Server  online   ← Bukkit tsnet 节点（当前)
id 10 spcm-hina ...                    100.64.0.10  hina    offline
```

- 官方 Tailscale Windows 服务的状态文件不是 tsnet 的 `tailscaled.state`（实际目录有 `server-state.conf`、`profile-data` 等），无法直接复用。首次迁移采用：
  1. 通过插件交互登录注册新 tsnet 节点（id 15，初始 100.64.0.15）；
  2. 备份 `/var/lib/headscale/db.sqlite` 为 `/var/lib/headscale/db.sqlite.backup-before-tsnet-20261218-214451`；
  3. 在 Headscale 的 SQLite `nodes` 表里交换节点 1 与 15 的 `ipv4`/`ipv6`：
     - node 1 → `100.64.0.15` / `fd7a:115c:a1e0::f`
     - node 15 → `100.64.0.1` / `fd7a:115c:a1e0::1`
  4. 重启 `headscale.service` 使 netmap 生效。
- 当前系统 Tailscale 服务：`Stopped`、启动类型 `Manual`；OS 中已没有 `100.64.0.1` 的网卡地址。
- 插件配置 `plugins\SweetPotatoManagerBridge\config.yml` 的 `tsnet.enabled: true`，MCSManager 重启后已自动启动并验证：
  - `SERVE_OK listen=25565 local=127.0.0.1:25565`
  - `SERVE_READY ip=100.64.0.1 listen=25565 local=127.0.0.1:25565`
  - 一个独立 tsnet 测试节点 `spcm-tsnet-probe4` 输出 `PROBE_OK target=100.64.0.1:25565`（注册后 IP 100.64.0.8，已删除）。
- 测试节点/用户 `SpcmTsnet_` 已清理；没有改动真实玩家记录。
- 服务端 HTTP `https://ce.lsfstudio.top:25555/api/v1/health` 仍正常。

## 插件实现

- `TsnetService.java`：停止系统 Tailscale（`sc stop`、`sc config ... start= demand`）；准备 helper；启动 `-serve`；转发并解析日志；关闭 stdin 退出；`/spcmbridge tsnet start|stop|status`。
- Helper 源码 `D:\lsfdc\Projects\SweetPotatoClient-Manager\Native\spcm-tsnet\main.go` 增加 `-serve`、`-listen-port`、`-local-target`；内置进插件 jar 资源 `spcm-tsnet.exe`。
- 配置节 `tsnet:`；`stateDir=tsnet-server` 下已有 `tailscaled.state`，服务器重启已实测可自动重连为 100.64.0.1。
- 旧的插件 jar 备份：`D:\lsfdc\Services\神秘红薯服务器\spcm-bridge\dist\SweetPotatoManagerBridge-pre-tsnet.jar`。
- 当前部署 jar：`plugins\SweetPotatoManagerBridge.jar`（1.1.0）。

## 回滚

需要恢复本机官方 Tailscale 时（会重新引入 TUN/代理冲突）：

1. RCON 或控制台执行 `spcmbridge tsnet stop`。
2. 把实际配置 `tsnet.enabled` 设为 `false`（避免下次重启自动启动）。
3. 恢复 Headscale 节点 IP（先备份当前 DB）：
   - node 1 → 100.64.0.1 / `fd7a:115c:a1e0::1`
   - node 15 → 100.64.0.15 / `fd7a:115c:a1e0::f`
   - `systemctl restart headscale`
4. 启动系统 Tailscale 服务：`Start-Service Tailscale`（可用管理员执行 `sc.exe config Tailscale start= auto` 恢复自动启动）。
5. 如需旧插件：把 `SweetPotatoManagerBridge-pre-tsnet.jar` 放回 `plugins\SweetPotatoManagerBridge.jar`；旧 jar 不包含 tsnet。
6. 旧官方节点状态（node 1）仍在，只是 IP 改为 .15；可重新连接回退。

## 限制

- tsnet 节点只监听 tailnet :25565；不会暴露 25555 或其他端口。
- 没有 TUN/全局路由，`tailscale status` 不会显示该 tsnet 节点；以插件日志和 Headscale 节点列表为准。
- Headscale IP 交换为一次性运维操作，不是插件自动行为；插件本体仍只用 SSH/CLI 做用户/设备注册和预授权（当前状态复用）。
- 如果以后 tsnet 状态丢失，需要重新注册新节点并再次迁移 .1，或者在 `tsnet.authKey` 填 Headscale preauth key；首次注册不自动生成 key。
- MCSManager 需保持 SYSTEM 运行权限以管理 Tailscale 服务和插件数据目录。
