# 管理器更新与发布

## 数据与迁移

安装版通过 Velopack Setup 按用户安装，使用 `%LOCALAPPDATA%\SweetPotatoClient-Manager\Data`。便携版从根目录启动，使用根目录的 `Data`。开发构建以程序目录为根，不启用自更新。配置、账号、首页、缓存和日志放在程序替换目录外。迁移入口在首次启动、新数据目录尚无配置时显示。选择旧目录或其中的 Config，仅复制 config.yaml、account.json、home.json；校验成功后才移动暂存目录，目标非空时拒绝覆盖。旧版卸载和旧快捷方式清理由用户在验证后自行决定。

## 检查、下载与安装

入口在「更新和下载」。默认开启启动检查和自动下载，关闭预览版。在“详情与设置”可调整上述选项或重新检查。检查和下载不占用游戏任务锁。取消、下载失败或更新源异常时可重试。重新启动后检查同一版本时可复用校验通过的包。

ReleaseService 验证 RSA 签名、版本通道、文件名和哈希。通过 GitHub 与 Forgejo 的公开 Release API 获取候选，主站不可用时尝试加速源。只有版本及完整包 SHA-256 匹配才跨源下载。首次安装便携版没有基包，跨基线或差分失败也走全量。差分重建时 ZIP 元数据可能不同，校验签名索引中的逐文件 SHA-256 和完整文件集合。

ManagerUpdates 负责二次校验、备份、退出并交给 Velopack。游戏会话、写入任务及未处理草稿会阻止或推迟安装。退出时安装只对本次空闲退出生效。新版窗口加载后确认启动。重启安装两分钟后仍未确认会提示恢复。必要时关闭管理器，运行安装根目录的 `SPCM-Recovery/Recovery.exe`，确认后将当前程序另存并恢复上一份 current；保留用户数据。恢复后暂停后台更新，可从更新中心手动检查。首次安装未发生过应用内升级时没有上一版本快照。

## 构建与双源发布

1. 更新 VERSION、AppInfo.Version、项目版本和 docs/releases 下的同名说明。正式 Tag 为 vX.Y.Z-NNNNN，包版本为 X.Y.Z，每次正式发布必须递增。预览 Tag 可加 -preview.N。不要只增加构建序号。
2. Windows 上运行 `dotnet run --project Tests/Updates.Tests.csproj -c Release`。固定 CLI 和 SDK 为 1.2.161。CI 用 -Unsigned 构建，检查程序、恢复工具、许可、配置排除、哈希和版本，不持有签名私钥。
3. 用 PowerShell 7.4+ 运行 `./build-installer.ps1`。提供本机 signing 目录的签名材料、Windows SDK 和 .NET Framework 4 编译器。密钥须匹配客户端内置公钥。首版只有完整包；之后用 `-PreviousFull <已验签的上版完整包路径>` 生成相邻版本差分。每次使用全新的输出路径，默认 dist/releases/版本号。publish.ps1 和旧 Inno 脚本仅供历史参考。
4. 运行 `dotnet run --project Tests/Updates.Tests.csproj -c Release -- --verify-release dist/releases/v0.4.0-04026`（替换成实际目录）。核对签名、安装升级、便携迁移、未安装游戏时的更新入口和失败恢复。
5. 两站推送相同提交和带注释 Tag；上传同一套 Setup、Portable、完整包、可选差分包、releases.win-x64.json 及其 .sig、SHA256SUMS 及其 .sig。使用草稿，核对文件大小和 SHA-256 后再公开。不要上传旧版目录更新 ZIP 或私钥。发布后运行 `dotnet run --project Tests/Updates.Tests.csproj -c Release -- --check-live-release` 验证正式索引。
