# 当前状态与交接

## v0.4.0-04026

已整合 PR #9、#10 及主线订正。管理器更新见 [更新与迁移](manager-update.md)。Windows 回归 311 项通过。隔离测试使用测试 ID 与模拟基线 0.3.99，验证安装版差分重建和便携版全量应用，两种路径分别核对 551 个部署文件。正式便携制品在无游戏实例下通过旧配置导入与更新页检查。该基线仅用于本地验收，正式版本从 03520 手动迁移，未发布测试差分。下文为历史记录。

## PR #9 合并后复验（#4、#5）

本地 `main` 的合并提交 `592ddcb` 与 `be1d7b2` 的文件树一致。保留合并实现，补充最大内存原始文本校验、旧版直连参数清理、敏感字段过滤和按原会话释放代理。高级设置可跳转 Windows 图形设置选择 Java 的显卡偏好。附加 JVM 选项每行一个，支持非敏感的 `-D`、`-XX:`、`-Xss`、`--add-opens=`、`--add-exports=`，堆大小仍由内存设置控制。

### 当时的修复与验证

- 快捷离线名失焦、关闭面板和启动前都会尝试保存。配置写入失败保留原值，账号同步失败尝试回滚。游戏设置页的高级参数无效时阻止启动。系统代理取消后检查延迟登录结果，并核对控制端、地址和节点身份。
- Windows x64 Release 构建通过，0 警告、0 错误。用 `dotnet run --project Tests/Updates.Tests.csproj -c Release` 连续两次各通过 290 项断言。测试项目使用 .NET 宿主，窗口用例需要可用桌面。会话测试使用受控子进程和模拟网络，配置测试覆盖写回保护及两类整合包导入。
- 实机使用隔离的 NeoForge 1.21.1 实例副本（mods 目录含 337 个 JAR、13 个禁用文件）、JDK 25、离线身份和 4608 MB 最大堆。未复制存档和账号。预检查到 107 项类路径、8 项模块路径、3913 项资产。索引 17 和版本清单指定的索引有 144 项语言文件哈希不同，保留原件。另验证快捷离线名失焦后写入 gamePlayerName，不改变 playerName。
- 已确认取消记录、Java 拉起、游戏窗口、资源加载及异常退出后管理器恢复就绪。加载资源包时出现 `OutOfMemoryError: Java heap space`，系统可用内存不足 1 GB，手动结束隔离 Java 进程。未到达主菜单。旧解析器漏掉崩溃标记前的内存错误，修复后重放原日志已识别为“Java 内存不足”。解析器版本变化触发索引重建，单独出现内存错误不强制判定为崩溃。
- 待在有足够内存余量的环境中验证进入主菜单、正常退出和再次启动。在线账号、皮肤、真实 VPN、线上下载、多 DPI、安装升级和自更新未作实机验收。本地隔离构建的未签名 ZIP（97.15 MB）通过工作流中的文件清单和排除项检查，已验证 SHA-256 生成。未触发 GitHub 托管 CI，也未上传产物。

下文为合并提交随附的历史验证记录。

## Issue #5 启动与设置复验

本轮以 `8836ec2`（`v0.3.5-03520`）为基线，未发布新版本。编号沿用 [Issue #5 第 6 节](https://github.com/lsfdc233/SweetPotatoClient-Manager/issues/5) 和[首次验收评论](https://github.com/lsfdc233/SweetPotatoClient-Manager/issues/5#issuecomment-8035408496)。

### 已验证的路径

| 用例 | 本轮结果与复验入口 |
| --- | --- |
| A1、A2 | `HomeQuick` 与 `LaunchPage` 共用内存保存和离线账号服务。设置 8192 MB、切页并独立进程重读。普通、服务器和存档启动分别检查最终 `ArgumentList`。原地第二击仍显示进度，移出后再移入才允许鼠标取消。 |
| A3 | 用受控进程模拟准备时取消、创建进程后取消、早期窗口隐藏后换窗，以及窗口出现后退出码 17。`LaunchRecord` 保留 PID、窗口时间、退出码和取消标记。窗口出现与加载完成分开判定。 |
| A4 | 向 `GameSession` 注入一万行，逐行 UI 入队次数为 0。首页读取最近 32 行中的最后 4 行。点击首页状态区进入运行详情，验证最近 512 行的筛选、暂停和恢复。复制内容取自 `SessionSummary`，不拼入原始日志。 |
| A5 | 用替身检查预先连接、自动建立、接管、申请取消和进程崩溃。检查别名是否由本次申请创建。系统客户端处于未知状态时不主动接管。 |
| B1、B2 | 实例副本预检覆盖 Java 25、107 项 classpath、8 项模块路径和 3913 项资源。合成样本覆盖旧 Java、缺失依赖、未展开占位符和更新中断。保留外部日志、旧启动记录和历史恢复回归测试。 |
| C1～C3 | 在隔离 WinUI 窗口中用 35 个模拟 Mod、37 个文件检查两级导航、快速切换、长目录、滚动联动、搜索跳转、只读与多文件保存。外部冲突只阻止对应文件，其他文件分别备份和保存。 |
| D1、D2 | 复测既有 `.mrpack`、CurseForge ZIP 和 Git 清单路径，包括覆盖顺序、可选项、手动下载、哈希与路径拒绝、个人 Mod 默认保留及独立选择新增和禁用。 |

### 如何复验

在 Windows x64 和 .NET 10 SDK 环境中执行以下命令。本轮使用 SDK 10.0.405。

```powershell
dotnet build -c Release -r win-x64
dotnet run --project Tests/Updates.Tests.csproj -c Release
```

本轮 Release 构建 0 警告、0 错误，仓库测试通过 219 项断言。新增的 [启动回归测试](../Tests/LaunchRegressions.cs) 由 `DiagnosticsTests.Run` 调用。另做的 62 个补充检查点和 35 个隔离 WinUI 检查点均通过。这两组使用本机临时夹具，以上命令只运行仓库内测试。WinUI 测试通过控件和事件处理函数驱动页面，模拟窗口激活与失焦。代理、CurseForge 解析和 Git 远端使用替身。

### 关闭 Issue 前的实机复验

1. 在测试实例用真实 Minecraft 和 NeoForge 启动，确认原地双击、键盘取消、最小化后返回、主窗口替换与进入世界。检查加载完成证据和退出结果分别入历史。
2. 使用测试账号和测试网络验证在线登录、直连、代理失败时重试或转普通启动。分别验证系统 Tailscale、内嵌 tsnet、手动接管、取消与完全退出。重点检查代理登录完成与取消同时发生的情形。
3. 用真实整合包确认配置归属、动画和不同缩放下的目录定位。对照真实下载服务复核受限文件提示和缓存校验。

## 历史交接记录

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
