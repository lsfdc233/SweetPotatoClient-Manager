# SweetPotatoClient-Manager

SweetPotatoClient 的 Windows 原生 Manager，WinUI 3 / C#/.NET。

**不使用 Git 可执行文件，不依赖 Java，不使用 WebUI、Gradle 或自解压启动器。**

## 项目位置

```text
D:\lsfdc\Projects\SweetPotatoClient-Manager
```

## 页面

| 页面 | 作用 |
|---|---|
| 首页 | 每日欢迎、启动游戏、最近 30 天的记录和可编辑磁贴 |
| 更新和下载 | 勾选新增与禁用、查看差异、备份配置、恢复历史 |
| 启动 | 只启动配置目录中的 SweetPotatoClient，不扫描其他 Minecraft 实例 |
| 安装 | 安装整合包，选择现有实例，进入「更新和下载」 |
| 工具 | 开发人员模式、PCL 配置、日志等占位工具 |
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

- 行内可单独操作，组内仅应用筛选结果中的已选项，底部跨组执行全部已选。应用后自动核对剩余差异。版本说明按路径显示 Git 提交原题，多组件提交收录在本次更新概览。
- 每个 Mod 的「新增」与「禁用」可以独立选择。相似文件会相邻展示。玩家自装的 Mod 默认保留。
- 禁用会把原件保存在该实例的历史目录。通过「备份与恢复」可逐项撤回。
- 「更多」提供玩家配置备份和手动全量校验。普通更新失败时保留已校验的下载。
- 首次使用会从原有清单和 `version.txt` 导入基线。旧版管理器无法理解部分更新，请避免在同一实例交替使用。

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

当前 GH Release：

```text
v0.2.5-02500
```

包含版本化和自更新 zip。

## 构建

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
神秘红薯管理器 v0.2.5-02500.exe
```

安装包文件名由版本号动态生成。

## 文档

- [docs/README.md](docs/README.md)
- [docs/technical.md](docs/technical.md)
- [docs/changelog.md](docs/changelog.md)
- [docs/development-rules.md](docs/development-rules.md)
- [docs/handoff.md](docs/handoff.md)
- [docs/old-version/README.md](docs/old-version/README.md)

## 当前版本

```text
v0.2.5-02500
```
