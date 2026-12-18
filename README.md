# SweetPotatoClient-Manager

SweetPotatoClient 的 Windows 原生 Manager，WinUI 3 / C#/.NET。

**不使用 Git 可执行文件，不依赖 Java，不使用 WebUI、Gradle 或自解压启动器。**

> **[v0.3.2-03233](https://github.com/lsfdc233/SweetPotatoClient-Manager/releases/tag/v0.3.2-03233)** · 下载 Windows x64 便携 ZIP 或安装包；安装包输出为 `神秘红薯管理器 v0.3.2-03233.exe`。
>
> 建议先复制一份游戏实例进行试用。旧版管理器无法识别部分更新的状态，请避免在同一实例交替使用两个版本。

## 快速上手

1. 在「安装」选择已有的 SweetPotatoClient 实例，或首次安装完整整合包。
2. 打开「更新和下载」，查看推荐更新和需要确认的文件。管理器在本机按内容哈希比对 Mod，不上传本地清单。玩家自装或修改过的 Mod 默认保留。
3. 核对勾选范围和下载量，确认后才会下载所需文件。应用后可以继续处理剩余差异，即使首页已不再提示新版。
4. 需要撤销时，点击完成提示中的「预览撤销本次变更」，或从「历史与恢复」选择历史记录，确认差异后再恢复。

## 页面

| 页面 | 作用 |
|---|---|
| 首页 | 每日欢迎、启动游戏、最近 30 天的记录和可编辑磁贴 |
| 更新和下载 | 核对差异、选择新增与禁用、预览并确认恢复 |
| 历史与恢复 | 查看运行记录与 Mod 组合、创建配置备份、定位历史版本 |
| 启动 | 只启动配置目录中的 SweetPotatoClient，不扫描其他 Minecraft 实例 |
| 安装 | 安装整合包，选择现有实例，进入「更新和下载」 |
| 工具 | 客户端代理（系统 Tailscale / 内嵌轻量 tsnet）、开发人员模式、PCL 配置、日志 |
| 关于 | 版本、主/备仓库、贡献者、更新检查 |

启动页是 WinUI 重新设计，不复用 PCL-CE 的 Avalonia 顶栏；只复用 Minecraft 启动参数逻辑。

## 首页和服务器列表

- 点击「编辑卡片」切换标准式、沉浸式或紧凑式，调整每日欢迎、自定义背景与压暗程度。「重播欢迎」可随时预览，点击或按 Esc 跳过。
- 标准式与沉浸式可查看最近 30 天的活跃和崩溃记录，选择日期可查看详情。紧凑式只显示启动栏。时长来自本地运行记录，包含菜单、挂机等时间，跨午夜按本地日期拆分。运行崩溃和异常退出计入崩溃数，启动失败另列。
- 「编辑布局」支持拖动排序，也可从尺寸菜单前移、后移、移除或切换 1×1、2×1、1×2、2×2。点击「保存布局」保留改动。快捷访问、冒险计划与外观设置均写入管理器配置目录下的 `home.json`。背景只记录本地路径。
- 服务器磁贴优先读游戏实例根目录的 `home-servers.json`，可随整合包分发。文件不存在时读取 Java 版 `servers.dat` 的可见条目。首页自动查询前三项中的非维护服务器，点击「全部」可查看其他服务器或刷新。查询失败仍可尝试进入。使用自定义端口时，请在地址中写明端口。

```json
[
  { "name": "生存服", "address": "play.example.org:25565", "wiki": "https://example.org/wiki" },
  { "name": "活动服", "address": "event.example.org", "maintenance": true }
]
```

`maintenance` 与 `wiki` 为可选项。维护中的服务器不能从首页进入。配置 HTTPS Wiki 后，可在「快捷访问」中勾选「服务器 Wiki」并选择要打开的地址。

## 首次启动

检测不到 `config.yaml` 时弹窗询问：

- 玩家名
- 客户端目录
- **开发人员模式**复选框（写入配置）

配置写入：

```text
Config/config.yaml
```

安装到 `Program Files` 时回退：

```text
%LOCALAPPDATA%\SweetPotatoClient-Manager\Config\config.yaml
```

## 客户端识别

Manager 只识别：

```text
SweetPotatoClient.json
或 SweetPotatoClient.jar
```

标识文件所在的目录，不通过 `mods/`、`options.txt` 等特征猜测，也不会把 `versions/` 下的其他实例当成 SweetPotatoClient。

启动页只启动配置目录中的这一个客户端。

## 安装和按需更新

首次安装通过内置 Git smart HTTP v2 获取完整快照。打开「更新和下载」会重新扫描差异，按选中项下载。启动时的新版提醒只比较上次成功应用的目标提交与当前上游提交。

### 确认前先看操作范围

| 操作 | 会处理哪些文件 |
|---|---|
| 行内新增或禁用 | 仅当前一项，保留其他勾选 |
| 应用本组已选 | 仅本组符合当前筛选条件的已选项 |
| 应用全部已选 | 所有分组的已选项，包含被筛选隐藏或折叠的项目。可先点「查看已选」核对 |

- 新增与禁用可以独立选择。名称相似只提示可能关联。只新增时请检查是否会同时加载两个版本。同名路径已被占用时，需要同时勾选禁用旧文件或先腾出路径。
- 版本说明直接引用上游 Git 提交原文。涉及多个文件或无法明确归属的说明放在本次更新概览。
- 可选择仅忽略本次发布或持续忽略。通过「更多 → 忽略管理」取消规则。

### 备份与恢复

禁用会将 Mod 移出加载目录，原件保存在实例的 `.sweetpotato/updates/` 下。单个文件可从详情中的「历史」预览恢复。手动删除且没有缓存或下载来源的文件无法还原。

「历史与恢复 → 创建备份」可备份游戏选项、Mod 配置和光影设置。「更新和下载 → 更多」提供手动完整性检查。配置备份不包含世界存档。普通更新失败时会保留已校验的下载。

详见[更新中心的行为、状态文件和测试](docs/update-center.md)。

## 远程仓库与更新回退

主仓库：

```text
https://github.com/lsfdc233/SweetPotatoClient-Manager
```

备用：

```text
https://git.lsfstudio.top:21619/LiSFeDCo/SweetPotatoClient-Updater
```

国内加速：

```text
https://gh-proxy.com/
```

Manager 检查更新顺序：

```text
GitHub 主仓库
→ GitHub 资产经 gh-proxy
→ Forgejo 备用仓库
```

任一源失败自动尝试下一个；贡献者从 GitHub 主仓库拉取。

## SweetPotato 登录与启动上报

首次启动分两步设置：

1. 整合包路径 + Git 仓库地址
2. 玩家名 + 服务器地址（默认 `ce.lsfstudio.top:25555`，TLS 默认开启）+ 开发人员模式

每次启动向服务器上报玩家名、时间与设备信息；AuthMe 登录成功后 Cookie 写入 `config.yaml`，有效期 7 天。Cookie 失效时自动弹出重新登录；未注册玩家提供引导注册流程。服务器地址和 TLS 可在“关于”页修改。

详细协议与数据库见 [docs/server-auth.md](docs/server-auth.md)。

## 构建开发版

在 Windows 上安装 .NET 10 SDK，切换到 `review/incremental-update` 分支后，在项目根目录运行以下命令。

```powershell
dotnet build SweetPotatoClient-Manager.csproj -c Release -p:Platform=x64 -r win-x64 -o bin/Preview
dotnet run --project Tests/Updates.Tests.csproj
```

运行 `bin/Preview/SweetPotatoClient-Manager.exe` 即可试用。测试使用临时实例和模拟下载源。

## 打包正式安装程序

```powershell
.\build-installer.ps1
```

脚本自动：

1. 读取 `VERSION`
2. 同步 Inno `MyAppVersion`
3. 构建自包含程序目录
4. 签名 exe
5. 生成 Manager 自更新目录 zip
6. Inno Setup 7 编译
7. 签名安装包

输出示例：

```text
神秘红薯管理器 v0.3.2-03233.exe
```

安装包文件名由版本号动态生成。

## 文档

- [更新中心行为与测试](docs/update-center.md)
- [WinUI 交互与视觉规范](docs/DESIGN.md)
- [服务器登录与 Cookie 协议](docs/server-auth.md)
- [客户端代理（Tailscale / Headscale）](docs/client-proxy.md)
- [docs/README.md](docs/README.md)
- [docs/technical.md](docs/technical.md)
- [docs/changelog.md](docs/changelog.md)
- [docs/development-rules.md](docs/development-rules.md)
- [docs/handoff.md](docs/handoff.md)
- [docs/old-version/README.md](docs/old-version/README.md)
