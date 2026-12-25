using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SweetPotatoManager.Services.Diagnostics;

/// <summary>
/// 启动前的 Java 选择、版本 JSON/主 JAR/classpath/module path/natives/assets 校验和参数生成。
/// 这里不创建进程；MinecraftLauncher.Start 只接受预检成功的 LaunchPlan。
/// </summary>
public static class LaunchPlanning
{
    private const int MaxIssuesPerKind = 40;
    private static readonly Regex Placeholder = new(@"\$\{[^}]+\}", RegexOptions.Compiled);
    private static readonly Regex HexHash = new(@"^[0-9a-fA-F]{40}$", RegexOptions.Compiled);

    /// <summary>离线启动的兼容入口：等价于 <see cref="LaunchAccount.Offline"/> 的账号计划。</summary>
    public static LaunchPlan Build(LaunchEnvironment env, string playerName, int memoryMb, string? configuredJavaPath,
        string? server, string launcherVersion, CancellationToken ct = default, bool verifyAssetHashes = false) =>
        Build(env, LaunchAccount.Offline(playerName), memoryMb, configuredJavaPath, server, launcherVersion, ct,
            verifyAssetHashes);

    /// <summary>
    /// 生成启动计划。离线账号保持离线 UUID / accessToken=0 / user_type=legacy；
    /// 正版与第三方使用真实档案凭据；第三方还必须准备 authlib-injector（JAR + Yggdrasil 预取元数据），
    /// 缺少或校验失败会成为阻断性诊断，绝不伪造 Java agent 参数。
    /// </summary>
    public static LaunchPlan Build(LaunchEnvironment env, LaunchAccount account, int memoryMb,
        string? configuredJavaPath, string? server, string launcherVersion, CancellationToken ct = default,
        bool verifyAssetHashes = false, LaunchAuthlibAssets? authlib = null, string? world = null,
        LaunchOptions? options = null)
    {
        var issues = new IssueCollector();
        var features = new HashSet<string>(StringComparer.Ordinal);
        if (options?.OverrideSize == true) features.Add("has_custom_resolution");
        if (world != null) features.Add("is_quick_play_singleplayer");
        if (server != null) features.Add("is_quick_play_multiplayer");
        var diagnostics = new LaunchDiagnostics { At = DateTimeOffset.Now };
        var identity = account ?? LaunchAccount.Offline("");
        var playerName = (identity.Name ?? "").Trim();
        string gameDir;
        string root;
        string jsonPath;
        try
        {
            gameDir = Path.GetFullPath(env.VersionDirectory);
            root = Path.GetFullPath(env.Root);
            jsonPath = Path.GetFullPath(env.JsonPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            issues.Add(LaunchIssueKinds.VersionJsonInvalid, "启动路径无效：" + ex.Message, null);
            return Finish(diagnostics, issues, null, null, null, null, null, env, memoryMb, env.VersionDirectory, env.Root, ct);
        }
        var librariesDir = Path.Combine(root, "libraries");
        var assetsDir = Path.Combine(root, "assets");
        var nativesDir = Path.Combine(gameDir, "natives");

        if (!Directory.Exists(gameDir))
            issues.Add(LaunchIssueKinds.GameDirectoryMissing, "游戏目录不存在：" + Show(root, gameDir), gameDir);
        if (string.IsNullOrWhiteSpace(playerName))
            issues.Add(LaunchIssueKinds.PlayerNameMissing,
                LaunchAccountRules.NormalizeMode(identity.Mode) == LaunchAccountModes.Offline
                    ? "玩家名为空，无法生成离线 UUID"
                    : "玩家名为空，请先登录玩家身份", null);

        JsonObject? json = null;
        if (!File.Exists(jsonPath))
        {
            issues.Add(LaunchIssueKinds.VersionJsonMissing, "找不到版本 JSON：" + Show(root, jsonPath), jsonPath);
        }
        else
        {
            try
            {
                json = JsonNode.Parse(File.ReadAllText(jsonPath)) as JsonObject;
                if (json == null)
                    issues.Add(LaunchIssueKinds.VersionJsonInvalid, "版本 JSON 不是对象：" + Show(root, jsonPath), jsonPath);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                issues.Add(LaunchIssueKinds.VersionJsonInvalid,
                    "版本 JSON 无法解析：" + Show(root, jsonPath) + "（" + ex.Message + "）", jsonPath);
            }
        }
        if (json == null)
            return Finish(diagnostics, issues, null, null, null, null, null, env, memoryMb, gameDir, root, ct);

        var assetsIndex = Text(json["assetIndex"]?["id"]) ?? Text(json["assets"]) ?? "legacy";
        var mainClass = Text(json["mainClass"]) ?? "";
        if (string.IsNullOrWhiteSpace(mainClass))
            issues.Add(LaunchIssueKinds.MainClassMissing, "版本 JSON 缺少 mainClass：" + Show(root, jsonPath), jsonPath);
        var requiredMajor = ToInt(json["javaVersion"]?["majorVersion"]);

        // Java：配置指定时不回退；自动选择按来源优先级、兼容性、JDK、版本排序。
        JavaSelection? java = null;
        try
        {
            java = JavaDiagnostics.Detect(gameDir, root, requiredMajor, configuredJavaPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            issues.Add(LaunchIssueKinds.JavaProbeFailed, "Java 探测失败：" + ex.Message, null);
        }
        diagnostics.Java = java;
        if (java == null)
        {
            if (string.IsNullOrWhiteSpace(configuredJavaPath))
                issues.Add(LaunchIssueKinds.JavaMissing, "找不到 Java，请检查客户端 jdk 目录、JAVA_HOME 或 PATH", null);
            else
                issues.Add(LaunchIssueKinds.JavaMissing, "所选 Java 不存在，请重新选择。", SafeFull(configuredJavaPath));
        }
        else if (!java.Available)
        {
            issues.Add(LaunchIssueKinds.JavaMissing, java.Error ?? "所选 Java 不存在，请重新选择。", java.Path);
        }
        else if (!File.Exists(java.Path) || java.Version.Length == 0 || java.MajorVersion <= 0)
        {
            issues.Add(LaunchIssueKinds.JavaUnreadable,
                "无法读取 Java 版本信息：" + Show(root, java.Path), java.Path);
        }
        else
        {
            if (requiredMajor is > 0 && java.MajorVersion < requiredMajor.Value)
                issues.Add(LaunchIssueKinds.JavaVersionIncompatible,
                    $"Java {java.MajorVersion} 低于版本 JSON 要求的 Java {requiredMajor}：{Show(root, java.Path)}", java.Path);
            else if (requiredMajor is > 0 && java.MajorVersion > requiredMajor.Value)
                issues.Add(LaunchIssueKinds.JavaVersionHigher,
                    $"当前 Java {java.MajorVersion} 高于整合包声明的 Java {requiredMajor}，可继续启动。如遇兼容问题请切换至声明版本。", java.Path, blocking: false);
            if (!JavaDiagnostics.ArchitectureCompatible(java.Architecture, java.Is64Bit))
                issues.Add(LaunchIssueKinds.JavaArchitectureMismatch,
                    $"Java 架构 {java.Architecture} 与当前系统 {JavaDiagnostics.HostArchitecture} 不匹配：{Show(root, java.Path)}", java.Path);
        }

        // 客户端主 JAR。
        var mainJar = FindClientJar(json, gameDir, env.VersionName);
        if (mainJar == null)
        {
            var declaredPath = Text(json["downloads"]?["client"]?["path"]);
            var expected = string.IsNullOrWhiteSpace(declaredPath)
                ? Path.Combine(gameDir, "SweetPotatoClient.jar")
                : SafeCombine(gameDir, declaredPath) ?? Path.Combine(gameDir, "SweetPotatoClient.jar");
            issues.Add(LaunchIssueKinds.MainJarMissing, "找不到客户端主 JAR：" + Show(root, expected), expected);
        }
        else
        {
            ValidateFile(issues, "main-jar", mainJar, json["downloads"]?["client"], root,
                "客户端主 JAR", "缺少客户端主 JAR", null, ct);
        }

        // libraries：保留旧版 natives 分类器的处理方式（native 条目只用于解压），普通库加入 classpath。
        var classpath = new List<string>();
        var classpathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var natives = new List<(string Path, string Name)>();
        var nativesSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (json["libraries"] is JsonArray libraries)
        {
            foreach (var node in libraries)
            {
                ct.ThrowIfCancellationRequested();
                if (node is not JsonObject library) continue;
                if (!RulesAllow(library["rules"] as JsonArray, features)) continue;
                var name = Text(library["name"]) ?? "";
                if (library["natives"] is JsonObject nativeMap)
                {
                    var classifier = NativeClassifier(nativeMap);
                    if (string.IsNullOrWhiteSpace(classifier)) continue;
                    var classifierNode = library["downloads"]?["classifiers"]?[classifier];
                    var relative = Text(classifierNode?["path"]);
                    if (string.IsNullOrWhiteSpace(relative)) relative = MavenPath(name + ":" + classifier);
                    if (string.IsNullOrWhiteSpace(relative)) continue;
                    var full = Under(librariesDir, relative);
                    if (full == null)
                    {
                        issues.Add(LaunchIssueKinds.NativeMissing,
                            "natives 路径无效：" + relative + "（来自 " + name + "）", null);
                        continue;
                    }
                    if (!nativesSet.Add(full)) continue;
                    natives.Add((full, name));
                    ValidateFile(issues, "native", full, classifierNode, root, "natives 文件",
                        "缺少 natives 文件", name, ct);
                    continue;
                }
                var artifactNode = library["downloads"]?["artifact"];
                var artifactRel = Text(artifactNode?["path"]);
                if (string.IsNullOrWhiteSpace(artifactRel)) artifactRel = MavenPath(name);
                if (string.IsNullOrWhiteSpace(artifactRel)) continue;
                var artifact = Under(librariesDir, artifactRel);
                if (artifact == null)
                {
                    issues.Add(LaunchIssueKinds.LibraryInvalidPath,
                        "classpath 路径无效：" + artifactRel + "（来自 " + name + "）", null);
                    continue;
                }
                if (!classpathSet.Add(artifact)) continue;
                classpath.Add(artifact);
                ValidateFile(issues, "library", artifact, artifactNode, root, "classpath 文件",
                    "缺少 classpath 文件", name, ct);
            }
        }
        if (mainJar != null && classpathSet.Add(mainJar)) classpath.Add(mainJar);

        // 参数与占位符：离线保持原规则；在线账号使用真实档案凭据；第三方额外校验并注入 authlib-injector。
        var mode = LaunchAccountRules.NormalizeMode(identity.Mode);
        var isOffline = mode == LaunchAccountModes.Offline;
        var isMicrosoft = mode == LaunchAccountModes.Microsoft;
        var isThirdParty = mode == LaunchAccountModes.ThirdParty;
        var uuid = isOffline ? OfflineUuid(playerName) : LaunchAccountRules.NormalizeUuid(identity.Uuid);
        var accessToken = isOffline ? "0" : (identity.AccessToken ?? "").Trim();
        var clientToken = isThirdParty ? (identity.ClientToken ?? "").Trim() : "";
        var userType = isOffline ? "legacy" : "msa";
        var serverRoot = isThirdParty ? LaunchAccountRules.NormalizeServer(identity.Server) : "";
        if (!isOffline)
        {
            if (uuid.Length == 0)
                issues.Add(LaunchAuthIssueKinds.AccountUuidInvalid,
                    isMicrosoft
                        ? "Microsoft 档案缺少有效的 UUID（应为 32 位十六进制），请重新登录正版账号。"
                        : "第三方档案缺少有效的 selectedProfile UUID（应为 32 位十六进制），请重新登录验证服务器。", null);
            if (accessToken.Length == 0)
                issues.Add(LaunchAuthIssueKinds.AccountAccessTokenMissing,
                    isMicrosoft
                        ? "Microsoft 档案缺少 accessToken，请重新登录正版账号。"
                        : "第三方档案缺少 accessToken，请重新登录验证服务器。", null);
        }

        var authlibArgs = new List<string>();
        if (isThirdParty)
        {
            if (serverRoot.Length == 0 || !IsHttpUrl(serverRoot))
                issues.Add(LaunchAuthIssueKinds.AccountServerMissing,
                    serverRoot.Length == 0
                        ? "第三方账号缺少验证服务器地址，请重新登录。"
                        : "第三方账号的验证服务器地址无效：" + serverRoot, null);
            var jarOk = false;
            var metadataOk = false;
            if (authlib == null)
            {
                issues.Add(LaunchAuthIssueKinds.AuthlibJarMissing,
                    "第三方账号需要 authlib-injector，但启动前没有准备注入文件（authlib-injector JAR）。", null);
            }
            else
            {
                var jarPath = (authlib.JarPath ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(authlib.JarErrorKind))
                {
                    issues.Add(authlib.JarErrorKind!, authlib.JarErrorMessage ?? "authlib-injector 不可用。",
                        authlib.JarErrorPath);
                }
                else if (jarPath.Length == 0 || !File.Exists(jarPath))
                {
                    issues.Add(LaunchAuthIssueKinds.AuthlibJarMissing,
                        "找不到 authlib-injector JAR：" + (jarPath.Length == 0 ? "（未配置）" : Show(root, jarPath)),
                        jarPath.Length == 0 ? null : jarPath);
                }
                else
                {
                    try
                    {
                        var actualSha = Sha256(jarPath);
                        var expectedSha = (authlib.ExpectedSha256 ?? "").Trim();
                        if (expectedSha.Length > 0)
                        {
                            if (!actualSha.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
                                issues.Add(LaunchAuthIssueKinds.AuthlibJarHashMismatch,
                                    $"authlib-injector JAR SHA-256 不匹配：{Show(root, jarPath)}（期望 {expectedSha}，实际 {actualSha}）",
                                    jarPath);
                            else jarOk = ValidateAuthlibJar(issues, jarPath, root);
                        }
                        else if (!string.IsNullOrWhiteSpace(authlib.ActualSha256) &&
                                 !actualSha.Equals(authlib.ActualSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            issues.Add(LaunchAuthIssueKinds.AuthlibJarHashMismatch,
                                $"authlib-injector JAR 在准备后发生了变化：{Show(root, jarPath)}（准备时 {authlib.ActualSha256}，现在 {actualSha}）",
                                jarPath);
                        }
                        else
                        {
                            jarOk = ValidateAuthlibJar(issues, jarPath, root);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        issues.Add(LaunchAuthIssueKinds.AuthlibJarUnreadable,
                            "无法读取 authlib-injector JAR：" + Show(root, jarPath) + "（" + ex.Message + "）", jarPath);
                    }
                }

                if (!string.IsNullOrWhiteSpace(authlib.MetadataErrorKind))
                {
                    issues.Add(authlib.MetadataErrorKind!, authlib.MetadataErrorMessage ?? "获取 Yggdrasil 预取元数据失败。",
                        null);
                }
                else if (string.IsNullOrWhiteSpace(authlib.PrefetchedBase64))
                {
                    issues.Add(LaunchAuthIssueKinds.AuthlibMetadataMissing,
                        "缺少 Yggdrasil 预取元数据（-Dauthlibinjector.yggdrasil.prefetched），无法为第三方账号注入登录。",
                        null);
                }
                else if (!YggdrasilPrefetch.IsValid(authlib.PrefetchedBase64))
                {
                    issues.Add(LaunchAuthIssueKinds.AuthlibMetadataInvalid,
                        "Yggdrasil 预取元数据无效：应为验证服务器根元数据 JSON 的 base64。", null);
                }
                else if (serverRoot.Length > 0 &&
                         !string.Equals(LaunchAccountRules.NormalizeServer(authlib.Server), serverRoot,
                             StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(LaunchAuthIssueKinds.AuthlibMetadataInvalid,
                        "Yggdrasil 预取元数据对应的验证服务器与账号不一致，请重新登录或刷新玩家名。", null);
                }
                else
                {
                    metadataOk = true;
                }
            }

            if (jarOk && metadataOk && serverRoot.Length > 0)
            {
                authlibArgs.Add($"-javaagent:{(authlib!.JarPath ?? "").Trim()}={serverRoot}");
                authlibArgs.Add("-Dauthlibinjector.side=client");
                authlibArgs.Add("-Dauthlibinjector.yggdrasil.prefetched=" + authlib.PrefetchedBase64.Trim());
            }
        }

        var placeholders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_player_name"] = playerName,
            ["version_name"] = env.VersionName,
            ["game_directory"] = gameDir,
            ["assets_root"] = assetsDir,
            ["assets_index_name"] = assetsIndex,
            ["auth_uuid"] = uuid,
            ["auth_access_token"] = accessToken,
            ["access_token"] = accessToken,
            ["auth_session"] = accessToken,
            ["clientid"] = "",
            ["auth_xuid"] = "",
            ["user_type"] = userType,
            ["client_token"] = clientToken,
            ["clientToken"] = clientToken,
            ["auth_client_token"] = clientToken,
            ["version_type"] = Text(json["type"]) ?? "release",
            ["natives_directory"] = nativesDir,
            ["launcher_name"] = "SweetPotatoClient-Manager",
            ["launcher_version"] = launcherVersion,
            ["classpath"] = string.Join(";", classpath),
            ["classpath_separator"] = ";",
            ["library_directory"] = librariesDir,
            ["resolution_width"] = (options?.OverrideSize == true ? options.Width : 1280).ToString(CultureInfo.InvariantCulture),
            ["resolution_height"] = (options?.OverrideSize == true ? options.Height : 720).ToString(CultureInfo.InvariantCulture),
            ["quickPlayPath"] = "",
            ["quickPlaySingleplayer"] = "",
            ["quickPlayMultiplayer"] = "",
            ["quickPlayRealms"] = "",
        };
        var unresolved = new List<string>();
        var templates = ReadArgumentArray(json["arguments"]?["jvm"] as JsonArray, features);
        if (templates.Count == 0)
        {
            templates.Add("-Djava.library.path=${natives_directory}");
            templates.Add("-cp");
            templates.Add("${classpath}");
        }
        var args = ReplaceArgs(templates, placeholders, unresolved);
        if (authlibArgs.Count > 0) args.InsertRange(0, authlibArgs);
        // 只规范化堆参数，保留允许多次出现的 --add-opens 等模块选项。
        args.RemoveAll(a => a.StartsWith("-Xmx", StringComparison.OrdinalIgnoreCase) ||
                            a.StartsWith("-Xms", StringComparison.OrdinalIgnoreCase));
        memoryMb = Math.Clamp(memoryMb, 512, 65536);
        if (options?.Validate(memoryMb) is { } optionError)
            issues.Add(LaunchIssueKinds.ArgumentUnresolved, optionError, null);
        else if (options != null) args.AddRange(options.ExtraArguments);
        var initialMemory = options is { InitialMemoryMb: > 0 } ? options.InitialMemoryMb : Math.Max(512, memoryMb / 4);
        args.Add($"-Xmx{memoryMb}m");
        args.Add($"-Xms{initialMemory}m");
        var jvmEnd = args.Count;
        args.Add(mainClass);
        var gameTemplates = ReadArgumentArray(json["arguments"]?["game"] as JsonArray, features);
        if (gameTemplates.Count == 0 && Text(json["minecraftArguments"]) is { } legacyArguments)
            gameTemplates = legacyArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        // 快速目标只由本次请求提供，不能继承模板中的目标或留下孤立的值。
        for (var i = gameTemplates.Count - 1; i >= 0; i--)
        {
            var option = gameTemplates[i];
            var key = option.Split('=', 2)[0];
            var replace = key switch
            {
                "--quickPlayMultiplayer" or "--quickPlaySingleplayer" or "--quickPlayRealms" or "--server" or "--port" => true,
                "--width" or "--height" => options?.OverrideSize == true,
                "--fullscreen" => options?.Fullscreen == true,
                _ => false
            };
            if (!replace) continue;
            if (key != "--fullscreen" && !option.Contains('=') && i + 1 < gameTemplates.Count && !gameTemplates[i+1].StartsWith("--"))
                gameTemplates.RemoveAt(i + 1);
            gameTemplates.RemoveAt(i);
        }
        args.AddRange(ReplaceArgs(gameTemplates, placeholders, unresolved));
        for (var i = jvmEnd + 1; i < args.Count; i++)
        {
            if (args[i] is not ("--gameDir" or "--assetsDir" or "--assetIndex" or "--username" or "--version" or "--uuid" or "--accessToken" or "--userType")) continue;
            if (i + 1 == args.Count || string.IsNullOrWhiteSpace(args[i+1]) || args[i+1].StartsWith("--"))
                issues.Add(LaunchIssueKinds.ArgumentUnresolved, $"启动参数 {args[i]} 缺少必需值。", null);
        }
        if (!args.Contains("--gameDir")) { args.Add("--gameDir"); args.Add(gameDir); }
        if (!args.Contains("--username")) { args.Add("--username"); args.Add(playerName); }
        if (!args.Contains("--uuid")) { args.Add("--uuid"); args.Add(uuid); }
        if (!args.Contains("--accessToken")) { args.Add("--accessToken"); args.Add(accessToken); }
        if (!args.Contains("--userType")) { args.Add("--userType"); args.Add(userType); }
        if (isThirdParty && clientToken.Length > 0 && !args.Contains("--clientToken"))
        {
            args.Add("--clientToken");
            args.Add(clientToken);
        }
        if (!args.Contains("--versionType")) { args.Add("--versionType"); args.Add(Text(json["type"]) ?? "release"); }
        if (!args.Contains("--assetsDir")) { args.Add("--assetsDir"); args.Add(assetsDir); }
        if (!args.Contains("--assetIndex")) { args.Add("--assetIndex"); args.Add(assetsIndex); }
        if (options is { OverrideSize: true })
        {
            args.AddRange(["--width", options.Width.ToString(CultureInfo.InvariantCulture),
                "--height", options.Height.ToString(CultureInfo.InvariantCulture)]);
        }
        if (options?.Fullscreen == true) args.Add("--fullscreen");
        if (world != null)
        {
            if (server != null || string.IsNullOrWhiteSpace(world) || world is "." or ".." ||
                world.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !File.Exists(Path.Combine(gameDir, "saves", world, "level.dat")))
                issues.Add(LaunchIssueKinds.ArgumentUnresolved, "请选择本实例中有效的存档，且不能同时指定服务器。", null);
            else { args.Add("--quickPlaySingleplayer"); args.Add(world); }
        }
        else if (server != null)
        {
            args.Add("--quickPlayMultiplayer");
            args.Add(server);
        }
        if (unresolved.Count > 0)
        {
            issues.Add(LaunchIssueKinds.ArgumentUnresolved,
                "启动参数中有未解析的占位符，请检查版本 JSON：" + string.Join("、", unresolved.Distinct()), null);
        }

        // 校验实际参数中的 classpath / module path（而不是只相信 JSON 里的列表）。
        var jvmArgs = args.Take(jvmEnd).ToList();
        var parsedClasspath = ResolveOptionPaths(jvmArgs, ["-cp", "-classpath", "--class-path"], gameDir);
        var modulePath = ResolveOptionPaths(jvmArgs, ["-p", "--module-path", "--upgrade-module-path"], gameDir);
        var effectiveClasspath = parsedClasspath.Count > 0 ? parsedClasspath : classpath;
        foreach (var entry in effectiveClasspath)
        {
            ct.ThrowIfCancellationRequested();
            if (classpathSet.Contains(entry)) continue;
            if (!File.Exists(entry) && !Directory.Exists(entry))
                issues.Add(LaunchIssueKinds.ClasspathMissing, "缺少 classpath 文件：" + Show(root, entry), entry);
        }
        foreach (var entry in modulePath)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(entry) && !Directory.Exists(entry))
                issues.Add(LaunchIssueKinds.ModulePathMissing, "缺少 module path 文件：" + Show(root, entry), entry);
        }
        diagnostics.Classpath = effectiveClasspath.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        diagnostics.ModulePath = modulePath.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        diagnostics.NativeJars = natives.Select(x => x.Path).ToArray();
        diagnostics.MainJar = mainJar ?? "";

        // assets：索引与对象存在性/大小；默认不逐个大文件重算 SHA-1（完整资源通常数百 MB）。
        ValidateAssets(issues, json, root, assetsDir, assetsIndex, verifyAssetHashes, diagnostics, ct);

        // 只有全部预检通过才创建目录/解压 natives，避免失败尝试产生文件副作用。
        if (!issues.Items.Any(x => x.Blocking))
        {
            try
            {
                Directory.CreateDirectory(gameDir);
                Directory.CreateDirectory(nativesDir);
                foreach (var (path, name) in natives)
                {
                    ct.ThrowIfCancellationRequested();
                    try { ExtractNative(path, nativesDir); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
                    {
                        issues.Add(LaunchIssueKinds.NativeExtractFailed,
                            $"解压 natives 失败：{Show(root, path)}（来自 {name}：{ex.Message}）", path);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                issues.Add(LaunchIssueKinds.NativeDirectoryFailed, "无法创建 natives/游戏目录：" + ex.Message, nativesDir);
            }
        }

        var parameters = BuildParameters(jvmArgs, args.Skip(jvmEnd + 1).ToList(), mainClass, memoryMb,
            effectiveClasspath, modulePath);
        diagnostics.Parameters = parameters;
        return Finish(diagnostics, issues, java, mainJar, parameters, args, jvmEnd, env, memoryMb, gameDir, root, ct);
    }

    private static LaunchPlan Finish(LaunchDiagnostics diagnostics, IssueCollector issues, JavaSelection? java,
        string? mainJar, LaunchParameters? parameters, List<string>? args, int? jvmEnd, LaunchEnvironment env,
        int memoryMb, string? gameDir, string? root, CancellationToken ct)
    {
        issues.Finish();
        diagnostics.Issues = issues.Items;
        diagnostics.Java = java ?? diagnostics.Java;
        if (string.IsNullOrEmpty(diagnostics.MainJar) && !string.IsNullOrEmpty(mainJar)) diagnostics.MainJar = mainJar;
        diagnostics.Parameters ??= parameters;
        if (gameDir != null)
        {
            var blocking = issues.Items.Where(x => x.Blocking).ToList();
            diagnostics.PrecheckPassed = blocking.Count == 0;
            if (blocking.Count > 0)
            {
                var first = blocking[0];
                diagnostics.FailureKind = first.Kind;
                diagnostics.FailureDetail = string.Join("\n", blocking.Select(x => x.Message));
                var title = FailureTitle(first.Kind);
                diagnostics.FailureLabel = "启动前检查未通过（未创建 Java 进程）：" + title +
                    (string.IsNullOrWhiteSpace(first.Message) ? "" : " · " + Clip(first.Message, 180)) +
                    (blocking.Count > 1 ? $"（共 {blocking.Count} 项）" : "");
            }
            else
            {
                diagnostics.FailureKind = null;
                diagnostics.FailureDetail = null;
                diagnostics.FailureLabel = null;
            }
        }
        ProcessStartInfo? startInfo = null;
        if (diagnostics.PrecheckPassed && args != null && jvmEnd != null && java != null && File.Exists(java.Path))
        {
            startInfo = new ProcessStartInfo
            {
                FileName = java.Path,
                WorkingDirectory = gameDir ?? env.VersionDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in args) startInfo.ArgumentList.Add(arg);
        }
        return new LaunchPlan
        {
            Diagnostics = diagnostics,
            StartInfo = startInfo,
            JavaPath = java?.Path ?? "",
            GameDirectory = gameDir ?? env.VersionDirectory,
            VersionName = env.VersionName,
            VersionLabel = env.JsonId,
            MemoryMb = memoryMb
        };
    }

    private static string FailureTitle(string kind) => kind switch
    {
        LaunchAuthIssueKinds.AccountUuidInvalid or LaunchAuthIssueKinds.AccountAccessTokenMissing or
            LaunchAuthIssueKinds.AccountServerMissing => "玩家登录凭据无效",
        LaunchAuthIssueKinds.AuthlibConfigInvalid => "authlib-injector 配置无效",
        LaunchAuthIssueKinds.AuthlibJarMissing => "缺少 authlib-injector JAR",
        LaunchAuthIssueKinds.AuthlibJarInvalid => "authlib-injector JAR 无效",
        LaunchAuthIssueKinds.AuthlibJarHashMismatch => "authlib-injector JAR 校验失败",
        LaunchAuthIssueKinds.AuthlibJarUnreadable => "无法读取 authlib-injector JAR",
        LaunchAuthIssueKinds.AuthlibJarDownloadFailed => "authlib-injector 下载失败",
        LaunchAuthIssueKinds.AuthlibMetadataMissing or LaunchAuthIssueKinds.AuthlibMetadataInvalid =>
            "第三方登录元数据缺失或无效",
        _ => LaunchFailureTitles.TitleFor(kind),
    };

    private static LaunchParameters BuildParameters(List<string> jvmArgs, List<string> gameArgs, string mainClass,
        int memoryMb, List<string> classpath, List<string> modulePath)
    {
        var cpDigest = Digest(classpath);
        var mpDigest = Digest(modulePath);
        var cpToken = $"<classpath:{classpath.Count}:{cpDigest[..8]}>";
        var mpToken = $"<modulepath:{modulePath.Count}:{mpDigest[..8]}>";
        return new LaunchParameters
        {
            MainClass = mainClass,
            MemoryMb = memoryMb,
            JvmArgs = SanitizeArgs(jvmArgs, cpToken, mpToken).ToArray(),
            GameArgs = SanitizeArgs(gameArgs, cpToken, mpToken).ToArray(),
            ArgumentsDigest = Digest(jvmArgs.Concat([mainClass]).Concat(gameArgs)),
            ClasspathDigest = cpDigest,
            ClasspathCount = classpath.Count,
            ModulePathDigest = mpDigest,
            ModulePathCount = modulePath.Count,
        };
    }

    private static IEnumerable<string> SanitizeArgs(IEnumerable<string> args, string cpToken, string mpToken)
    {
        var list = args.ToList();
        for (var i = 0; i < list.Count; i++)
        {
            var arg = list[i];
            const string prefetchedPrefix = "-Dauthlibinjector.yggdrasil.prefetched=";
            if (arg.StartsWith(prefetchedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                // 预取元数据可达数 KB（base64 JSON），诊断只保留长度与摘要，避免历史记录膨胀。
                var value = arg[prefetchedPrefix.Length..];
                yield return prefetchedPrefix +
                             $"<prefetched:{value.Length}:{Digest([value])[..8]}>";
                continue;
            }
            if ((arg is "-cp" or "-classpath" or "--class-path") && i + 1 < list.Count)
            {
                yield return arg;
                yield return cpToken;
                i++;
                continue;
            }
            if ((arg is "-p" or "--module-path" or "--upgrade-module-path") && i + 1 < list.Count)
            {
                yield return arg;
                yield return mpToken;
                i++;
                continue;
            }
            if (SecretOptions.Contains(arg) && i + 1 < list.Count)
            {
                yield return arg;
                yield return "***";
                i++;
                continue;
            }
            var equals = arg.IndexOf('=');
            if (equals > 0)
            {
                var key = arg[..equals];
                if ((key.StartsWith("--", StringComparison.Ordinal) && SecretOptions.Contains(key)) ||
                    (key.StartsWith("-D", StringComparison.Ordinal) && SecretKey(key)))
                {
                    yield return key + "=***";
                    continue;
                }
            }
            if (arg.StartsWith("-D", StringComparison.Ordinal) && SecretKey(arg))
            {
                var equalsIndex = arg.IndexOf('=');
                yield return equalsIndex > 0 ? arg[..(equalsIndex + 1)] + "***" : arg + "=***";
                continue;
            }
            yield return arg;
        }
    }

    private static readonly HashSet<string> SecretOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--accessToken", "--session", "--clientToken", "--password", "--token", "--auth", "--secret", "--cookie", "--authorization", "--refreshToken", "--apiKey"
    };

    private static bool SecretKey(string key)
    {
        var name = key.StartsWith("-D", StringComparison.Ordinal) ? key[2..] : key.TrimStart('-');
        var equals = name.IndexOf('=');
        if (equals >= 0) name = name[..equals];
        return name.Contains("token", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("passwd", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("session", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("apiKey", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("api_key", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("authorization", StringComparison.OrdinalIgnoreCase);
    }

    private static string Digest(IEnumerable<string> values)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexStringLower(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join('\n', values))));
    }

    private static List<string> ResolveOptionPaths(List<string> jvmArgs, string[] names, string gameDir)
    {
        var values = new List<string>();
        for (var i = 0; i < jvmArgs.Count; i++)
        {
            var arg = jvmArgs[i];
            foreach (var name in names)
            {
                string? value = null;
                if (arg.Equals(name, StringComparison.Ordinal) && i + 1 < jvmArgs.Count) value = jvmArgs[++i];
                else if (arg.StartsWith(name + "=", StringComparison.Ordinal)) value = arg[(name.Length + 1)..];
                if (value == null) continue;
                foreach (var entry in value.Trim().Trim('"')
                             .Split([Path.PathSeparator, ';'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var text = entry.Trim().Trim('"');
                    if (text.Length == 0) continue;
                    string full;
                    try { full = Path.GetFullPath(Path.IsPathRooted(text) ? text : Path.Combine(gameDir, text)); }
                    catch { full = text; }
                    if (!values.Contains(full, StringComparer.OrdinalIgnoreCase)) values.Add(full);
                }
            }
        }
        return values;
    }

    private static void ValidateAssets(IssueCollector issues, JsonObject json, string root, string assetsDir,
        string assetsIndex, bool verifyAssetHashes, LaunchDiagnostics diagnostics, CancellationToken ct)
    {
        var indexDirectory = Path.Combine(assetsDir, "indexes");
        var indexPath = Under(indexDirectory, assetsIndex + ".json");
        if (indexPath == null)
        {
            issues.Add(LaunchIssueKinds.AssetsIndexInvalid, "资源索引名称无效：" + assetsIndex, null);
            return;
        }
        diagnostics.AssetsIndex = Show(root, indexPath);
        var declared = json["assetIndex"];
        if (!File.Exists(indexPath))
        {
            issues.Add(LaunchIssueKinds.AssetsIndexMissing, "缺少资源索引：" + Show(root, indexPath), indexPath);
            return;
        }
        var actualSize = new FileInfo(indexPath).Length;
        var declaredSize = ToLong(declared?["size"]);
        if (declaredSize is { } expectedSize && expectedSize != actualSize)
            issues.Add(LaunchIssueKinds.AssetsIndexSizeMismatch,
                $"资源索引大小与版本 JSON 声明不同：{Show(root, indexPath)}（声明 {expectedSize}，实际 {actualSize}；可能被本地修改）",
                indexPath, blocking: verifyAssetHashes);
        var declaredSha = Text(declared?["sha1"])?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(declaredSha))
        {
            try
            {
                var actualSha = Sha1(indexPath);
                if (actualSha != declaredSha)
                    issues.Add(LaunchIssueKinds.AssetsIndexHashMismatch,
                        $"资源索引 SHA-1 与版本 JSON 声明不同：{Show(root, indexPath)}（可能被本地修改）",
                        indexPath, blocking: verifyAssetHashes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add(LaunchIssueKinds.AssetsIndexInvalid, "无法读取资源索引：" + Show(root, indexPath) + "（" + ex.Message + "）", indexPath);
                return;
            }
        }
        JsonObject? index;
        try { index = JsonNode.Parse(File.ReadAllText(indexPath)) as JsonObject; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            issues.Add(LaunchIssueKinds.AssetsIndexInvalid, "资源索引无法解析：" + Show(root, indexPath) + "（" + ex.Message + "）", indexPath);
            return;
        }
        if (index?["objects"] is not JsonObject objects)
        {
            issues.Add(LaunchIssueKinds.AssetsIndexInvalid, "资源索引缺少 objects：" + Show(root, indexPath), indexPath);
            return;
        }
        var objectDir = Path.Combine(assetsDir, "objects");
        foreach (var (name, node) in objects)
        {
            ct.ThrowIfCancellationRequested();
            var hash = Text(node?["hash"]) ?? "";
            if (!HexHash.IsMatch(hash))
            {
                issues.Add(LaunchIssueKinds.AssetsIndexInvalid, "资源索引条目无效：" + name + "（" + hash + "）", indexPath);
                continue;
            }
            var path = Under(objectDir, hash[..2] + "/" + hash);
            if (path == null) continue;
            diagnostics.AssetsChecked++;
            if (!File.Exists(path))
            {
                issues.Add(LaunchIssueKinds.AssetMissing, "缺少资源文件：" + Show(root, path) + "（" + name + "）", path);
                continue;
            }
            var declaredObjectSize = ToLong(node?["size"]);
            var actualObjectSize = new FileInfo(path).Length;
            if (declaredObjectSize is { } sizeExpected && sizeExpected != actualObjectSize)
            {
                issues.Add(LaunchIssueKinds.AssetSizeMismatch,
                    $"资源文件大小不匹配：{Show(root, path)}（{name}，索引 {sizeExpected}，实际 {actualObjectSize}）", path);
                continue;
            }
            if (!verifyAssetHashes) continue;
            try
            {
                var actual = Sha1(path);
                if (!actual.Equals(hash, StringComparison.OrdinalIgnoreCase))
                    issues.Add(LaunchIssueKinds.AssetHashMismatch,
                        $"资源文件 SHA-1 不匹配：{Show(root, path)}（{name}）", path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add(LaunchIssueKinds.AssetHashMismatch,
                    "无法读取资源文件：" + Show(root, path) + "（" + ex.Message + "）", path);
            }
        }
    }

    private static void ValidateFile(IssueCollector issues, string kindPrefix, string path, JsonNode? declared,
        string root, string label, string missingText, string? origin, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var display = Show(root, path);
        string? suffix = string.IsNullOrWhiteSpace(origin) ? "" : "（来自 " + origin + "）";
        FileInfo info;
        try { info = new FileInfo(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            issues.Add(kindPrefix + "-unreadable", "无法读取" + label + "：" + display + suffix + "（" + ex.Message + "）", path);
            return;
        }
        if (!info.Exists)
        {
            issues.Add(kindPrefix + "-missing", missingText + "：" + display + suffix, path);
            return;
        }
        var expectedSize = ToLong(declared?["size"]);
        if (expectedSize is { } size && size != info.Length)
        {
            issues.Add(kindPrefix + "-size-mismatch",
                label + "大小不匹配：" + display + suffix + $"（声明 {size} 字节，实际 {info.Length} 字节）", path);
        }
        var expectedSha = Text(declared?["sha1"])?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(expectedSha) || expectedSize is { } declaredSize && declaredSize != info.Length) return;
        try
        {
            var actual = Sha1(path);
            if (!actual.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
                issues.Add(kindPrefix + "-hash-mismatch",
                    label + " SHA-1 不匹配：" + display + suffix + $"（声明 {expectedSha}，实际 {actual}）", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(kindPrefix + "-unreadable", "无法读取" + label + "：" + display + suffix + "（" + ex.Message + "）", path);
        }
    }

    public static Process Start(LaunchPlan plan, Action<string> log, Func<ProcessStartInfo, Process>? starter = null)
    {
        var diagnostics = plan.Diagnostics;
        if (!plan.Success || plan.StartInfo == null || diagnostics.FailureKind != null)
            throw new LaunchPrecheckException(diagnostics);
        log("启动 Java：" + plan.JavaPath);
        log("游戏目录：" + plan.GameDirectory);
        log("版本：" + plan.VersionName + " / " + plan.VersionLabel);
        log("内存：" + plan.MemoryMb + " MB");
        var process = new Process { StartInfo = plan.StartInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) log("[游戏] " + e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) log("[游戏错误] " + e.Data);
        };
        try
        {
            Process started;
            if (starter != null)
            {
                started = starter(plan.StartInfo) ?? throw new InvalidOperationException("无法启动 Java 进程");
                diagnostics.ProcessStarted = true;
                return started;
            }
            if (!process.Start()) throw new InvalidOperationException("无法启动 Java 进程");
            diagnostics.ProcessStarted = true;
            try
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch (InvalidOperationException)
            {
                // 进程已经创建；输出重定向失败不应被误报成“未创建 Java”。
            }
            return process;
        }
        catch (LaunchPrecheckException) { throw; }
        catch (Exception ex)
        {
            diagnostics.ProcessStarted = false;
            var message = "无法启动 Java 进程：" + ex.Message;
            diagnostics.FailureKind = LaunchIssueKinds.ProcessStartFailed;
            diagnostics.FailureLabel = "Java 进程启动失败：" + Clip(message, 180);
            diagnostics.FailureDetail = message;
            diagnostics.Issues.Add(new LaunchIssue
            {
                Kind = LaunchIssueKinds.ProcessStartFailed, Message = message, Path = plan.JavaPath, Blocking = true
            });
            throw new LaunchPrecheckException(diagnostics, diagnostics.FailureLabel, ex);
        }
    }

    private static void ExtractNative(string jarPath, string targetDir)
    {
        using var archive = ZipFile.OpenRead(jarPath);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.Name.Length == 0) continue;
            var extension = Path.GetExtension(entry.Name);
            if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".so", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".dylib", StringComparison.OrdinalIgnoreCase)) continue;
            var target = Path.Combine(targetDir, entry.Name);
            if (File.Exists(target)) continue;
            using var input = entry.Open();
            using var output = File.Create(target);
            input.CopyTo(output);
        }
    }

    private static string? FindClientJar(JsonObject json, string versionDirectory, string versionName)
    {
        var downloadsPath = Text(json["downloads"]?["client"]?["path"]);
        if (!string.IsNullOrWhiteSpace(downloadsPath))
        {
            var candidate = SafeCombine(versionDirectory, downloadsPath);
            if (candidate != null && File.Exists(candidate)) return candidate;
        }
        foreach (var candidate in new[]
                 {
                     Path.Combine(versionDirectory, "SweetPotatoClient.jar"),
                     Path.Combine(versionDirectory, versionName + ".jar"),
                     Path.Combine(versionDirectory, "client.jar"),
                 })
        {
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    private static string? NativeClassifier(JsonObject natives)
    {
        var key = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        var value = Text(natives[key]);
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Replace("${arch}", Environment.Is64BitProcess ? "64" : "32", StringComparison.Ordinal);
    }

    private static string MavenPath(string coordinate)
    {
        var parts = coordinate.Split(':');
        if (parts.Length < 3) return "";
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? "-" + parts[3] : "";
        return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.jar";
    }

    private static List<string> ReadArgumentArray(JsonArray? array, HashSet<string> features)
    {
        var result = new List<string>();
        if (array == null) return result;
        foreach (var node in array)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var text))
            {
                result.Add(text);
            }
            else if (node is JsonArray nested)
            {
                result.AddRange(ReadArgumentArray(nested, features));
            }
            else if (node is JsonObject obj && RulesAllow(obj["rules"] as JsonArray, features))
            {
                var valueNode = obj["value"];
                if (valueNode is JsonValue v && v.TryGetValue<string>(out var s)) result.Add(s);
                else if (valueNode is JsonArray values) result.AddRange(ReadArgumentArray(values, features));
            }
        }
        return result;
    }

    private static List<string> ReplaceArgs(IEnumerable<string> source, Dictionary<string, string> values, List<string> unresolved)
    {
        var result = new List<string>();
        foreach (var item in source)
        {
            var text = item;
            foreach (var (key, value) in values)
                text = text.Replace("${" + key + "}", value, StringComparison.Ordinal);
            if (text.Contains("${", StringComparison.Ordinal))
            {
                foreach (Match match in Placeholder.Matches(text))
                {
                    var option = result.LastOrDefault();
                    var name = option is { Length: < 64 } && option.StartsWith("--") && !option.Contains('=') ? option + " " : "";
                    unresolved.Add(name + match.Value);
                }
                continue;
            }
            result.Add(text);
        }
        return result;
    }

    private static bool RulesAllow(JsonArray? rules, HashSet<string> features)
    {
        if (rules == null) return true;
        var allowed = false;
        foreach (var node in rules)
        {
            if (node is not JsonObject rule) continue;
            var action = Text(rule["action"]) ?? "allow";
            if (!RuleMatches(rule, features)) continue;
            allowed = string.Equals(action, "allow", StringComparison.OrdinalIgnoreCase);
        }
        return allowed;
    }

    private static bool RuleMatches(JsonObject rule, HashSet<string> enabled)
    {
        if (rule["os"] is JsonObject os)
        {
            var name = Text(os["name"]);
            if (!string.IsNullOrWhiteSpace(name) &&
                !string.Equals(name, "windows", StringComparison.OrdinalIgnoreCase)) return false;
            var arch = Text(os["arch"]);
            if (!string.IsNullOrWhiteSpace(arch) && !ArchMatches(arch)) return false;
        }
        if (rule["features"] is JsonObject features)
        {
            foreach (var (name, value) in features)
                if (value is not JsonValue v || !v.TryGetValue<bool>(out var expected) ||
                    enabled.Contains(name) != expected) return false;
        }
        return true;
    }

    private static bool ArchMatches(string arch)
    {
        var host = JavaDiagnostics.HostArchitecture;
        return arch.Trim().ToLowerInvariant() switch
        {
            "x86_64" or "amd64" or "x64" => host == "x64",
            "x86" or "i386" or "i686" => host == "x86",
            "arm64" or "aarch64" => host == "arm64",
            "arm" or "arm32" => host == "arm",
            _ => true
        };
    }

    private static string OfflineUuid(string name)
    {
        using var md5 = MD5.Create();
        var hash = md5.ComputeHash(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool ValidateAuthlibJar(IssueCollector issues, string jarPath, string root)
    {
        string? invalid;
        try
        {
            invalid = AuthlibInjectorInspector.ValidateJarFile(jarPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            issues.Add(LaunchAuthIssueKinds.AuthlibJarUnreadable,
                "无法读取 authlib-injector JAR：" + Show(root, jarPath) + "（" + ex.Message + "）", jarPath);
            return false;
        }
        if (invalid == null) return true;
        issues.Add(LaunchAuthIssueKinds.AuthlibJarInvalid,
            "authlib-injector JAR 无效：" + Show(root, jarPath) + "（" + invalid + "）", jarPath);
        return false;
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string Sha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string Sha1(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA1.HashData(stream));
    }

    private static string? SafeCombine(string baseDirectory, string relative)
    {
        try
        {
            var full = Path.GetFullPath(Path.Combine(baseDirectory, relative.Replace('/', Path.DirectorySeparatorChar)));
            return full;
        }
        catch { return null; }
    }

    private static string? SafeFull(string path)
    {
        try { return Path.GetFullPath(path); } catch { return path; }
    }

    private static string? Under(string baseDirectory, string relative)
    {
        try
        {
            var baseFull = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(Path.Combine(baseFull, relative.Replace('/', Path.DirectorySeparatorChar)));
            return full.StartsWith(baseFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch { return null; }
    }

    public static string Show(string root, string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            if (full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return Path.GetRelativePath(r, full).Replace('\\', '/');
            return full;
        }
        catch { return path; }
    }

    private static string? Text(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        try { return value.TryGetValue<string>(out var text) ? text : null; }
        catch (InvalidOperationException) { return null; }
    }

    private static long? ToLong(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        try
        {
            if (value.TryGetValue<long>(out var number)) return number;
            if (value.TryGetValue<int>(out var small)) return small;
        }
        catch (InvalidOperationException) { }
        catch (FormatException) { }
        return long.TryParse(value.ToJsonString().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : null;
    }

    private static int? ToInt(JsonNode? node)
    {
        var value = ToLong(node);
        return value is >= int.MinValue and <= int.MaxValue ? (int)value.Value : null;
    }

    private static string Clip(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    private sealed class IssueCollector
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
        public List<LaunchIssue> Items { get; } = [];
        public int Dropped { get; private set; }

        public void Add(string kind, string message, string? path = null, bool blocking = true)
        {
            if (_counts.GetValueOrDefault(kind) >= MaxIssuesPerKind)
            {
                Dropped++;
                return;
            }
            _counts[kind] = _counts.GetValueOrDefault(kind) + 1;
            Items.Add(new LaunchIssue { Kind = kind, Message = message, Path = path, Blocking = blocking });
        }

        public void Finish()
        {
            if (Dropped <= 0) return;
            Items.Add(new LaunchIssue
            {
                Kind = LaunchIssueKinds.IssuesTruncated,
                Message = $"另有 {Dropped} 个同类问题未逐项列出",
                Blocking = true
            });
        }
    }
}
