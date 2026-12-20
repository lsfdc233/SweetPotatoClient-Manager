# 当前状态与交接

> 功能版本：`v0.3.3-03320`（Issue #5 第一阶段）  
> 项目路径：`D:\lsfdc\Projects\SweetPotatoClient-Manager`  
> 整理时间：2026-12-18

## 1. v0.3.2-03244 诊断与修复

### v0.3.3-03320 追加

- 首页启动/齿轮组合按钮、快捷设置 Flyout；游戏身份与登录身份分离；内存/Java/自动代理/启动后最小化。
- `GameSession` 重写：阶段、取消、窗口检测、返回游戏、日志缓冲、自动代理所有权。
- 侧栏合并为「游戏设置」：启动设置 + 游戏设置（options.txt/TOML 编辑、只读 JSON、哈希冲突保护、备份校验）。
- Issue #5 的 mrpack/CurseForge 导入与部分高级项未实现；详见根目录更新日志。

**用户反馈**：其他玩家（内嵌节点 `100.64.0.10 / spcm-hina`）连不到本机 Minecraft `100.64.0.1:25565`。

**诊断**：
- 本机 Tailscale 状态正常，`tailscale ping 100.64.0.10` 经 DERP 成功；服务器监听 `0.0.0.0:25565`；防火墙规则允许 25565（`Allow_Custom_Ports_TCP` 全配置文件 + `放行牛逼端口` 私有配置文件）。
- `spcm-hina` 是 Manager 内嵌 tsnet 节点。tsnet 是用户态网络栈，之前只暴露 `127.0.0.1` relay，普通程序/Minecraft 没有到 `100.64.0.1` 的系统路由，因此无法直连。
- 之前的 `PROBE_OK` 只证明 helper 自己通过 tsnet 能到达目标，不代表系统其他进程能连接。

**修复**：
1. 新增 `NetworkAliasService`：开启内嵌代理时通过 UAC 执行一次性 PowerShell 助手，在 Windows 回环接口临时添加 `100.64.0.1/32`（`store=active`）。
2. Go helper 新增 `-bind-ip`；Manager 新增 `proxyEmbeddedBindIp`（默认 `100.64.0.1`），relay 监听 `100.64.0.1:25555/25565`。
3. 本机程序连接 `100.64.0.1:25565` 会命中 helper relay，再由 tsnet Dial 到 Headscale 内的 `100.64.0.1:25565`。
4. 关闭内嵌代理时停止 helper 并移除回环地址；失败时也会清理刚添加的别名。
5. 仍然**不修改 hosts/DNS**；系统 Tailscale 模式不变。
6. 设置 `proxyEmbeddedBindIp: 127.0.0.1` 可避免 UAC，但普通程序只能访问 `127.0.0.1:25565`。

**测试限制**：当前构建机本身有真实 Tailscale IP `100.64.0.1` 且 Minecraft 正在使用 25565，无法在本机安全测试回环别名添加；UAC 需要用户确认。尚未在 `spcm-hina` 端实际验证，需玩家更新 Manager 到 v0.3.2-03244 后重新开启内嵌代理并允许 UAC。

## 2. 构建

- Go helper：`gofmt` 不需要，`go build` 成功（含 `-bind-ip`、`-probe-target`）。
- `dotnet build`：0 错误 0 警告。
- `Tests/Updates.Tests.csproj`：全部通过。
- 安装包/便携版构建成功，应用与安装包签名 Valid；应用目录 537 文件。
- 构建产物：
  - `神秘红薯管理器 v0.3.2-03244.exe`：67.31 MB，SHA-256 `608dc2f75f1921b3d12b19f14fb0c17af6d0118de5f9ff9609153dad35a7ee98`
  - `dist/SweetPotatoClient-Manager-v0.3.2-03244.zip`：96.82 MB，SHA-256 `107127af0696d26f7348bf5a4c6d57cb4c3f8311f7b3f774ee582ee396d48b41`

## 3. 此前保留功能

- v0.3.2-03233：开启代理不写 hosts；系统/内嵌模式均探测 `100.64.0.1:25565`；四页功能说明小字精简。
- v0.3.2-03222：内嵌轻量 tsnet 客户端（`Assets/spcm-tsnet.exe`，约 22 MB，BSD-3-Clause，源码 `Native/spcm-tsnet/main.go`）；系统 Tailscale 优先。
- Bukkit 插件 `/api/v1/proxy/register`、Headscale SSH 用户创建/设备注册、正式 TLS、公网 25555、AuthMe/Cookie/MySQL 均正常。
- 服务器由 MCSManager 托管，当前运行最新插件；公网 `https://ce.lsfstudio.top:25555/api/v1/health` 正常。
- 当前 Headscale 在线节点包含真实玩家 `spcm-hina` 100.64.0.10；不要删除真实节点/用户/日志。
- 系统 Tailscale 连接 `https://ily.lsfstudio.top:10226`，本机 IP `100.64.0.1`。
- 测试账号 `SpcmProbe_`、`SpcmTsnet_` 等已清理；MySQL 仅保留真实玩家记录。

## 4. 待办/注意

1. 推送 `v0.3.2-03244` commit/tag，发布 Release。
2. 玩家端更新到 `v0.3.2-03244`，工具页重新开启内嵌代理，允许 UAC 添加回环地址；只更新服务器端无效，因为客户端 helper 需要新版本。
3. 回环别名仅解决 `100.64.0.1`；其他 Tailnet IP 仍不会注入系统路由。
4. 内嵌代理开启期间需保持 Manager 运行。
5. **v0.3.2-03244 之后服务端已内置 tsnet（插件 1.1.0）**：Bukkit 接替本机 Tailscale，节点 15 占用 100.64.0.1，原官方节点 1 改到 100.64.0.15，Tailscale 服务手动/已停止；详见 [server-tsnet.md](server-tsnet.md)。
6. 不要提交 `tailscale/`、`signing/`、`dist/`、`PCL-CE/`、`git/` 或服务器 SSH 私钥。
