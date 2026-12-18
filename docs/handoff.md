# 当前状态与交接

> 功能版本：`v0.3.1-03118`  
> 项目路径：`D:\lsfdc\Projects\SweetPotatoClient-Manager`  
> 整理时间：2026-12-18

## 1. v0.3.1-03118

- Manager 启动、安装、工具、关于四页按首页/`docs/DESIGN.md` 重构。
- 工具页新增客户端代理（Tailscale/Headscale），Manager 只调用本机官方 Tailscale，不内置/不打包。
- 首次启动仍为两阶段：整合包/仓库；玩家/服务器/TLS/开发人员模式。
- 每次启动上报、AuthMe 登录/注册、Cookie 续期/过期重登录、MySQL 日志继续保留。
- 关于页可修改登录服务器地址/TLS。
- 服务端使用 TrustAsia 签发的 `ce.lsfstudio.top` 正式证书（插件 `spcm-tls.p12`；旧自签备份 `spcm-tls-selfsigned.bak`）。
- 构建产物：
  - `神秘红薯管理器 v0.3.1-03118.exe`：61.05 MB，SHA-256 `2046c5381362fb5d01f13a17804f29fba476dc90034be5719af9188b883f9082`
  - `dist/SweetPotatoClient-Manager-v0.3.1-03118.zip`：87.98 MB，SHA-256 `123a6641b08b3eac6e8e425d22d5289c8adc5cfd40a7363090965b9ba665e4c7`

## 2. 服务端插件

- 源码：`D:\lsfdc\Services\神秘红薯服务器\spcm-bridge`
- 部署：`plugins\SweetPotatoManagerBridge.jar`
- 配置/运行时数据：`plugins\SweetPotatoManagerBridge\`
- 监听 `0.0.0.0:25555`，TLS 使用 `spcm-tls.p12`。
- MySQL：`sweetpotato_manager`，表 `spcm_players` / `spcm_player_logs` / `spcm_sessions`。
- AuthMe `online-mode=false` 登录、注册；`online-mode=true` 直接签发 Cookie。
- 代理接口 `POST /api/v1/proxy/register`：校验 Cookie，SSH 到 `81.70.182.215:213` 执行 Headscale CLI。
- SSH 密钥源：`headscale_id_ed25519`，由插件在 SYSTEM 进程内复制为 `headscale_runtime_key` 并限制 ACL。
- Headscale 已测试：创建用户 `SpcmProbe_` 与无效 auth-id 注册链路；测试用户/记录已清理。

## 3. 当前运行方式

- 服务器由 MCSManager 托管并自动重启，实例配置 `D:\lsfdc\Services\mcsmanager\daemon\data\InstanceConfig\106e22d11d174fcd908068ce3e4ae193.json`。
- 当前实例 `startCommand` 使用 `./jdk-25.0.5.0.3/bin/java.exe`；为兼容已有防火墙规则，已复制一份 JDK 到同目录 `jdk-25\`。
- 最新插件包含管理员命令：`spcmbridge firewall`（通过 RCON 执行可添加 TCP 25555 入站规则）。目标服务器当前可能仍有玩家在线，重启/执行前先 `list` 检查。
- 重启：通过 RCON `stop` 后 MCSManager 会自动以当前实例命令重新启动；启动约 3–4 分钟。
- 公网端点：`https://ce.lsfstudio.top:25555/api/v1/health`。本机/证书链测试正常；发布前如仍不通先执行插件 firewall 命令并确认路由器 TCP 25555 转发。

## 4. 已发现并修复

- `mods/tacz-neoforge-1.21.1-1.2.0-hotfix.jar` 是 Git LFS pointer，已用同 SHA-256 的 `.jar.disabled` 原件恢复。
- 旧自签证书已替换为正式证书；Manager 证书校验支持系统信任链和旧自签指纹兜底。
- `ServerLinkService` 上报/登录/代理注册均保留 Cookie 失效重登录逻辑。

## 5. 待办/注意

1. 确认公网 `ce.lsfstudio.top:25555` 可达（若不通：路由器 TCP 25555 转发 + `spcmbridge firewall`/管理员防火墙规则）。
2. 服务器无人时可执行正式重启，确保加载最新插件 jar。
3. Manager 便携版已构建；发布后推送 main、tag `v0.3.1-03118` 并上传 Release/便携 ZIP/安装包。
4. 客户端代理依赖本机官方 Tailscale；hosts 写入需要 UAC。当前机器已连接 `https://ily.lsfstudio.top:10226`，IP `100.64.0.1`。
5. 登录测试账号和代理测试用户已清理；不要提交 `signing/`、`dist/`、`PCL-CE/`、`git/` 或服务器 SSH 私钥。
