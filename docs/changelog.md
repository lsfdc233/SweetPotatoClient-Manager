# 更新日志

> 当前版本文档。`≤ v0.0.7-00731` 的旧 Java 更新器日志见
> [old-version/changelog.md](old-version/changelog.md)。

## 未发布 · main

- 修复快捷离线名、内存和高级 JVM 参数保存失败后仍可能启动的问题。配置写入失败时保留之前的内存状态，账号同步失败时回滚文件。
- 修正取消启动后系统代理延迟登录的清理逻辑，按节点核对归属。清理旧版直连参数，加强诊断脱敏。资源重载时提前出现的 Java 堆内存耗尽也会纳入异常退出诊断。
- 扩充 Windows 会话、设置和整合包回归。CI 先测试再检查便携包，主项目和测试项目统一使用 YamlDotNet 18.1.2。

## v0.3.4-03437 · 完整账号/配置/整合包/诊断阶段

- 合并子代理实现：Microsoft/第三方认证与皮肤披风、JSON5/归属/分组/中文名、mrpack/CurseForge 统一清单导入、Java 探测缓存/预检/失败对比、系统 Tailscale 自动会话。
- 构建与回归测试通过；部分 PCL 高级功能与启动 token/authlib 注入仍未完成。

## v0.3.4-03437 · 系统 Tailscale 自动会话

- 随游戏启动代理在系统 Tailscale 未连接时自动发起 login/auth-id 上报/连接确认/目标探测；系统连接退出后保留。
- 其余 Issue #5 高级项未完成（见任务树）。

## v0.3.4-03426 · 身份卡片与性能监视器布局调整

- 玩家身份三选项竖直右对齐、移除说明小字，头像在上玩家名在下。
- CPU/RAM 拆分为上下两个折线图与各自占用率文字。

## v0.3.4-03420 · 玩家身份、性能监视器与设置页重构

- 「启动」页替换为玩家身份卡片：正版/第三方/离线、登录入口、右键账号/皮肤菜单、离线名称编辑、第三方 Yggdrasil 登录。
- 横幅图标改为整合包图标，无图标时回退加载器/草方块字符图标。
- 玩家与内存卡片替换为 CPU/RAM 性能监视器与折线图。
- 游戏设置顶部改为 启动 / 设置 / 配置文件；新增设置分区（设置、修改、导出、存档、截图、模组、资源包、光影包）。
- 配置文件编辑器移至「配置文件」页。
- 正版 OAuth、皮肤/披风、D 部分整合包导入和高级 Issue #5 项目仍未完成。

## v0.3.3-03320 · 首页快捷启动、运行会话与游戏设置

- 首页启动/齿轮组合按钮、独立命中区、快捷设置 Flyout（游戏身份、内存、Java、自动代理、启动后最小化）。
- 启动会话：阶段状态、取消、Running 窗口检测、返回游戏、日志环形缓冲与脱敏、退出结果。
- 合并「启动 / 安装」为「游戏设置」，顶部「启动设置 / 游戏设置」。
- 配置编辑器：options.txt/TOML/CFG 控件化编辑、搜索、只读预览、哈希冲突保护、备份与写回校验。
- 对应 Issue #5 的第一阶段；D 部分整合包导入与部分高级项未实现。

## v0.3.2-03244 · 修复内嵌玩家访问 100.64.0.1:25565

- 原因：tsnet 是用户态网络栈，之前只有 helper 的 tsnet 探测通过；系统其他程序没有到 100.64.0.1 的路由。
- 修复：开启内嵌代理时通过 UAC 向 Windows 回环接口临时添加 `100.64.0.1/32`；helper 使用 `-bind-ip 100.64.0.1` 监听本机 25555/25565，收到连接后经 tsnet Dial 到目标 `100.64.0.1:25565`。
- 关闭内嵌代理时移除回环地址；仍然不修改 hosts/DNS。
- 新增 `proxyEmbeddedBindIp`（默认 `100.64.0.1`）。
- 系统 Tailscale 模式不受影响。
- 版本 `v0.3.2-03244`。

## v0.3.2-03233 · 仅连接隧道、不修改 hosts

- 开启代理不再修改 hosts，也不恢复/写入任何 DNS 覆盖。
- 系统 Tailscale 模式：确认已连接目标 Headscale 后，直接验证 `100.64.0.1:25565` TCP。
- 内嵌 tsnet 模式：新增 `PROBE_OK target=100.64.0.1:25565` 探测；只有通过 tsnet 直连目标成功才判定开启。
- 删除 `HostsOverrideService` 及 hosts/DNS 相关配置、UI 状态。
- 启动、安装、工具、关于页移除大段功能说明小字，保留必要状态、字段和按钮。
- 版本 `v0.3.2-03233`。

## v0.3.2-03222 · 内嵌轻量 tsnet 客户端

- 玩家端不再要求安装官方 Tailscale。Manager 内置 `spcm-tsnet.exe`，基于 `tailscale.com/tsnet` 用户态网络栈。
- 客户端代理决策：有可用系统 Tailscale 时使用官方 CLI；否则启动内嵌客户端。
- 内嵌客户端输出 `hskey-authreq-...`，经同一 Bukkit `proxy/register` 接口验证 Cookie 后由 SSH 注册到 Headscale。
- tsnet 不创建 TUN/系统服务；运行在用户态，通过本机回环转发 `25555→25555`、`25565→25565` 到 `100.64.0.1`，内嵌模式 hosts 覆盖到 `127.0.0.1`。
- 系统 Tailscale 模式仍使用 hosts `ce.lsfstudio.top → 100.64.0.1`。
- 新增 `proxyEmbeddedRelays`、`proxyPreferEmbedded` 配置；支持 `local=remote` 端口映射。
- 关闭代理/退出 Manager 会结束内嵌 relay；Manager 开启期间 relay 才可用。
- 内嵌 helper 源码 `Native/spcm-tsnet/main.go`，构建脚本 `Native/build-spcm-tsnet.ps1`，Tailscale BSD-3-Clause 许可随包附带。
- 版本 `v0.3.2-03222`。

## v0.3.1-03118 · 客户端代理与四页 UI 重构

- 启动、安装、工具、关于四页按首页视觉体系重构：深色 Hero、图片背景、卡片、图标、12/14/16 字号层级和 WinUI 主题资源。
- 工具页新增“客户端代理”：
  - 调用本机官方 Tailscale CLI，不内置/不打包/不分发 Tailscale。
  - 使用 `tailscale login --login-server=https://ily.lsfstudio.top:10226` 获取 `hskey-authreq-...`。
  - 玩家名 + Cookie 上报 Bukkit；插件验证 Cookie 后通过 SSH 到 Headscale 主机创建用户并注册设备。
  - 注册完成后 Manager 再次校验 `tailscale status`，确认目标 Headscale 已连接。
  - 在本机 hosts 写入 `ce.lsfstudio.top → 100.64.0.1` 标记块；非管理员通过 UAC 助手写入。
- 服务端插件：
  - 新增 `POST /api/v1/proxy/register`。
  - 新增 `HeadscaleBridge`：SSH 使用插件数据目录中的受限权限密钥，调用 `headscale users list/create` 与 `headscale auth register`。
  - 登录服务器使用 TrustAsia 签发的 `ce.lsfstudio.top` 正式证书；旧自签证书保留为兼容备份。
  - 公网 TLS 端点 `ce.lsfstudio.top:25555`。
- 版本：`v0.3.1-03118`；便携版与安装包 `神秘红薯管理器 v0.3.1-03118.exe`。

## v0.3.0-03016 之后的服务器登录接入（历史）

- Manager 首次启动改为两步弹窗：第一步设置整合包路径与 Git 仓库地址；第二步设置玩家名、服务器地址、TLS、开发人员模式。
- 配置新增 `serverAddress`、`serverTls`、`serverCookie`、`serverCookieExpiresAt`、`deviceId`、`serverCertificateSha256`；`repository` 改为实际 Git 地址并参与 Git 更新。
- 每次启动向 `https://ce.lsfstudio.top:25555` 上报玩家、UTC 时间与设备信息；支持 AuthMe 登录、未注册引导注册、7 天 Cookie、Cookie 过期重登录。
- 关于页可修改服务器地址/TLS 并保存，地址变更会清除旧 Cookie。
- 服务端新增 Bukkit 插件 `SweetPotatoManagerBridge`：TLS 0.0.0.0:25555、AuthMe 反射调用、MySQL 日志、Cookie 会话，以及 `online-mode=true/false` 适配。
- 新增文档 [server-auth.md](server-auth.md) 与服务端插件 README。

## v0.3.0-03016 · Windows x64 便携预览版

基于开发分支 `review/incremental-update` 的 `0e62cd3`，发布标签为 `v0.3.0-03016`。

- 按本地与上游内容哈希列出 Mod 差异，可分别选择新增和禁用。玩家自装的 Mod 默认保留。版本说明引用仓库提交原文。
- 在「历史与恢复」查看运行记录、备份配置和预览恢复。完整切换后复用已有组合，部分恢复按实际结果记录。
- 更新与历史页面共用标题栏搜索和进度反馈。可按筛选结果全选，其他勾选保持不变。
- ZIP 自包含 .NET 及 Windows App SDK。本次仅发布未签名的便携预览版。旧版无法识别部分更新状态，建议使用实例副本试用。配置备份不含世界存档。

## 一、发布总表

| 版本 | Commit | 主题 | 技术阶段 |
|---|---|---|---|
| `v0.0.8-00802` | `48bf0af` | 系统/环境变量/自释放检查与客户端路径修复 | Java + WebUI 前后 |
| `v0.0.9-00901` | `a52c344` | 本地 WebUI，接入更新/配置/安装 | WebUI |
| `v0.0.9-00902` | `2ddc894` | 更新窗口更新日志、二次确认、进度条 | WebUI |
| `v0.0.9-00903` | `d65fb2d` | 无客户端启动安装页，安装后切管理页 | WebUI |
| `v0.0.9-00904` | `037344a` | 修复 WebUI 内更新器自替换父进程占用 | WebUI |
| `v0.0.9-00905` | `979929b` | 项目更名 SweetPotatoClient-Manager | WebUI |
| `v0.0.9-00906` | `5390839` | 更新时备份/恢复 options.txt | WebUI |
| `v0.0.9-00907` | `46bf4ef` | 玩家变量、玩家卡、欢迎语 | WebUI |
| `v0.0.9-00908` | `480790e` | Mojang 官方皮肤裁切头像 | WebUI |
| `v0.1.0-01001` | `6d18d38` | Compose Desktop + Miuix 原生 Manager | Compose |
| `v0.2.0-02001` | `79eebfb` | 抛弃 Git；仓库 API；version.txt/config.yaml | WinUI 3 |
| `v0.2.0-02002` | `d0e1878` | 深色可滚动更新弹窗 | WinUI 3 |
| `v0.2.1-02107` | `959fdb1` | 图标、安装版配置回退、Inno 动态文件、签名 | WinUI 3 |
| `v0.2.2-02201` | `4439b35` | 首次启动、版本恢复、原生通知 | WinUI 3 |
| `v0.2.2-02202` | `3387f3d` | Windows App SDK 自包含，修复缺运行时 | WinUI 3 |
| `v0.2.3-02202` | `42ab257` | 内置 Git smart HTTP v2 流式 fetch | WinUI 3 |
| `v0.2.4-02301` | `90a11ff` | thin-pack、pack 校验、tree-only 基线、Release zip | WinUI 3 |
| `v0.2.5-02500` | `6e416f6` | 五页 UI、启动页、开发人员模式、双仓库/加速 | WinUI 3 |

> `v0.0.8-00802` 的 tag 指向 `48bf0af`；该版本的功能提交从 `17d35b1` 开始，随后有 `cabc7c3`、`b6c9503`、`bf69177`、`f509461`、`38daf84` 等修复。

## 二、逐版本说明

### v0.0.8-00802：系统检查与自释放修复

这一版仍属于旧 Java 更新器体系，重点是启动前的环境/客户端路径可靠性：

- 启动前检查系统、环境变量、自释放工具状态。
- 修复更新助手使用环境变量中的 Git，而不是解析后的 Git 路径。
- 写入环境变量失败时，不再误清理自释放工具。
- 启动时先等待 Git 就绪，再校验客户端路径，避免刚启动就误判。
- 命令行更新同样等待 Git 就绪。
- 关闭 CDS，避免更新器启动警告。
- 客户端路径定位继续处理“环境变量指向旧客户端”的问题。

### v0.0.9-00901：本地 WebUI

- 新增本地 WebUI。
- 将更新、配置、安装功能接入 WebUI。
- 这是从 TUI/控制台交互向图形界面过渡的起点。

### v0.0.9-00902：更新窗口

- 更新窗口展示更新日志。
- 更新前二次确认。
- 增加进度条。

### v0.0.9-00903：无客户端安装页

- 启动时没有客户端也能进入安装页。
- 安装完成后切换到管理页。

### v0.0.9-00904：更新器自替换

- 修复 WebUI 内更新器自替换时的父进程占用。
- 自更新不再被正在运行的旧进程阻塞。

### v0.0.9-00905：更名

- 项目从 `SweetPotatoClient-Updater` 更名为 `SweetPotatoClient-Manager`。
- 产物、文档、版本标题同步改名。

### v0.0.9-00906：options.txt 保护

- 客户端更新前备份 `options.txt`。
- 更新完成后恢复，避免游戏设置被上游仓库覆盖。

### v0.0.9-00907：玩家信息

- 新增玩家变量/玩家卡。
- 欢迎语使用玩家名。
- 为后续官方皮肤头像做准备。

### v0.0.9-00908：官方头像

- 改用 Mojang 官方皮肤接口。
- 裁切头部作为玩家头像。
- 失败时回退默认头像。

### v0.1.0-01001：Compose + Miuix

- 完全重构为 Compose Desktop + Miuix 原生 Manager。
- 不再依赖 WebView/WebUI 作为主要界面。
- 仍保留客户端更新、安装、配置、玩家信息等能力。

### v0.2.0-02001：WinUI 3 + 抛弃 Git

> 这是当前 WinUI 版本的起点。修正后的 tag 指向 `79eebfb`。

- 主实现改为 WinUI 3 / C#。
- 移除 Java/Compose/Miuix/Gradle。
- 客户端安装不再执行 `git clone`，改为：

```text
仓库 API 获取最新 hash
→ 下载 archive zip
→ 解压
→ 写 version.txt
```

- 客户端更新不再执行 `git pull`，改为：

```text
compare API 获取落后提交/文件变更
→ raw 文件下载
→ 删除/重命名处理
→ 写 version.txt
```

- 新增：

```text
Config/config.yaml
version.txt
```

- 旧 Git 客户端兼容：
  - 读取 `.git/HEAD`
  - 写 `version.txt`
  - 删除 `.git`
  - 删除 `SweetPotatoClient_*` 旧环境变量

- 保留 options.txt 备份/恢复、PCL 配置锁。

> `94fac7e`（WinUI 主重构：移除 Java/Compose/Gradle）是这个版本的底层基础，但在后来的 tag 修正中没有单独的 release tag；它仍在 `main` 历史中。

### v0.2.0-02002：深色可滚动更新弹窗

> 修正后的 tag 指向 `d0e1878`。

- 更新内容改为深色代码块。
- 提交标题、提交消息、文件变更分开展示。
- 长路径/长提交消息固定字符换行，避免横向裁切。
- 深色块最大高度 300，支持垂直滚动。
- 检查预览和更新确认共用同一套弹窗。

> `01d5e29`（更新二次确认、发布目录修正）是 `v0.2.0-02002` 前后的未打 tag 提交，保留在历史中。

### v0.2.1-02107：安装包与签名

> 原 `v0.2.0-03003`，修正后为 `v0.2.1-02107`，指向 `959fdb1`。

- 应用/安装包图标统一为 `icon.ico`。
- 安装在 `Program Files` 时，Config 自动回退：

```text
%LOCALAPPDATA%\SweetPotatoClient-Manager\Config
```

- 修复：
  - 保存玩家名失败：`Access to the path ...\Config is denied`
  - 路径页面打不开
- Inno `[Files]` 改为目录通配，新增文件自动打包。
- 新增自签名证书创建/签名流程。
- 应用 exe 和安装 exe 签名。
- `build-installer.ps1` 读取 `VERSION` 并同步 Inno 版本。
- 安装包输出：

```text
神秘红薯管理器.exe
```

### v0.2.2-02201：首次启动、恢复、通知

指向 `4439b35`。

- 首次启动检测不到 `config.yaml` 时弹窗询问：
  - 玩家名
  - 客户端位置
- 保存后正常进入主界面；启动页固定为总览。
- 启动时检测 `.git` 旧客户端，执行兼容迁移。
- `version.txt` 缺失或不是 40 位哈希时：
  - 提示无法获取版本
  - 备份 options.txt
  - 从上游 archive 覆盖式重新拉取
  - 恢复 options.txt
  - 写回 version.txt
- Windows 原生通知：
  - 首版本安装开始/完成/失败
  - 客户端更新开始/完成/失败
  - 客户端恢复开始/完成/失败
  - Manager 更新可用
  - Manager 下载开始/完成/失败
- 新增 `NotificationService`（Windows App SDK AppNotificationManager）。

### v0.2.2-02202：自包含 Windows App SDK

指向 `3387f3d`。

修复其他用户启动时报：

```text
SweetPotatoClient-Manager.exe - This application could not be started
Required components of the Windows App Runtime are missing
Version 1.8 (MSIX package version >= 8000.994.2142.0)
```

- `WindowsAppSDKSelfContained` 从 `false` 改为 `true`。
- 应用目录自带：
  - `Microsoft.WindowsAppRuntime.dll`
  - `Microsoft.WindowsAppRuntime.Bootstrap.dll`
  - `Microsoft.ui.xaml.dll`
  - `CoreMessagingXP.dll`
  - 其他 Windows App SDK 运行时文件
- 用户无需安装 Windows App Runtime 1.8。
- 体积变化：
  - 程序目录约 216.64 MB / 515 文件
  - 安装包约 60.65 MB
- 安装测试通过，安装后的程序可正常启动。
- `v0.2.2-02201` 仍为 framework-dependent，旧安装包仍会提示缺少运行时；应改用 `02202`。

### v0.2.3-02202：内置 Git 流式 fetch

- 安装/更新从 archive/raw 下载切换为 **Git smart HTTP protocol v2 fetch**：
  - `ls-refs`
  - `fetch` + `want`/`have`
  - `deepen 1` 完整浅快照
  - side-band-64k pack
  - `ofs-delta` / `ref-delta`
  - commit/tree/blob + delta 解析
- 不调用 Git 可执行文件，不创建 `.git` 对象库。
- 新增 `.sweetpotato`：
  - `manifest.json`：commit/tree/path→blob 清单
  - `trees/*.tree`：未变更子树缓存
- 安装：完整 Git 浅 fetch；更新：有 manifest 时只 fetch 变更对象。
- 旧客户端无 manifest：先用 `filter blob:none` tree-only fetch 建立基线，再走增量；本地缺少 tracked 文件时可回退完整快照。
- 新增 SharpZipLib 仅用于 pack zlib 解压。
- 实测：
  - 完整浅安装：约 172–202 秒，约 6030–6035 个 tracked 文件
  - `8e87926 → ce095560` 增量（无 thin）：22 个 pack 对象，约 2.5 秒
  - tree-only 基线：561 个对象（commit+tree），约 0.4 秒
  - 新增 mod 写入、旧 mod 删除、options 保留、manifest/version 更新
- 发布目录排除开发机 `Config`，避免安装包携带测试配置。

### v0.2.4-02301：流式协议健壮性

- 支持 `thin-pack`：
  - 有 manifest 时请求 thin pack。
  - 缺失基对象从 `.sweetpotato/manifest.json`、tree 缓存、commit 缓存解析。
  - 仍缺失时回退完整 Git 快照。
- pack 校验：
  - 新增 `PackChecksumStream`，流式保留最后 20 字节 trailer，计算并验证 pack SHA-1。
- 旧客户端基线：
  - `filter blob:none` + `deepen 1` 只拉 tree，建立 manifest，避免首次直接 2.3 GB。
  - 本地缺少上游 tracked 文件（例如删除的 `git/` 目录）时，thin 基对象无法恢复，仍回退完整快照。
- 构建：
  - `build-installer.ps1` 在签名应用后生成 Manager 自更新目录 zip：
    `dist/SweetPotatoClient-Manager-v0.2.4-02301.zip`。
- 文档同步更新 Git 协议、thin、校验、基线、Release zip 说明。

### v0.2.5-02500：五页 UI 与双仓库

- 项目迁移到 `D:\lsfdc\Projects\SweetPotatoClient-Manager`（ISS 改为相对路径）。
- 侧栏简化为：
  - 首页
  - 启动
  - 安装（安装/更新整合包）
  - 工具（占位）
  - 关于（参照 PCL-CE 风格）
- 启动页：
  - WinUI 重新设计
  - 只识别配置目录内的 `SweetPotatoClient.json` / `.jar`
  - 不扫描 `versions/` 下其他实例
  - 解析 version JSON、libraries、assets、Java、JVM/game arguments
  - 测试中能进入 Minecraft/NeoForge 启动流程；按要求不再自动/额外启动客户端
- 首次启动设置增加“开发人员模式”复选框，写入 `config.yaml`。
- 客户端识别规则收紧：
  - `SweetPotatoClient.json` / `.jar` 标识文件
  - `mods/`、`options.txt`、`PCL/` 不再作为识别依据
- 安装页增加当前客户端检查和更新入口。
- 更新源：
  - GitHub 主仓库：`https://github.com/lsfdc233/SweetPotatoClient-Manager`
  - gh-proxy：`https://gh-proxy.com/`
  - Forgejo 备用
  - 检查/下载按主仓库 → 加速 → 备用顺序回退
- GitHub 主仓库已切到 SHA-1（原空 SHA-256 仓库因 GitHub 哈希不兼容改为归档仓库），main/tag 已推送。
- GitHub Release `v0.2.5-02500` 已上传安装包、自更新 zip 和 sha256；Forgejo Release 也上传。
- Inno 输出按版本动态生成：
  - `神秘红薯管理器 v0.2.5-02500.exe`
- 生产产物：
  - 安装包：60.81 MB，SHA-256 `01bf7e0072cf476ecaa7896d7c9495742aab61b926286f71ece13de748f043c5`
  - 自更新 zip：约 87.69 MB，SHA-256 `5c586fdafb1e368263c351f4a072677737202b8424fbdf54213b974e58f76274`

## 三、Tag 修正记录

历史 tag 曾出现版本编号错误，之后按产品规则修正：

| 旧 tag | 新 tag | 目标 |
|---|---|---|
| `v0.2.0-03001` | `v0.2.0-02001` | `79eebfb` |
| `v0.2.0-03002` | `v0.2.0-02002` | `d0e1878` |
| `v0.2.0-03003` | `v0.2.1-02107` | `959fdb1` |

修正时删除了旧 tag，并把原本指向 `94fac7e` / `01d5e29` 的 `v0.2.0-02001/02002` 强制改指到上面的提交。结果是：

- `94fac7e`（WinUI 主重构）不再有 release tag；
- `01d5e29`（更新确认/发布目录修正）不再有 release tag；
- 这两个提交仍在 `main` 历史中，仍可通过 commit 查看。

### 当前 release tag

| tag | commit | 内容 |
|---|---|---|
| `v0.2.0-02001` | `79eebfb` | Gitless API 安装/更新 |
| `v0.2.0-02002` | `d0e1878` | 深色滚动更新弹窗 |
| `v0.2.1-02107` | `959fdb1` | 图标/安装版配置/Inno/签名 |
| `v0.2.2-02201` | `4439b35` | 首次启动/恢复/通知 |
| `v0.2.2-02202` | `3387f3d` | 自包含 Windows App SDK |
| `v0.2.3-02202` | `42ab257` | 内置 Git smart HTTP v2 流式 fetch |
| `v0.2.4-02301` | `90a11ff` | thin、校验、tree-only 基线、Release zip |
| `v0.2.5-02500` | `6e416f6` | 五页 UI、启动页、开发人员模式、双仓库/加速 |



## 四、已修复的历史问题

| 问题 | 版本 | 处理 |
|---|---|---|
| Java/更新器依赖系统环境 | ≤ 00731 | 旧版内置/自释放 JDK、MinGit；已归档 |
| 环境变量指向旧客户端 | 00722 / 00802 | 严格校验，以 exe 目录为准 |
| JDK 更新时 `unable to unlink` | 00731 | 延迟到更新器进程退出后处理 |
| WebUI 自替换被父进程占用 | 00904 | 修复自更新子进程/父进程关系 |
| `options.txt` 被仓库覆盖 | 00906 | 备份/恢复 |
| 安装到 Program Files 无法写 Config | 02107 | 回退 `%LOCALAPPDATA%` |
| 更新内容被横向裁切 | 02002 | 深色块 + 固定宽度换行 + 垂直滚动 |
| 安装包缺文件 | 02107 | Inno 目录通配 |
| 安装包/应用未签名 | 02107 | 自签名证书 + 签名流程 |
| 其他用户缺 Windows App Runtime | 02202 | 自包含 Windows App SDK |
| 首次启动无配置无引导 | 02201 | 首次启动设置弹窗 |
| 版本丢失无法更新 | 02201 | archive 覆盖恢复 + options 恢复 |

## 五、当前已知限制

1. 客户端仓库约 2.3 GB，首次安装/完整恢复需要完整 pack，耗时取决于网络；HTTP 超时 30 分钟。
2. Manager 自更新使用 GitHub 主 Release 的目录 zip；`v0.2.5-02500` 已上传 GitHub/Forgejo。
3. self-signed 证书在其他电脑默认不受信任；SmartScreen 可能警告。
4. thin-pack 基对象缺失时回退完整快照；旧客户端缺少 tracked 文件（如 `git/`）会触发该路径。
5. submodule/gitlink、Windows symlink 语义尚未实现。
6. 恢复是覆盖式，不删除 manifest 之外的本地额外文件。
7. 安装版配置在 `%LOCALAPPDATA%`，卸载不会自动删除。
8. 旧 tag 已按产品要求重指/删除，历史提交可能没有 tag。
9. `v0.2.2-02201` 安装包仍依赖运行时，必须使用 `02202` 及以上；`v0.2.5-02500` 为当前版本。

## 六、后续建议

- Manager 自更新资产已上传；后续版本继续由 `build-installer.ps1` 生成并上传。
- 对真实客户端执行一次完整 Git 更新，恢复缺失的 `git/` tracked 文件并建立 `.sweetpotato`。
- 如安装包体积成为问题，可改为 framework-dependent + 捆绑 Windows App Runtime 安装器，而不是重新依赖系统运行时。
