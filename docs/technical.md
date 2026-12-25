# 技术文档

> 当前分支的客户端更新、历史时间线、日志索引、备份、恢复和发布提醒请见[更新中心](update-center.md)。下方提交比对和自动回退章节仅记录原发布版行为。

历史时间线由 `UpdateEngine.Timeline` 读取当前实例，先归并运行与操作，再由 `HistoryTimeline.Filter` 筛选。组合按内容与受管基线复用，操作保留独立时间和来源。写入后核验结果随事务日志保存，`installed.json` 仍是提交标记。中断后可重放历史记录发布，浏览时间线不会自行执行恢复。

> 适用：SweetPotatoClient-Manager `v0.3.5-03520`
> 代码基线：`main`，版本号以 `VERSION` 为准。
> 旧版（≤ `v0.0.7-00731`）请看 [old-version/technical.md](old-version/technical.md)，不要混用。

## 1. 总体架构

项目位置：`D:\lsfdc\Projects\SweetPotatoClient-Manager`。当前项目是 **非打包（unpackaged）WinUI 3 桌面应用**，.NET 10 + Windows App SDK 1.8。

```text
App
└─ MainWindow (NavigationView)
   ├─ OverviewPage   首页
   ├─ ClientPage     更新和下载、恢复预览与确认
   ├─ HistoryPage    历史与恢复、按实例读取本地运行证据
   ├─ LaunchPage     启动
   ├─ InstallPage    安装/更新
   ├─ ToolsPage      工具
   └─ AboutPage      关于
   （旧 Client/Updater/Config/Paths/Logs 页面保留源码但不入导航）

MainWindow
└─ ManagerContext
   ├─ ClientService
   │  ├─ GitStreamingService
   │  │  ├─ GitSmartHttpClient   Git smart HTTP v2
   │  │  ├─ GitPackReader       pack / zlib / delta
   │  │  ├─ GitTreeResolver     tree → 文件清单
   │  │  └─ ManifestStore      .sweetpotato
   │  ├─ RepositoryService      Forgejo API（预览/兼容）
   │  ├─ PclService
   │  └─ OptionsBackupService
   ├─ ReleaseService ────────── GitHub / gh-proxy / Forgejo
   ├─ MinecraftLauncher ─────── version JSON / Java 启动
   ├─ PlayerService ─────────── Mojang API
   ├─ NotificationService ───── Windows App SDK
   ├─ ConfigStore ───────────── config.yaml
   └─ AppEnvironment ────────── 路径、version.txt、日志
```

核心原则：

- 不调用 Git 可执行文件。
- 不创建 `.git` 对象库。
- 安装/更新使用 **Git smart HTTP v2 fetch + pack**。
- 只保留当前快照所需的轻量元数据：

```text
.sweetpotato/manifest.json
.sweetpotato/trees/<tree-sha>.tree
version.txt
```

- 更新前后保护 `options.txt`，PCL 配置解锁后回锁。
- 通知失败只写日志，不阻断主流程。

## 2. 技术栈与运行环境

| 项目 | 值 |
|---|---|
| 语言 | C# / WinUI 3 XAML |
| TargetFramework | `net10.0-windows10.0.19041.0` |
| 最低系统 | Windows 10 1809（`10.0.17763.0`） |
| 架构 | x64 |
| .NET | `SelfContained=true` |
| Windows App SDK | 1.8，`WindowsAppSDKSelfContained=true` |
| 打包类型 | `WindowsPackageType=None` |
| 主要包 | WindowsAppSDK 1.8、YamlDotNet 18.1.2、SharpZipLib 1.4.2、System.Drawing.Common 10.0.15 |
| Git 协议 | smart HTTP protocol v2，只实现 fetch |
| 发布目录 | `dist\SweetPotatoClient-Manager` |
| 安装包 | `神秘红薯管理器 v0.2.5-02500.exe`（动态版本） |

Windows App SDK 自包含后，用户电脑无需预装 Windows App Runtime 1.8。

## 3. 启动流程

### 3.1 App 初始化

`App` 构造函数：

```text
InitializeComponent()
NotificationService.Initialize()
```

`NotificationService.Initialize()` 调用：

```csharp
AppNotificationManager.Default.Register();
```

失败只记录日志。

### 3.2 MainWindow_Loaded

`MainWindow.Loaded` 只执行一次：

1. 解析命令行 `--client=<path>`。
2. `ManagerContext.InitializeAsync`：
   - 读 `ConfigStore.Current`
   - 写 `playerName`
   - 按优先级寻找客户端
   - 发现旧 `.git` 时迁移
   - 保存客户端路径
   - 加载头像
   - 刷新客户端快照
3. `ConfigStore.IsNewConfig` 为 true → 首次启动设置。
4. 客户端存在但 `version.txt` 不是 40 位 SHA → 恢复确认。
5. 没有客户端 → `InstallPage`。
6. 有客户端 → **首页**。
7. 已有配置、玩家名为空 → 提示设置玩家名。

### 3.3 客户端定位

`AppEnvironment.ResolveClient` 按顺序尝试：

```text
--client=<path>
Config/config.yaml 的 clientPath
Environment.CurrentDirectory
AppContext.BaseDirectory（exe 所在目录）
```

只接受带有客户端标识文件的目录：

```text
SweetPotatoClient.json
或 SweetPotatoClient.jar
```

`IsClient` 再要求存在 `version.txt` 或 SweetPotatoClient 的 `.git`。
`mods/`、`config/`、`options.txt` 等不再作为客户端识别特征；`versions/` 下的其他实例不会被识别。

### 3.6 页面与启动

导航只保留：

```text
首页 OverviewPage
启动 LaunchPage
安装 InstallPage
工具 ToolsPage
关于 AboutPage
```

启动页不会枚举 `versions/` 下的其他实例，只调用：

```csharp
MinecraftLauncher.GetClientVersion(ConfigStore.Current.ClientPath)
```

如果目录缺少 `SweetPotatoClient.json` / `SweetPotatoClient.jar`，直接显示无法启动，不尝试其他实例。

启动参数来自当前目录的 `SweetPotatoClient.json`：

- Maven libraries → `<minecraftRoot>/libraries`
- assets → `<minecraftRoot>/assets`
- gameDir → 当前 SweetPotatoClient 目录
- Java → 客户端内 `jdk-*\bin\java.exe`
- 离线玩家名/UUID
- 解析 JVM/game arguments、规则、natives、classpath/module path
- 进程以 `java.exe` 无窗口启动，输出写入启动日志

启动页是 WinUI 重新设计，不引入 PCL-CE 的 Avalonia 页面。

## 4. 配置

### 4.1 AppConfig 字段

```yaml
playerName: LiSFeDCo_
clientPath: D:\minecraft\.minecraft\versions\SweetPotatoClient
repository: https://git.lsfstudio.top:21619/LiSFeDCo/SweetPotatoClient.git
branch: main
developerMode: false
launchVersion: SweetPotatoClient
memoryMb: 4096
serverAddress: ce.lsfstudio.top:25555
serverTls: true
serverCookie: ""
serverCookieExpiresAt: ""
deviceId: "本地随机设备 ID"
serverCertificateSha256: "CEFB9FAE45D8A534C8C3A1F100BFA2515F51AE95F78FC18BEE4A2A276A78825C"
proxyLoginServer: https://ily.lsfstudio.top:10226
proxyEnabled: false
proxyDnsIp: 100.64.0.1
proxyEmbeddedRelays: 25555=25555,25565=25565
proxyEmbeddedBindIp: 100.64.0.1
proxyPreferEmbedded: false
```

`repository` 会传给 `GitStreamingService`；更新 API 地址由 `AppInfo.ClientRepositoryApiFor` 按 Git 地址推导。`serverTls` 决定生成 `https://` 还是 `http://`。

首次启动分为“整合包与仓库”“玩家与服务器”两个 ContentDialog。每次 `MainWindow_Loaded` 完成初始化后调用 `EnsureServerSessionAsync`；服务器不可达只显示 InfoBar 警告，不阻断 Manager。`ServerLinkService` 负责 HTTPS/HTTP、证书指纹校验、Cookie 保存与重登录。协议、数据库表和插件部署见 [server-auth.md](server-auth.md)。

### 4.1.1 客户端代理字段

`proxyLoginServer` 默认 `https://ily.lsfstudio.top:10226`。Manager 优先使用本机官方 `tailscale.exe`；没有可用系统客户端时启动内嵌 `Assets/spcm-tsnet.exe`（`tailscale.com/tsnet` 用户态节点），解析 `hskey-authreq-...` 后上报 `/api/v1/proxy/register`。Bukkit 插件验证 Cookie 后 SSH 执行 Headscale CLI 创建/查找用户并注册设备。系统模式直接探测 `100.64.0.1:25565`；内嵌模式通过 UAC 临时向 Windows 回环接口添加 `100.64.0.1/32`，helper 以 `-bind-ip` 监听 `proxyEmbeddedBindIp` 的 25555/25565 端口并用 tsnet 转发到 `100.64.0.1`，同时由 helper 通过 tsnet 探测 `100.64.0.1:25565`，输出 `PROBE_OK` 才算成功。关闭内嵌代理时移除回环地址。**两种模式都不修改 hosts/DNS。** 内嵌 helper 源码 `Native/spcm-tsnet/main.go`、构建脚本 `Native/build-spcm-tsnet.ps1`，BSD-3-Clause 许可随包。详见 [client-proxy.md](client-proxy.md)。

页面重构：启动、安装、工具、关于统一采用首页的深色图片 Hero、卡片、图标、12/14/16 字号层级与 WinUI 主题资源；工具页增加客户端代理卡片。

旧 `SweetPotatoClient_*` 环境变量只用于迁移读取，迁移后删除，不再写入。

### 4.2 可写目录回退

`ConfigStore.ResolveConfigDirectory()`：

1. 尝试 `AppContext.BaseDirectory\Config`。
2. 写随机探针；失败或配置只读 → 视为不可写。
3. 回退：

```text
%LOCALAPPDATA%\SweetPotatoClient-Manager\Config
```

4. 便携目录已有 config 且本地没有时复制。

这是为了修复 `C:\Program Files` 安装版保存玩家名/路径页失败。

### 4.3 首次启动设置

配置文件不存在时 `IsNewConfig = true`：

- 弹窗要求玩家名（必填）和客户端目录（可浏览）。
- 保存时如目录存在，先做旧 `.git` 迁移。
- 写入 `playerName`、`clientPath`，清除首次启动标记。
- 后续正常进入主界面。

## 5. 旧 Git 客户端迁移

`LegacyMigrator.MigrateClient`：

1. `.git` 存在且 `.git/config` 含 `SweetPotatoClient`。
2. 读取 `.git/HEAD`；支持 `refs/heads/...` 和 `packed-refs`。
3. 哈希写入 `version.txt`。
4. 递归删除 `.git`（最多重试 5 次）。
5. 删除旧 `SweetPotatoClient_*` 环境变量。
6. 写日志。

只删除 `.git`，不删除客户端的其他 Git 辅助目录；当前更新逻辑不依赖它们。

## 6. Git smart HTTP v2 协议

### 6.1 为什么不用 Git 可执行文件

目标不是重新分发 Git，而是移除 Git 的大量无关功能：

- 不需要索引/暂存区
- 不需要 reflog、分支、合并、rebase
- 不需要完整历史
- 不需要 `.git/objects` 的长期对象库
- 只需要安装/更新所需的 **commit + tree + blob pack**

实现位于 `Services/Git/`，使用 SharpZipLib 只负责 zlib 解压。

### 6.2 发现

```http
GET /LiSFeDCo/SweetPotatoClient.git/info/refs?service=git-upload-pack
Git-Protocol: version=2
Accept: application/x-git-upload-pack-advertisement
```

Forgejo 返回：

```text
# service=git-upload-pack
0000
version 2
agent=...
ls-refs=unborn
fetch=shallow wait-for-done filter
object-format=sha1
0000
```

客户端跳过 HTTP smart 服务声明和 flush，解析 `version 2` 与能力。

### 6.3 ls-refs

```text
command=ls-refs
agent=SweetPotatoClient-Manager/0.1
object-format=sha1
0001
peel
symrefs
unborn
0000
```

读取 `refs/heads/main`；没有时回退 `HEAD`。提交必须是 40 位 SHA-1 十六进制。

### 6.4 fetch 请求

安装/完整快照：

```text
command=fetch
agent=SweetPotatoClient-Manager/0.1
object-format=sha1
0001
want <latest>
deepen 1
ofs-delta
done
0000
```

增量更新：

```text
command=fetch
agent=SweetPotatoClient-Manager/0.1
object-format=sha1
0001
want <latest>
have <local>
shallow <local>
ofs-delta
done
0000
```

关键点：

- 有 manifest、且本地存在可解析的对象时，增量请求 `thin-pack`；缺失基对象从 manifest/tree/commit 缓存解析。
- 无 manifest 的旧客户端：先用 `filter blob:none` + `deepen 1` 只拉 tree，建立基线 manifest，再走增量。
- `deepen 1` 只用于安装/完整快照；增量更新不加深。
- `shallow <local>` 告诉服务端本地只有当前快照，没有父提交。
- 服务器返回的 packfile 段固定用 side-band-64k 多路复用。

### 6.5 响应 section

fetch 响应可能有：

```text
acknowledgments
shallow-info
packfile
```

客户端忽略 ack/shallow 内容，直到 `packfile` section，然后读取 sideband：

- channel 1：pack 数据
- channel 2：服务端进度（忽略）
- channel 3：错误（抛出）

### 6.6 pack 解析

`GitPackReader` 支持：

```text
PACK v2/v3
OBJ_COMMIT (1)
OBJ_TREE (2)
OBJ_BLOB (3)
OBJ_TAG (4)
OBJ_OFS_DELTA (6)
OBJ_REF_DELTA (7)
```

- 对象头：3 位类型 + 变长未压缩大小。
- zlib 使用 SharpZipLib `Inflater`；保留未消费输入的 pushback。
- OFS_DELTA：按对象起始偏移计算基对象。
- REF_DELTA：记录前向引用，全部对象读完后解析。
- delta 指令支持 copy/insert，校验 base size/result size。
- 每个对象重新计算 Git SHA-1。
- `PackChecksumStream` 在流式读取时保留最后 20 字节作为 trailer，增量计算其余字节的 SHA-1；读完 pack 后校验 trailer。
- tree/commit/tag 保留在内存；blob 落到临时目录，避免整包进 RAM。

### 6.7 tree 解析

`GitTreeResolver`：

- 读 commit 的 `tree <sha>`。
- 递归解析 tree 条目：`<mode> <name>\0<20-byte sha>`。
- 普通文件生成 `path → blob sha/mode`。
- `40000` 递归目录。
- `160000` submodule 跳过。
- 未变更子树可能不在增量 pack 中，从 `.sweetpotato/trees/<sha>.tree` 读取。
- 拒绝 `.sweetpotato` 和非法路径段。

### 6.8 临时对象存储

`GitObjectStore`：

- 本次 fetch 的临时目录：

```text
%LOCALAPPDATA%\SweetPotatoClient-Manager\temp\git-<guid>\objects-<guid>
```

- blob 写入临时文件；tree/commit 保留 byte[]。
- 操作完成删除临时目录。
- 不把对象写入客户端 `.git`。

## 7. 安装首版本

`InstallPage` 目标目录：

- 若选择的叶子目录不是 `SweetPotatoClient`，自动追加一层。
- `GitStreamingService.InstallAsync` 要求目标为空。
- 流程：

```text
发现 Git v2
→ ls-refs 最新 main
→ fetch want latest + deepen 1
→ 解析 pack
→ 解析 commit tree
→ 写文件
→ 写 version.txt
→ 写 .sweetpotato/manifest.json
```

安装时 `preserveOptions=false`，仓库中的 `options.txt` 正常写入。

实测：

```text
完整浅 fetch + checkout：约 172–202 秒
tracked tree：约 6030–6035 个文件
客户端目录：约 2.3 GB
```

## 8. 增量更新

### 8.1 检查 UI

`ClientService.PreviewAsync` 仍调用 Forgejo compare API 展示提交/文件列表：

```text
GET /api/v1/repos/.../compare/{local}...{latest}
```

这是为了快速展示提交历史；**实际应用更新**走 Git fetch，不依赖 compare 的文件列表。

### 8.2 应用更新

`ClientService.UpdateAsync`：

1. `OptionsBackupService.Create` 备份 `options.txt`。
2. `PclService.Unlock`。
3. `GitStreamingService.UpdateAsync`：
   - 读 `.sweetpotato/manifest.json`
   - 取最新 ref
   - 若 `manifest.Commit == latest`，直接返回
   - 发送 `want latest`、`have local`、`shallow local`
   - 只下载变更 pack
   - 用 manifest/tree 缓存解析新 tree
   - 写入/删除文件
   - 保存 manifest、`version.txt`
4. `finally` 恢复 options、PCL 回锁。

### 8.3 manifest 与删除

manifest 保存：

```json
{
  "format": 1,
  "commit": "<sha>",
  "tree": "<sha>",
  "shallow": true,
  "files": {
    "mods/example.jar": { "blob": "<sha>", "mode": "100644" }
  }
}
```

更新时：

- 新 tree 有、旧 manifest 无 → 新增
- 旧 manifest 有、新 tree 无 → 删除
- blob 相同/本地文件存在 → 不重复写
- blob 对象不在增量 pack（未变更）→ 复用本地文件
- 路径变化 → 旧路径删除 + 新路径写入（自然处理重命名）

`options.txt` 在更新时跳过写入和删除，保持本地设置。

### 8.4 旧客户端基线

没有 manifest 时不再直接下载完整 2.3 GB：

```text
tree-only fetch（filter blob:none + deepen 1）
→ 解析旧 commit 的 tree
→ 写 manifest（path → blob）
→ 再执行增量 fetch
```

实测 tree-only 基线：

```text
对象：561（1 commit + 560 tree）
耗时：约 0.4 秒
```

如果旧客户端目录缺少上游 tracked 文件（例如历史删除的 `git/` 目录），thin pack 的基对象无法从本地恢复，客户端会回退完整 Git 快照；完成一次后 `.sweetpotato` 和文件恢复完整，后续更新可走增量。

### 8.5 回退

以下情况回退 **完整 Git 快照**：

- tree-only 基线失败
- tree 缓存缺对象
- thin pack 基对象既不在 pack，也不在 manifest/tree/commit 缓存
- pack 解析/校验异常

完整快照仍走 Git fetch（`deepen 1`），不回到 archive zip。

### 8.6 实测

```text
旧客户端：8e87926b7ec304f952e717a7f355738cbe0d9fd9
最新：    ce095560b2916a0886198d17342ea24a41591ebd
增量 pack 对象：22（无 thin 时）
增量 fetch + checkout：约 2.5 秒
tree-only 基线：561 objects / 约 0.4 秒
```

真实客户端此前删除了 `git/` 目录，而旧 tree 仍跟踪其中文件，因此首次从 `8e87926` 更新会因缺少 thin 基对象回退完整快照（约 2.3 GB、数分钟）；这是“本地文件不完整”的一次性修复，之后 manifest/文件完整即可增量。

结果：新 mod 写入，旧 mod 删除，options.txt 保留，version.txt/manifest 更新。

## 9. 版本缺失/损坏恢复

触发：

```text
客户端候选存在
version.txt 缺失/为空/不是 40 位 SHA
```

启动时弹确认：

```text
无法获取客户端版本
将从上游重新拉取
会先备份 options.txt，完成后恢复
本地文件可能被上游覆盖
```

确认后：

1. 备份 options。
2. PCL 解锁。
3. `GitStreamingService.RecoverAsync`：发现 → ls-refs → fetch latest + deepen 1。
4. 覆盖式写入工作区，保留 options。
5. 保存 manifest/version.txt。
6. 恢复 options，PCL 回锁。

## 10. Manager 自更新

`ReleaseService.FetchLatestAsync` 按顺序检查：

```text
1. GitHub 主仓库 Release API
2. gh-proxy 代理后的主仓库 Release API
3. Forgejo 备用仓库 Release API
```

主仓库：

```text
https://github.com/lsfdc233/SweetPotatoClient-Manager
```

资产下载顺序：

```text
主仓库资产
→ gh-proxy + 主仓库资产
→ 备用仓库同名 Release 资产
```

选择：

1. `.zip` 且文件名含 `manager`
2. 否则 `.exe` 且含 `manager` 或 `update`
3. 同名 `.sha256` 存在时读取哈希

版本比较支持 `v?major.minor.patch(-build)?`。

`ApplyFolderUpdateAsync` 只接受目录 zip；写 PowerShell 助手：

```powershell
Wait-Process -Id <pid>
robocopy "<staging>" "<currentDir>" /MIR /XD "<currentDir>\Config"
Start-Process "<currentExe>" -WorkingDirectory "<currentDir>"
```

`build-installer.ps1` 会在签名应用后自动生成：

```text
dist\SweetPotatoClient-Manager-v0.2.5-02500.zip
```

该 zip 与安装包已发布到 GitHub Release `v0.2.5-02500`；Forgejo 备用 Release 也包含同一 zip。ReleaseService 的目录 zip 和 sha256 规则可直接使用。

## 11. Windows 原生通知

`NotificationService`：

```csharp
AppNotificationManager.Default.Register();
new AppNotificationBuilder().AddText(title).AddText(message).BuildNotification();
```

接入：

| 动作 | 通知 |
|---|---|
| 首版本安装 | 开始 / 完成 / 失败 |
| 客户端 Git 更新 | 开始 / 完成 / 失败 |
| 客户端 Git 恢复 | 开始 / 完成 / 失败 |
| Manager 检查 | 发现更新 |
| Manager 下载 | 开始 / 完成 / 失败 |

失败只写 `manager.log`。

## 12. 玩家名与头像

- 玩家名 trim，必填，≤ 32 字符，写入 config.yaml。
- Mojang 官方皮肤：
  - `/users/profiles/minecraft/{name}`
  - `/session/minecraft/profile/{uuid}`
- 解码 `textures` 的 `SKIN.url`。
- 裁切 8×8 头部并放大 128×128。
- 缓存 `%TEMP%\SweetPotatoClient-Manager-WinUI\avatar-<safeName>.png`。
- 回退 `Assets\steve.png`。

## 13. PCL 配置锁与 options.txt

### PCL

```text
<client>\PCL\config.v1.yml
```

- 存在且只读 = 已锁定。
- `Unlock()` 清除只读。
- `Relock()` 设置只读。
- 更新/恢复自动处理；配置页可手动切换。

### options.txt

```text
%LOCALAPPDATA%\SweetPotatoClient-Manager\options-backup\options.txt
%LOCALAPPDATA%\SweetPotatoClient-Manager\options-backup\options.path
```

- 更新/恢复前备份。
- 只在路径一致时恢复。
- Git checkout 对 `options.txt` 跳过写入/删除。

## 14. 数据路径与日志

```text
%LOCALAPPDATA%\SweetPotatoClient-Manager\
├─ manager.log
├─ temp\
│  ├─ git-<guid>\
│  └─ apply-winui-update.ps1
└─ options-backup\
```

客户端内：

```text
.sweetpotato\
├─ manifest.json
└─ trees\<sha>.tree
version.txt
```

## 15. 安装包与构建

### 15.1 publish

`publish.ps1`：

```powershell
dotnet build -c Release -r win-x64
robocopy bin\...\win-x64 dist\SweetPotatoClient-Manager /MIR /XD <source>\Config
```

- 排除 `Config`，避免把开发机运行期配置打进安装包。
- 排除源目录 `dist`/`signing`（csproj Remove）。

### 15.2 Inno Setup

`SweetPotatoClient-Manager.iss`：

```iss
DefaultDirName={autopf}\{#MyAppName}
OutputBaseFilename=神秘红薯管理器 v{#MyAppVersion}
OutputDir=.
LicenseFile=LICENSE
SetupIconFile=icon.ico
[Files]
Source: "dist\SweetPotatoClient-Manager\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "icon.ico"; DestDir: "{app}"; Flags: ignoreversion
```

`build-installer.ps1` 从 `VERSION` 同步 `MyAppVersion`。当前输出：

```text
神秘红薯管理器 v0.2.5-02500.exe
```

新增文件/DLL/子目录自动打包；路径为脚本相对路径，项目整体迁移不需要改绝对路径。

### 15.3 一键构建

`build-installer.ps1`：

```text
读取 VERSION
→ 同步 iss MyAppVersion
→ publish.ps1
→ 签名应用 exe
→ 生成 Manager 自更新目录 zip
→ ISCC.exe 编译安装包
→ 签名安装包
```

### 15.4 签名

- 自签名 `CN=LiSFeDCo_`，RSA 3072，SHA-256，3 年。
- `signing/create-cert.ps1` 生成 PFX/CER/随机密码。
- `signing/sign.ps1` 用 Windows SDK signtool，DigiCert 时间戳。
- PFX、密码、CER 不提交。
- 其他玩家电脑默认不信任自签名证书。

## 16. 构建尺寸参考

`v0.2.5-02500` 自包含：

```text
dist：约 217.04 MB / 523 文件
安装包：约 60.81 MB
```

`v0.2.2-02201` framework-dependent：

```text
dist：约 115.98 MB / 238 文件
安装包：约 33.84 MB
```

## 17. 已知限制与注意事项

1. **范围限制（有意）**：只实现 fetch；push、merge、rebase、完整历史不属于 Manager 职责，不引入。
2. thin-pack 已支持；若基对象既不在 pack，也不在 manifest/tree/commit 缓存，回退完整 Git 快照。
3. submodule/gitlink、Windows symlink 语义尚未实现；遇到 `160000` 会跳过。
4. 没有 manifest 时先用 tree-only 基线；若本地缺少 tracked 文件，仍可能回退完整快照。
5. 恢复是覆盖式，不删除 manifest 之外的本地额外文件。
6. Manager 自更新读取 GitHub 主 Release、gh-proxy 和 Forgejo 备用 Release；当前 v0.2.5-02500 已上传目录 zip。
7. 自签名证书其他机器可能显示未知发布者。
8. 客户端仓库约 2.3 GB，首次安装/恢复耗时取决于网络。
9. 首页支持离线、Microsoft 和第三方账号。启动前保存待提交的快捷设置，游戏设置页会重新校验高级 JVM 参数。保存失败会阻止本次启动。
10. 客户端识别只认 `SweetPotatoClient.json`/`.jar`，不识别其他 Minecraft 实例。
11. 配置写入成功后再替换内存快照。账号写入后若配套配置写入失败，尝试恢复账号文件。两个文件之间没有跨进程崩溃事务保障。
12. `v0.2.2-02201` 及更早的 framework-dependent 安装包仍依赖 Windows App Runtime；应使用 `v0.2.2-02202` 及以后。
