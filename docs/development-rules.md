# 开发规则

> 适用：SweetPotatoClient-Manager `v0.2.5-02500` 及以后  
> 旧版更新器（≤ `v0.0.7-00731`）的规则见 [old-version/development-rules.md](old-version/development-rules.md)，两者不要混用。

## 1. 项目边界

当前项目是 **WinUI 3 / C#/.NET 原生 Manager**。

必须保持：

- 不调用 Git 可执行文件，不打包 Git/MinGit。
- 客户端安装/更新使用内置的 **Git smart HTTP v2 fetch**（`Services/Git/`）。
- 不创建 `.git` 对象库。安装基线、按需更新状态和历史原件放在实例的 `.sweetpotato/` 下。
- 不引入 Java/JRE/JDK、Gradle、Compose、Miuix、WebUI。
- 不使用自解压启动器。
- 首次安装写入 `version.txt`。按需更新遵循[更新中心](update-center.md)的逐项记录和上次应用提交。
- 通过 Git smart HTTP v2 读取目录树，按目标提交从 Forgejo 获取选中的内容并验证 Git Blob。

可以保留的历史兼容代码：

- 读取旧 `.git` 并迁移为 `version.txt`；
- 读取旧 `SweetPotatoClient_*` 环境变量后删除。

不得因为“兼容”重新把 **Git 可执行文件**、MinGit 或 Java 变成运行依赖；允许使用 Git 协议本身。

## 2. 分支与提交

- 主分支：`main`。
- 当前项目按单人/小团队模式直接提交 `main`，不强制 PR。
- 提交前确认 `git status` 干净或只含预期改动。
- 版本提交建议：

```text
版本：vX.Y.Z-NNNNN；<一句话摘要>
```

- 功能/修复提交建议：

```text
<模块>：<做了什么>
修复 <问题>：<怎么修>
```

- 一次提交尽量只做一类改动；版本号、构建脚本、文档可以随版本提交。
- 不提交构建产物：

```text
dist/
bin/
obj/
神秘红薯管理器 v{版本}.exe
signing/*.pfx
signing/*.cer
signing/password.txt
```

这些已在 `.gitignore` 中。

## 3. 版本号与 Tag

### 3.1 格式

```text
vMAJOR.MINOR.PATCH-NNNNN
```

示例：

```text
v0.2.5-02500
```

- `02202` 为 5 位构建号。
- 同一功能集重新打包，递增构建号。
- 功能/兼容性变化，递增 patch/minor/major。

### 3.2 单一来源

`VERSION` 是版本唯一来源：

```text
v0.2.5-02500
```

发布前必须同步以下位置：

| 文件 | 字段 |
|---|---|
| `VERSION` | 完整版本 |
| `Services/Models.cs` | `AppInfo.Version` |
| `SweetPotatoClient-Manager.csproj` | `InformationalVersion`、`Version`、`FileVersion`、`AssemblyVersion` |
| `publish.ps1` | `--Zip` 输出文件名 |
| `SweetPotatoClient-Manager.iss` | `#define MyAppVersion`（由 `build-installer.ps1` 自动同步） |

`build-installer.ps1` 当前只自动同步 Inno 版本。`AppInfo.Version`、csproj 和 zip 名称仍需随版本手工修改；**不要**用全局字符串替换 `030xx`/`022xx`，历史上曾误替换掉 NuGet 包版本。

### 3.3 Tag

- 使用 annotated tag，名称与 `VERSION` 一致。
- 发布顺序：先提交并推送 `main`，再推送 tag。
- 已发布 tag **原则上不移动**。
- 如需按产品要求重命名/重指历史 tag：
  1. 必须明确记录旧 tag → 新 tag 的映射；
  2. 先删除远端旧 tag，再推送新 tag；
  3. 在 `changelog.md` 的“Tag 修正”中记录；
  4. 明确哪些旧提交会因此失去 tag。

当前已修正的映射：

| 当前 tag | 指向 | 说明 |
|---|---|---|
| `v0.2.0-02001` | `79eebfb` | 原 `v0.2.0-03001` |
| `v0.2.0-02002` | `d0e1878` | 原 `v0.2.0-03002` |
| `v0.2.1-02107` | `959fdb1` | 原 `v0.2.0-03003` |
| `v0.2.2-02201` | `4439b35` | 首次启动/恢复/通知 |
| `v0.2.2-02202` | `3387f3d` | 自包含 WinAppSDK |
| `v0.2.3-02202` | `42ab257` | 内置 Git v2 流式 fetch |
| `v0.2.4-02301` | `90a11ff` | thin、校验、tree-only 基线 |
| `v0.2.5-02500` | `6e416f6` | 五页 UI、启动页、双仓库/加速 |

`94fac7e`（WinUI 主重构）和 `01d5e29`（更新确认/发布目录修正）在 tag 修正后没有 release tag，但仍是 `main` 历史的一部分。

## 4. 源码组织约定

```text
Services/     业务服务与模型；不得依赖具体 Page
Views/        WinUI Page；只做展示/交互
MainWindow    导航、启动编排、首次启动/恢复确认
UiHelpers     对话框/文件选择器等 UI 公共函数
```

新增功能时：

1. 先判断是 UI 逻辑还是业务逻辑；
2. 业务逻辑放 `Services`；
3. UI 只调用 `ManagerContext` 或服务方法；
4. 长任务使用 `async`，不要阻塞 UI 线程；
5. 跨线程更新 `ManagerState` 必须通过 `DispatcherQueue`。

### 4.1 ManagerContext

- UI 与 Service 的协调层。
- 所有耗时操作应设置 `State.Busy`、`State.Phase`、`State.Progress`。
- 日志统一走 `ManagerContext.AddLog`，内部写 `manager.log` 并更新 UI 日志集合。
- 新增业务动作优先暴露为 `ManagerContext` 方法，页面不直接 new Service。

### 4.2 路径安全

任何把仓库相对路径落到客户端目录的操作必须使用安全路径检查：

```csharp
var full = Path.GetFullPath(Path.Combine(clientPath, relative));
if (!full.StartsWith(root + Path.DirectorySeparatorChar, ...))
    throw new IOException("仓库路径越界");
```

不要直接 `Path.Combine` 后写文件。

### 4.3 配置

- 读写 `ConfigStore`，不要直接拼 `AppContext.BaseDirectory\Config`。
- `Program Files` 安装版必须走 `%LOCALAPPDATA%` 回退。
- 不新增用户环境变量作为运行期配置。
- 旧环境变量只允许在迁移时读取并删除。

### 4.4 更新/恢复

- options.txt 必须在操作前备份、操作后恢复。
- PCL 配置在操作前解锁，结束后回锁（即使失败）。
- 更新时过滤 `options.txt` 自身变更。
- 恢复允许覆盖现有客户端，但不要删除玩家额外文件。
- 写 `version.txt` 必须是 40 位提交哈希。

### 4.5 通知

- 使用 `NotificationService.Show`。
- 通知失败只写日志，不影响主流程。
- 新增长任务时至少考虑：开始、成功、失败三类通知。
- 不要在通知里放敏感路径/凭据。

### 4.6 Git 流式协议

- 协议实现只能放在 `Services/Git/`，不得从页面直接发 pkt-line/HTTP 请求。
- 新增 fetch 行为必须优先参考本地 Git 源码：
  - `Documentation/gitprotocol-v2.adoc`
  - `Documentation/gitformat-pack.adoc`
- 当前只实现 `ls-refs` + `fetch`，不实现 push/merge/rebase/完整历史。
- 默认不请求 `thin-pack`；因为客户端没有 `.git` 对象库，无法补 thin pack 的基对象。
- pack 必须支持：
  - `OBJ_COMMIT/TREE/BLOB/TAG`
  - `OFS_DELTA`
  - `REF_DELTA`
- 不得把完整 pack 或全部 blob 长期保存在内存。
- `.sweetpotato/manifest.json` 是更新删除/重命名的依据，不能只写 `version.txt`。
- tree 缓存只保存 tree 对象，不保存 blob 历史。
- 修改 fetch/pack 后必须验证：
  - 完整空目录安装
  - 旧 commit → 最新 commit 增量
  - 删除文件、options.txt 保留、manifest 更新
  - 失败时回退完整快照

### 4.7 UI 与启动器

- 当前开发分支的侧栏依次为首页、更新和下载、历史与恢复、启动、安装、工具、关于。
- 启动页只允许启动配置目录中的 SweetPotatoClient：
  - 目录必须含 `SweetPotatoClient.json` 或 `SweetPotatoClient.jar`。
  - 不得扫描 `versions/` 下其他实例。
  - 不得把 `mods/`、`options.txt`、`PCL/` 当作客户端识别依据。
- 启动必须由用户显式点击“启动游戏”；不得自动启动。
- 启动页是 WinUI 重新设计，不复制 PCL-CE 的 Avalonia UI。
- 首次启动设置必须提供“开发人员模式”复选框，并写入 `config.yaml`。
- 安装页负责安装整合包。历史与恢复页管理实例记录、备份和恢复目标。更新和下载页统一负责重新比对、选择、确认和执行。
- 关于页为 PCL-CE 风格，但使用 WinUI 控件与侧栏布局。

### 4.8 仓库与更新源

- GitHub 主仓库：

```text
https://github.com/lsfdc233/SweetPotatoClient-Manager
```

- Forgejo 备用：

```text
https://git.lsfstudio.top:21619/LiSFeDCo/SweetPotatoClient-Updater
```

- 国内加速：

```text
https://gh-proxy.com/
```

- 检查/下载顺序：GitHub 主仓库 → gh-proxy → Forgejo 备用。
- 贡献者从 GitHub 主仓库拉取；Forgejo 是镜像/备用。
- GitHub 仓库必须使用 **SHA-1** 对象格式；SHA-1 与 SHA-256 仓库不能互推。
- 发布时需同时推送 `main` 和 tag 到 `origin`（Forgejo）与 `gh`（GitHub）。
- Manager 自更新 Release 必须上传目录 zip；安装包文件名应包含版本。

### 4.9 SweetPotato 登录服务器

- 首次启动必须是两步：整合包/仓库，玩家/服务器/TLS/开发人员模式。
- 默认服务器 `ce.lsfstudio.top:25555`，默认 TLS 开启；`https://` 或 `http://` 由 `serverTls` 决定。
- `boot=true` 的启动上报、登录、注册不受 Cookie 强制校验；`session` 等后续通信必须同时上报玩家名和 Cookie。
- Cookie 有效期 7 天；服务端返回 `cookie_expired` 时客户端必须清理并重新登录。
- 密码只在弹窗中存在并用于本次请求，不得写入配置或日志；服务端日志只保存随机盐 + SHA-256。
- `online-mode=false` 时必须通过 AuthMe；`online-mode=true` 时跳过密码、直接签发 Cookie。
- 关于页的服务器设置修改必须写入 `config.yaml`；地址/TLS/玩家名改变必须清除旧 Cookie。
- 服务端插件与数据库实现位于 `D:\lsfdc\Services\神秘红薯服务器\spcm-bridge`，协议见 `docs/server-auth.md`。

### 4.10 客户端代理（Tailscale / Headscale）

- Manager **不得**把完整官方 Tailscale/tailscaled 二进制打进安装包或复制到自身目录；只优先调用本机官方 `C:\Program Files\Tailscale\tailscale.exe`。
- 缺少系统 Tailscale 时使用 Manager 自行构建的 `Assets/spcm-tsnet.exe`（`tailscale.com/tsnet` 用户态客户端，源码 `Native/spcm-tsnet/main.go`）；内嵌 helper 不创建 TUN、不安装服务。为让普通程序访问 `100.64.0.1:25565`，开启内嵌代理时通过 UAC 临时向回环接口添加 `100.64.0.1/32`（helper 自身不要求常驻管理员）。
- 内嵌模式通过 `proxyEmbeddedRelays` 本机回环转发访问 `100.64.0.1`；系统模式直接使用系统 Tailscale。
- 工具页负责外部客户端状态检测、`tailscale login`、auth-id 上报、连接确认、目标 `100.64.0.1:25565` TCP 探测。
- `auth-id` 上报必须验证登录 Cookie；Cookie 过期时先重新登录再重试注册。
- Headscale 操作只能由 Bukkit 插件通过 SSH + `headscale` CLI 执行；不得在 Manager 中保存 Headscale root 私钥。
- 开启代理不修改 hosts/DNS；系统模式不默认执行 `tailscale down`，内嵌模式关闭时结束 helper。
- 服务端 `proxy` 配置与 Headscale 密钥仅保存在服务器插件目录，不提交到公开仓库。

## 5. 构建与安装包

### 5.1 环境

- .NET SDK 10
- Windows App SDK 1.8
- Inno Setup 7：

```text
D:\lsfdc\IDE\Inno Setup 7\ISCC.exe
```

- Windows SDK `signtool.exe`

### 5.2 构建目录

```powershell
.\publish.ps1
```

输出：

```text
dist\SweetPotatoClient-Manager\
```

- `WindowsAppSDKSelfContained=true`
- `SelfContained=true`
- 不要把 `dist`/`signing` 再打进构建输出（csproj 已 Remove）。

### 5.3 安装包

```powershell
.\build-installer.ps1
```

此脚本必须保持以下顺序：

```text
同步 Inno 版本
→ publish
→ 签名应用 exe
→ Inno 编译
→ 签名安装 exe
```

- Inno `[Files]` 必须保持目录通配，不能回退到逐文件清单。
- `SetupIconFile` 和 `ApplicationIcon` 都使用 `icon.ico`。
- 自包含运行时后，不得再要求用户安装 Windows App Runtime 1.8。

### 5.4 证书

- PFX、密码、CER 不提交。
- 证书/密码由 `signing/create-cert.ps1` 在本机生成。
- 自签名证书不是公共信任证书；发布说明必须保留“其他机器可能显示未知发布者”的提醒。
- 更换证书后必须重新签名应用和安装包。

## 6. 测试清单

发布前至少执行：

1. `dotnet build -c Release -r win-x64` 无错误。
2. `publish.ps1` 输出目录包含 `SweetPotatoClient-Manager.exe`、`icon.ico`、`Microsoft.WindowsAppRuntime.dll`、`ICSharpCode.SharpZipLib.dll`，且不包含 `Config`。
3. 删除/重命名 `Config` 后启动：出现首次启动设置，可保存玩家名/客户端路径。
4. 有客户端时启动默认进入 **首页**。
5. 旧 `.git` 客户端：迁移后 `version.txt` 正确、`.git` 消失。
6. 无 `version.txt` 客户端：出现版本恢复提示。
7. 完整空目录 Git fetch 安装：无 `.git`、有 `.sweetpotato/manifest.json`、文件数正确。
7.1 启动页只识别 SweetPotatoClient.json/.jar，不显示其他 versions 实例。
7.2 启动页只有点击“启动游戏”才启动，测试时禁止自动启动真实客户端。
8. 旧快照 → 最新快照增量 fetch：pack 对象数远小于完整包，新增/删除文件正确。
9. 增量更新后：
   - `version.txt` = 最新 commit
   - manifest 的 commit/tree 更新
   - `options.txt` 内容保留
   - PCL 配置回锁
10. 通知注册日志出现，关键动作能弹出原生通知。
11. 安装版（Program Files）配置写入 `%LOCALAPPDATA%`，首页/工具页可正常打开。
12. Inno 安装/卸载正常；输出文件名为 `神秘红薯管理器 v{版本}.exe`；安装后 exe 签名有效。
12.1 GitHub/Forgejo main 与 tag 均已推送；Release 已上传安装包和自更新 zip。
13. 检查 `git status` 无构建产物/证书泄露。
## 7. 文档规则

- 当前版本文档放在 `docs/`：

```text
docs/README.md
docs/technical.md
docs/changelog.md
docs/development-rules.md
```

- `≤ v0.0.7-00731` 的旧版文档放在：

```text
docs/old-version/
```

- 当前文档不要混入 Java/Self-extract/Git 更新器规则。
- 修改架构、配置路径、API、构建/签名流程时，同步更新 `technical.md`。
- 每个发布版本必须在 `changelog.md` 增加条目，写明：
  - 版本、commit/tag
  - 用户可见变化
  - 技术/兼容性变化
  - 已知限制
- 文档中的路径、变量名、命令必须可从当前源码/脚本复核。
- 不确定的历史细节要标注“据历史记录”，不要臆造实现。
