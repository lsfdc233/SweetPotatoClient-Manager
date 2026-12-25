using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SweetPotatoManager.Services.Diagnostics;
using SweetPotatoManager.Services.Updates;

internal static partial class DiagnosticsTests
{
    private sealed class Instance
    {
        public string Root = "", VersionDir = "", JsonPath = "", MainJar = "", LibJar = "", ModJar = "";
        public string NativeJar = "", AssetObject = "", IndexPath = "", JavaExe = "", ReleasePath = "";
        public LaunchEnvironment Env => new(VersionDir, "SweetPotatoClient", "TestClient", Root, JsonPath);
    }

    public static void Run(string root, Action<bool, string> check)
    {
        Directory.CreateDirectory(root);
        CheckLaunchRegressions(Path.Combine(root, "launch with spaces"), check);
        var instance = CreateInstance(Path.Combine(root, "instance"));
        var env = instance.Env;

        // Java 探测：不运行 java -version，结果与来源/理由写入实例缓存；文件变化后失效。
        var cache = JavaProbeCache.Load(instance.VersionDir);
        var probe = JavaDiagnostics.Probe(instance.JavaExe, cache, out var hit);
        check(probe is { Version: "21.0.1", MajorVersion: 21, Architecture: "x64", Is64Bit: true, Vendor: "Eclipse Temurin" } && !hit,
            "java probe reads version, architecture and vendor without launching java");
        cache.Save(instance.VersionDir);
        var cacheFile = JavaProbeCache.PathFor(instance.VersionDir);
        check(File.Exists(cacheFile) && File.ReadAllText(cacheFile).Contains("Eclipse Temurin") && File.ReadAllText(cacheFile).Contains("\"x64\""),
            "java probe metadata is persisted in the instance cache");
        var cachedProbe = JavaDiagnostics.Probe(instance.JavaExe, JavaProbeCache.Load(instance.VersionDir), out hit);
        check(hit && cachedProbe?.Version == "21.0.1", "unchanged java reuses the cached probe");
        var selection = JavaDiagnostics.Detect(instance.VersionDir, instance.Root, 21, null);
        check(selection is { Version: "21.0.1", Architecture: "x64", Vendor: "Eclipse Temurin", Available: true } &&
            selection.Source.Contains("实例目录") && selection.Reason.Contains("21") && selection.Reason.Contains("满足"),
            "java selection records source and selection reason");
        var savedSelection = JavaProbeCache.Load(instance.VersionDir).LastSelection;
        check(savedSelection != null && savedSelection.Source == selection!.Source &&
            savedSelection.Reason == selection.Reason && savedSelection.Path == instance.JavaExe,
            "java selection reason is cached with path, source and version");
        var release = File.ReadAllText(instance.ReleasePath);
        File.WriteAllText(instance.ReleasePath, release.Replace("21.0.1", "17.0.9"));
        File.SetLastWriteTimeUtc(instance.ReleasePath, DateTime.UtcNow.AddSeconds(5));
        var invalidated = JavaDiagnostics.Probe(instance.JavaExe, JavaProbeCache.Load(instance.VersionDir), out hit);
        check(!hit && invalidated?.MajorVersion == 17, "changed release metadata invalidates the java probe cache");
        File.WriteAllText(instance.ReleasePath, release);
        File.SetLastWriteTimeUtc(instance.ReleasePath, DateTime.UtcNow.AddSeconds(10));
        var missingConfig = JavaDiagnostics.Detect(instance.VersionDir, instance.Root, 21, Path.Combine(instance.Root, "missing-jdk", "bin", "java.exe"));
        check(missingConfig is { Available: false, Source: "启动设置指定" } && missingConfig.Error != null,
            "configured java does not silently fall back to another installation");

        // 完整实例通过预检并生成诊断参数；natives 只在全部通过后解压。
        var plan = LaunchPlanning.Build(env, "Tester", 2048, null, null, "test");
        check(plan.Success && plan.Diagnostics.PrecheckPassed && plan.StartInfo != null &&
            plan.Diagnostics.Java?.Path == instance.JavaExe && plan.Diagnostics.Java.Source.Contains("实例目录"),
            "complete instance passes preflight with a selected java");
        check(plan.Diagnostics.Classpath.Contains(instance.MainJar) &&
            plan.Diagnostics.Classpath.Any(x => x.EndsWith("lib-1.0.jar", StringComparison.OrdinalIgnoreCase)) &&
            plan.Diagnostics.ModulePath.Length == 1 && plan.Diagnostics.ModulePath[0].EndsWith("mod-1.0.jar", StringComparison.OrdinalIgnoreCase),
            "preflight records the checked main jar, classpath and module path");
        check(plan.Diagnostics.AssetsChecked == 1 && plan.Diagnostics.NativeJars.Length == 1 &&
            File.Exists(Path.Combine(instance.VersionDir, "natives", "foo.dll")) &&
            plan.Diagnostics.Issues.All(x => !x.Blocking),
            "preflight checks assets, extracts natives and has no blocking issues");
        check(plan.Diagnostics.Parameters is { } parameters && parameters.JvmArgs.Contains("-Xmx2048m") &&
            parameters.JvmArgs.Contains("-cp") && parameters.GameArgs.Contains("--username"),
            "launch parameters are captured and memory arguments are added");
        var originalJson = File.ReadAllText(instance.JsonPath);
        var credentialJson = System.Text.Json.Nodes.JsonNode.Parse(originalJson)!.AsObject();
        credentialJson["arguments"]!["game"]!.AsArray().Add("--accessToken");
        credentialJson["arguments"]!["game"]!.AsArray().Add("SECRET-TOKEN");
        credentialJson["arguments"]!["jvm"]!.AsArray().Add("-Dfoo.token=SECRET-TOKEN");
        File.WriteAllText(instance.JsonPath, credentialJson.ToJsonString());
        var credentialPlan = LaunchPlanning.Build(env, "Tester", 2048, null, null, "test");
        var storedDiagnostics = JsonSerializer.Serialize(credentialPlan.Diagnostics);
        check(credentialPlan.Success && !storedDiagnostics.Contains("SECRET-TOKEN") &&
            credentialPlan.Diagnostics.Parameters!.GameArgs.Contains("***") &&
            credentialPlan.Diagnostics.Parameters.JvmArgs.Any(x => x.Contains("-Dfoo.token=***")),
            "launch diagnostics redact credentials from stored arguments");
        File.WriteAllText(instance.JsonPath, originalJson);

        // assets 索引哈希默认只提示（本地资源索引可能被修改），深度模式才阻断。
        var tampered = System.Text.Json.Nodes.JsonNode.Parse(originalJson)!.AsObject();
        tampered["assetIndex"]!["sha1"] = new string('0', 40);
        File.WriteAllText(instance.JsonPath, tampered.ToJsonString());
        var warningPlan = LaunchPlanning.Build(env, "Tester", 2048, null, null, "test");
        check(warningPlan.Success && warningPlan.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchIssueKinds.AssetsIndexHashMismatch && !x.Blocking),
            "modified asset index hash is a non-blocking warning by default");
        var deepPlan = LaunchPlanning.Build(env, "Tester", 2048, null, null, "test", default, verifyAssetHashes: true);
        check(!deepPlan.Success && deepPlan.StartInfo == null && deepPlan.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchIssueKinds.AssetsIndexHashMismatch && x.Blocking),
            "deep asset validation makes the hash mismatch blocking");
        File.WriteAllText(instance.JsonPath, originalJson);

        // 缺少 classpath：给出具体文件、失败分类，且 Start 绝不会调用进程创建器。
        var libBytes = File.ReadAllBytes(instance.LibJar);
        File.Delete(instance.LibJar);
        var failed = LaunchPlanning.Build(env, "Tester", 2048, null, null, "test");
        var libraryIssue = failed.Diagnostics.Issues.FirstOrDefault(x => x.Kind == LaunchIssueKinds.LibraryMissing);
        check(!failed.Success && failed.StartInfo == null && libraryIssue != null && libraryIssue.Blocking &&
            libraryIssue.Path == instance.LibJar && libraryIssue.Message.Contains("lib-1.0.jar"),
            "missing classpath file is reported with its exact path");
        check(failed.Diagnostics.FailureKind == LaunchIssueKinds.LibraryMissing &&
            failed.Diagnostics.FailureLabel!.Contains("classpath") && failed.Diagnostics.FailureLabel.Contains("lib-1.0.jar"),
            "preflight failure is classified and named in the summary");
        var starterCalls = 0;
        try
        {
            LaunchPlanning.Start(failed, _ => { }, _ =>
            {
                starterCalls++;
                throw new InvalidOperationException("must not create java after a failed precheck");
            });
            throw new Exception("expected launch precheck failure");
        }
        catch (LaunchPrecheckException) { }
        check(starterCalls == 0, "failed precheck never creates a java process");
        File.WriteAllBytes(instance.LibJar, libBytes);

        // module path、主 JAR、natives、assets、哈希损坏与 Java 不兼容分别给出具体文件。
        var modBytes = File.ReadAllBytes(instance.ModJar);
        File.Delete(instance.ModJar);
        var noModule = LaunchPlanning.Build(env, "Tester", 2048, null, null, "test");
        check(!noModule.Success && noModule.Diagnostics.Issues.Any(x => x.Kind == LaunchIssueKinds.ModulePathMissing &&
                x.Path == instance.ModJar && x.Message.Contains("mod-1.0.jar")),
            "missing module path file is reported with its exact path");
        File.WriteAllBytes(instance.ModJar, modBytes);

        var mainBytes = File.ReadAllBytes(instance.MainJar);
        File.Delete(instance.MainJar);
        var noMain = LaunchPlanning.Build(env, "Tester", 2048, null, null, "test");
        check(!noMain.Success && noMain.Diagnostics.Issues.Any(x => x.Kind == LaunchIssueKinds.MainJarMissing &&
                x.Path == instance.MainJar),
            "missing main jar is reported with its exact path");
        File.WriteAllBytes(instance.MainJar, mainBytes);

        var nativeBytes = File.ReadAllBytes(instance.NativeJar);
        File.Delete(instance.NativeJar);
        var noNative = LaunchPlanning.Build(env, "Tester", 2048, null, null, "test");
        check(!noNative.Success && noNative.Diagnostics.Issues.Any(x => x.Kind == LaunchIssueKinds.NativeMissing &&
                x.Path == instance.NativeJar),
            "missing natives archive is reported with its exact path");
        File.WriteAllBytes(instance.NativeJar, nativeBytes);

        var assetBytes = File.ReadAllBytes(instance.AssetObject);
        File.Delete(instance.AssetObject);
        var noAsset = LaunchPlanning.Build(env, "Tester", 2048, null, null, "test");
        check(!noAsset.Success && noAsset.Diagnostics.Issues.Any(x => x.Kind == LaunchIssueKinds.AssetMissing &&
                x.Path == instance.AssetObject && x.Message.Contains("minecraft/lang/en_us.json")),
            "missing asset object is reported with its exact path");
        File.WriteAllBytes(instance.AssetObject, assetBytes);

        File.WriteAllText(instance.LibJar, "lib-bytes-v2");
        var damaged = LaunchPlanning.Build(env, "Tester", 2048, null, null, "test");
        check(!damaged.Success && damaged.Diagnostics.Issues.Any(x => x.Kind == LaunchIssueKinds.LibraryHashMismatch &&
                x.Path == instance.LibJar && x.Message.Contains("lib-1.0.jar")),
            "same-size corrupted library content is caught by hash validation");
        File.WriteAllBytes(instance.LibJar, libBytes);

        var missingJava = LaunchPlanning.Build(env, "Tester", 2048, Path.Combine(instance.Root, "absent", "bin", "java.exe"), null, "test");
        check(!missingJava.Success && missingJava.Diagnostics.Java is { Available: false } &&
            missingJava.Diagnostics.Issues.Any(x => x.Kind == LaunchIssueKinds.JavaMissing),
            "a missing configured java fails preflight without fallback");

        // ---------------- 启动账号：真实凭据、authlib-injector 与诊断脱敏 ----------------
        static string ArgValue(IEnumerable<string> args, string flag)
        {
            var list = args.ToList();
            var index = list.IndexOf(flag);
            return index >= 0 && index + 1 < list.Count ? list[index + 1] : "";
        }
        static string TestOfflineUuid(string name)
        {
            var hash = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
            hash[6] = (byte)((hash[6] & 0x0f) | 0x30);
            hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        static string TestSha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
        static string CreateJar(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path)) File.Delete(path);
            using (var stream = File.Create(path))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var manifest = zip.CreateEntry("META-INF/MANIFEST.MF");
                using (var writer = new StreamWriter(manifest.Open(), new UTF8Encoding(false)))
                    writer.Write("Manifest-Version: 1.0\r\nPremain-Class: moe.yushi.authlib.injector.AuthlibInjector\r\n\r\n");
                var agent = zip.CreateEntry("moe/yushi/authlib/injector/AuthlibInjector.class");
                using (var output = agent.Open()) output.Write([0xCA, 0xFE, 0xBA, 0xBE]);
            }
            return TestSha256(File.ReadAllBytes(path));
        }

        var offlineArgs = plan.StartInfo!.ArgumentList.ToList();
        check(ArgValue(offlineArgs, "--uuid") == TestOfflineUuid("Tester") &&
              ArgValue(offlineArgs, "--accessToken") == "0" &&
              ArgValue(offlineArgs, "--userType") == "legacy" && !offlineArgs.Contains("--clientToken") &&
              offlineArgs.All(x => !x.StartsWith("-javaagent:", StringComparison.Ordinal)),
            "offline launch keeps legacy uuid, accessToken=0, userType=legacy without authlib injection");

        const string msUuid = "0123456789ABCDEF0123456789ABCDEF";
        const string msToken = "ms-secret-access-token-for-test";
        var microsoftAccount = new LaunchAccount
        {
            Mode = LaunchAccountModes.Microsoft, Name = "Tester", Uuid = msUuid, AccessToken = msToken,
            ClientToken = "unused-client-token"
        };
        var microsoftPlan = LaunchPlanning.Build(env, microsoftAccount, 2048, null, null, "test");
        var microsoftArgs = microsoftPlan.StartInfo?.ArgumentList.ToList() ?? [];
        var microsoftJson = JsonSerializer.Serialize(microsoftPlan.Diagnostics);
        check(microsoftPlan.Success && ArgValue(microsoftArgs, "--uuid") == msUuid.ToLowerInvariant() &&
              ArgValue(microsoftArgs, "--accessToken") == msToken &&
              ArgValue(microsoftArgs, "--userType") == "msa" && !microsoftArgs.Contains("--clientToken") &&
              !microsoftArgs.Any(x => x.StartsWith("-javaagent:", StringComparison.Ordinal)),
            "Microsoft launch injects profile uuid, accessToken and userType=msa without authlib");
        check(microsoftPlan.Diagnostics.Parameters!.GameArgs.Contains("***") &&
              !microsoftJson.Contains(msToken, StringComparison.Ordinal) &&
              microsoftPlan.Diagnostics.Parameters.JvmArgs.All(x => !x.Contains(msToken, StringComparison.Ordinal)),
            "Microsoft accessToken stays only in launch arguments and is redacted from diagnostics");

        var microsoftNoToken = LaunchPlanning.Build(env,
            new LaunchAccount { Mode = LaunchAccountModes.Microsoft, Name = "Tester", Uuid = msUuid }, 2048, null, null, "test");
        check(!microsoftNoToken.Success && microsoftNoToken.StartInfo == null &&
              microsoftNoToken.Diagnostics.Issues.Any(x => x.Kind == LaunchAuthIssueKinds.AccountAccessTokenMissing && x.Blocking) &&
              microsoftNoToken.Diagnostics.FailureLabel!.Contains("登录凭据"),
            "Microsoft account without accessToken is blocked by preflight diagnostics");
        var microsoftBadUuid = LaunchPlanning.Build(env,
            new LaunchAccount { Mode = LaunchAccountModes.Microsoft, Name = "Tester", Uuid = "not-a-uuid", AccessToken = msToken },
            2048, null, null, "test");
        check(!microsoftBadUuid.Success && microsoftBadUuid.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchAuthIssueKinds.AccountUuidInvalid && x.Blocking),
            "Microsoft account with invalid UUID is blocked by preflight diagnostics");

        var authlibDir = Path.Combine(root, "authlib-test");
        var authlibJar = Path.Combine(authlibDir, "authlib-injector.jar");
        var authlibSha = CreateJar(authlibJar);
        const string authlibServer = "https://auth.example.com/api/yggdrasil";
        const string yggdrasilMetadata = "{\"meta\":{\"serverName\":\"TestAuth\",\"implementationName\":\"Mock\"},\"skinDomains\":[\"example.com\"]}";
        var prefetched = YggdrasilPrefetch.Encode(yggdrasilMetadata);
        const string tpUuid = "ABCDEF0123456789ABCDEF0123456789";
        const string tpToken = "tp-secret-access-token-for-test";
        const string tpClientToken = "tp-secret-client-token-for-test";
        var thirdPartyAccount = new LaunchAccount
        {
            Mode = LaunchAccountModes.ThirdParty, Name = "Tester", Uuid = tpUuid, AccessToken = tpToken,
            ClientToken = tpClientToken, Server = authlibServer + "/"
        };
        var authlibAssets = new LaunchAuthlibAssets
        {
            Server = authlibServer, JarPath = authlibJar, ExpectedSha256 = authlibSha, ActualSha256 = authlibSha,
            Version = "test", PrefetchedBase64 = prefetched
        };
        var thirdPartyPlan = LaunchPlanning.Build(env, thirdPartyAccount, 2048, null, null, "test", authlib: authlibAssets);
        var thirdPartyArgs = thirdPartyPlan.StartInfo?.ArgumentList.ToList() ?? [];
        var thirdPartyJvm = thirdPartyPlan.Diagnostics.Parameters?.JvmArgs ?? [];
        var thirdPartyJson = JsonSerializer.Serialize(thirdPartyPlan.Diagnostics);
        check(thirdPartyPlan.Success &&
              thirdPartyArgs.Contains($"-javaagent:{authlibJar}={authlibServer}") &&
              thirdPartyArgs.Contains("-Dauthlibinjector.side=client") &&
              thirdPartyArgs.Contains("-Dauthlibinjector.yggdrasil.prefetched=" + prefetched),
            "third-party launch adds authlib-injector javaagent, side=client and prefetched yggdrasil params");
        check(thirdPartyArgs.IndexOf("-javaagent:" + authlibJar + "=" + authlibServer) <
              thirdPartyArgs.IndexOf("com.example.Main"),
            "authlib-injector javaagent is placed before the main class");
        check(ArgValue(thirdPartyArgs, "--uuid") == tpUuid.ToLowerInvariant() &&
              ArgValue(thirdPartyArgs, "--accessToken") == tpToken &&
              ArgValue(thirdPartyArgs, "--clientToken") == tpClientToken &&
              ArgValue(thirdPartyArgs, "--userType") == "msa",
            "third-party launch uses selectedProfile uuid, accessToken, clientToken and userType=msa");
        check(thirdPartyJvm.Any(x => x.StartsWith("-Dauthlibinjector.yggdrasil.prefetched=<prefetched:", StringComparison.Ordinal)) &&
              !thirdPartyJvm.Contains("-Dauthlibinjector.yggdrasil.prefetched=" + prefetched) &&
              !thirdPartyJson.Contains(tpToken, StringComparison.Ordinal) &&
              !thirdPartyJson.Contains(tpClientToken, StringComparison.Ordinal) &&
              thirdPartyJson.Length < 20000,
            "prefetched data, accessToken and clientToken are redacted/compact in diagnostics");

        var noAuthlib = LaunchPlanning.Build(env, thirdPartyAccount, 2048, null, null, "test");
        check(!noAuthlib.Success && noAuthlib.StartInfo == null &&
              noAuthlib.Diagnostics.Issues.Any(x => x.Kind == LaunchAuthIssueKinds.AuthlibJarMissing && x.Blocking) &&
              noAuthlib.Diagnostics.FailureLabel!.Contains("authlib-injector"),
            "third-party account without authlib-injector is blocked and never fakes a javaagent");
        var missingJarAssets = authlibAssets with { JarPath = Path.Combine(authlibDir, "absent.jar") };
        var missingJar = LaunchPlanning.Build(env, thirdPartyAccount, 2048, null, null, "test", authlib: missingJarAssets);
        check(!missingJar.Success && missingJar.StartInfo == null && missingJar.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchAuthIssueKinds.AuthlibJarMissing && x.Blocking && x.Path == missingJarAssets.JarPath),
            "missing authlib-injector JAR is reported with its exact path");
        var wrongHash = LaunchPlanning.Build(env, thirdPartyAccount, 2048, null, null, "test",
            authlib: authlibAssets with { ExpectedSha256 = new string('0', 64) });
        check(!wrongHash.Success && wrongHash.StartInfo == null && wrongHash.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchAuthIssueKinds.AuthlibJarHashMismatch && x.Blocking),
            "authlib-injector JAR with wrong SHA-256 is blocked before launch");
        var changedJar = LaunchPlanning.Build(env, thirdPartyAccount, 2048, null, null, "test",
            authlib: authlibAssets with { ExpectedSha256 = "", ActualSha256 = new string('1', 64) });
        check(!changedJar.Success && changedJar.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchAuthIssueKinds.AuthlibJarHashMismatch && x.Blocking),
            "authlib-injector JAR changed after preparation is detected");
        var badJarPath = Path.Combine(authlibDir, "not-a-jar.bin");
        File.WriteAllText(badJarPath, "this is not a jar");
        var badJarSha = TestSha256(File.ReadAllBytes(badJarPath));
        var badJar = LaunchPlanning.Build(env, thirdPartyAccount, 2048, null, null, "test",
            authlib: authlibAssets with { JarPath = badJarPath, ExpectedSha256 = badJarSha, ActualSha256 = badJarSha });
        check(!badJar.Success && badJar.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchAuthIssueKinds.AuthlibJarInvalid && x.Blocking),
            "non-JAR authlib-injector file is rejected by structural validation");
        var noMetadata = LaunchPlanning.Build(env, thirdPartyAccount, 2048, null, null, "test",
            authlib: authlibAssets with { PrefetchedBase64 = "" });
        check(!noMetadata.Success && noMetadata.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchAuthIssueKinds.AuthlibMetadataMissing && x.Blocking),
            "third-party launch without Yggdrasil prefetched metadata is blocked");
        var badMetadata = LaunchPlanning.Build(env, thirdPartyAccount, 2048, null, null, "test",
            authlib: authlibAssets with { PrefetchedBase64 = "not-valid-base64!!" });
        check(!badMetadata.Success && badMetadata.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchAuthIssueKinds.AuthlibMetadataInvalid && x.Blocking),
            "invalid Yggdrasil prefetched metadata is rejected");
        var wrongServer = LaunchPlanning.Build(env, thirdPartyAccount, 2048, null, null, "test",
            authlib: authlibAssets with { Server = "https://other.example.com/api/yggdrasil" });
        check(!wrongServer.Success && wrongServer.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchAuthIssueKinds.AuthlibMetadataInvalid && x.Blocking),
            "prefetched metadata from another server is rejected");
        var missingServer = LaunchPlanning.Build(env, thirdPartyAccount with { Server = "" }, 2048, null, null, "test",
            authlib: authlibAssets with { Server = "" });
        check(!missingServer.Success && missingServer.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchAuthIssueKinds.AccountServerMissing && x.Blocking),
            "third-party account without server is blocked by preflight diagnostics");
        var missingTpToken = LaunchPlanning.Build(env, thirdPartyAccount with { AccessToken = "" }, 2048, null, null,
            "test", authlib: authlibAssets);
        check(!missingTpToken.Success && missingTpToken.Diagnostics.Issues.Any(x =>
                x.Kind == LaunchAuthIssueKinds.AccountAccessTokenMissing && x.Blocking),
            "third-party account without accessToken is blocked by preflight diagnostics");

        // 版本 JSON 自带占位符时直接替换为真实凭据，并避免重复追加参数。
        var placeholderJson = System.Text.Json.Nodes.JsonNode.Parse(originalJson)!.AsObject();
        var placeholderGameArgs = placeholderJson["arguments"]!["game"]!.AsArray();
        foreach (var token in new[]
                 {
                     "--accessToken", "${auth_access_token}", "--uuid", "${auth_uuid}", "--userType", "${user_type}",
                     "--session", "${auth_session}", "--clientToken", "${client_token}"
                 })
            placeholderGameArgs.Add(token);
        File.WriteAllText(instance.JsonPath, placeholderJson.ToJsonString());
        var placeholderPlan = LaunchPlanning.Build(env, thirdPartyAccount, 2048, null, null, "test",
            authlib: authlibAssets);
        var placeholderArgs = placeholderPlan.StartInfo?.ArgumentList.ToList() ?? [];
        check(placeholderPlan.Success && placeholderArgs.Count(x => x == "--accessToken") == 1 &&
              ArgValue(placeholderArgs, "--accessToken") == tpToken &&
              ArgValue(placeholderArgs, "--session") == tpToken &&
              ArgValue(placeholderArgs, "--clientToken") == tpClientToken &&
              ArgValue(placeholderArgs, "--uuid") == tpUuid.ToLowerInvariant() &&
              ArgValue(placeholderArgs, "--userType") == "msa",
            "version JSON auth placeholders resolve to real credentials without duplicate arguments");
        File.WriteAllText(instance.JsonPath, originalJson);

        // ---------------- authlib-injector 获取、SHA-256 校验与配置 ----------------
        var provisionRoot = Path.Combine(root, "authlib-provision");
        Directory.CreateDirectory(provisionRoot);
        var jarBytes = File.ReadAllBytes(authlibJar);
        var jarHash = TestSha256(jarBytes);
        using var mock = new TestHttpServer((path, baseUrl) =>
        {
            if (path == "/latest.json")
            {
                var metadata = JsonSerializer.Serialize(new
                {
                    version = "9.9.9",
                    download_url = baseUrl + "/artifact/authlib-injector-9.9.9.jar",
                    checksums = new { sha256 = jarHash },
                });
                return new TestHttpResponse(200, "application/json", Encoding.UTF8.GetBytes(metadata));
            }
            if (path == "/bad-latest.json")
            {
                var metadata = JsonSerializer.Serialize(new
                {
                    version = "9.9.9-bad",
                    download_url = baseUrl + "/artifact/authlib-injector-9.9.9.jar",
                    checksums = new { sha256 = new string('0', 64) },
                });
                return new TestHttpResponse(200, "application/json", Encoding.UTF8.GetBytes(metadata));
            }
            if (path == "/artifact/authlib-injector-9.9.9.jar")
                return new TestHttpResponse(200, "application/java-archive", jarBytes);
            return new TestHttpResponse(404, "text/plain", Encoding.UTF8.GetBytes("not found"));
        });
        var managedJar = Path.Combine(provisionRoot, "managed", "authlib-injector.jar");
        var infoUrl = mock.BaseUrl + "/latest.json";
        var firstProvision = AuthlibInjectorProvisioner.EnsureAsync(
            new AuthlibInjectorOptions { ManagedJarPath = managedJar, ArtifactInfoUrl = infoUrl }).GetAwaiter().GetResult();
        check(firstProvision.Ok && firstProvision.Downloaded && File.Exists(managedJar) && firstProvision.Sha256 == jarHash &&
              firstProvision.Version == "9.9.9" && File.Exists(managedJar + ".meta.json") && mock.Requests >= 2,
            "authlib-injector provisioner downloads from latest.json and verifies SHA-256");
        var requestsAfterInstall = mock.Requests;
        var secondProvision = AuthlibInjectorProvisioner.EnsureAsync(
            new AuthlibInjectorOptions { ManagedJarPath = managedJar, ArtifactInfoUrl = infoUrl }).GetAwaiter().GetResult();
        check(secondProvision.Ok && !secondProvision.Downloaded && secondProvision.Sha256 == jarHash &&
              mock.Requests == requestsAfterInstall,
            "installed authlib-injector JAR is reused after sidecar SHA-256 verification");
        var noAuto = AuthlibInjectorProvisioner.EnsureAsync(new AuthlibInjectorOptions
        {
            ManagedJarPath = Path.Combine(provisionRoot, "missing-auto", "authlib-injector.jar"),
            ArtifactInfoUrl = infoUrl, AutoDownload = false
        }).GetAwaiter().GetResult();
        check(!noAuto.Ok && noAuto.ErrorKind == LaunchAuthIssueKinds.AuthlibJarMissing,
            "autoDownload=false reports missing JAR instead of downloading");
        var badLatest = AuthlibInjectorProvisioner.EnsureAsync(new AuthlibInjectorOptions
        {
            ManagedJarPath = Path.Combine(provisionRoot, "bad-sha", "authlib-injector.jar"),
            ArtifactInfoUrl = mock.BaseUrl + "/bad-latest.json"
        }).GetAwaiter().GetResult();
        check(!badLatest.Ok && badLatest.ErrorKind == LaunchAuthIssueKinds.AuthlibJarHashMismatch &&
              !File.Exists(Path.Combine(provisionRoot, "bad-sha", "authlib-injector.jar")),
            "downloaded authlib-injector with wrong SHA-256 is rejected and not installed");
        var missingInfo = AuthlibInjectorProvisioner.EnsureAsync(new AuthlibInjectorOptions
        {
            ManagedJarPath = Path.Combine(provisionRoot, "no-info", "authlib-injector.jar"),
            ArtifactInfoUrl = mock.BaseUrl + "/missing.json"
        }).GetAwaiter().GetResult();
        check(!missingInfo.Ok && missingInfo.ErrorKind == LaunchAuthIssueKinds.AuthlibJarDownloadFailed,
            "metadata fetch failure is reported as a download failure");
        var explicitJar = AuthlibInjectorProvisioner.EnsureAsync(new AuthlibInjectorOptions
        {
            ManagedJarPath = managedJar, JarPath = authlibJar, Sha256 = jarHash, AutoDownload = false
        }).GetAwaiter().GetResult();
        check(explicitJar.Ok && explicitJar.JarPath == authlibJar && !explicitJar.Downloaded,
            "explicit local authlib-injector JAR is accepted after SHA-256 verification");
        var explicitMissing = AuthlibInjectorProvisioner.EnsureAsync(new AuthlibInjectorOptions
        {
            ManagedJarPath = managedJar, JarPath = Path.Combine(provisionRoot, "absent-explicit.jar"), Sha256 = jarHash
        }).GetAwaiter().GetResult();
        check(!explicitMissing.Ok && explicitMissing.ErrorKind == LaunchAuthIssueKinds.AuthlibJarMissing,
            "missing explicit JAR does not silently fall back to managed download");
        var explicitWrong = AuthlibInjectorProvisioner.EnsureAsync(new AuthlibInjectorOptions
        {
            ManagedJarPath = managedJar, JarPath = authlibJar, Sha256 = new string('2', 64)
        }).GetAwaiter().GetResult();
        check(!explicitWrong.Ok && explicitWrong.ErrorKind == LaunchAuthIssueKinds.AuthlibJarHashMismatch,
            "explicit JAR with wrong configured SHA-256 is rejected");
        File.WriteAllBytes(managedJar, Encoding.UTF8.GetBytes("tampered after install"));
        var tamperedJarResult = AuthlibInjectorProvisioner.EnsureAsync(
            new AuthlibInjectorOptions { ManagedJarPath = managedJar, ArtifactInfoUrl = infoUrl }).GetAwaiter().GetResult();
        check(!tamperedJarResult.Ok && tamperedJarResult.ErrorKind == LaunchAuthIssueKinds.AuthlibJarHashMismatch,
            "tampered managed JAR is detected against the recorded SHA-256");
        var configDir = Path.Combine(provisionRoot, "config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "authlib-injector.json"),
            JsonSerializer.Serialize(new { jarPath = "custom/authlib.jar", sha256 = jarHash, autoDownload = false }));
        var loaded = AuthlibInjectorSettings.Load(configDir);
        check(loaded.JarPath == Path.GetFullPath(Path.Combine(configDir, "custom", "authlib.jar")) &&
              loaded.Sha256 == jarHash && !loaded.AutoDownload && loaded.ConfigError == null,
            "authlib-injector.json supports explicit jarPath/sha256/autoDownload configuration");
        File.WriteAllText(Path.Combine(configDir, "authlib-injector.json"), "{ not json");
        var broken = AuthlibInjectorSettings.Load(configDir);
        check(broken.ConfigError != null && !string.IsNullOrWhiteSpace(broken.ConfigError),
            "invalid authlib-injector.json is reported instead of silently ignored");
        check(YggdrasilPrefetch.IsValid(YggdrasilPrefetch.Encode(yggdrasilMetadata)) &&
              !YggdrasilPrefetch.IsValid("bm90IGpzb24=") && !YggdrasilPrefetch.IsValid("%%%") &&
              !YggdrasilPrefetch.IsValid(Convert.ToBase64String(Encoding.UTF8.GetBytes("{}"))),
            "Yggdrasil prefetch validates base64 JSON objects only");

        // 失败分类、与最近一次成功运行的 Mod/Java/参数对比、旧记录与外部启动。
        var historyRoot = Path.Combine(root, "history");
        Directory.CreateDirectory(historyRoot);
        var store = new UpdateStore(historyRoot);
        var revision = new string('d', 40);
        void Put(string path, string text)
        {
            var file = store.Resolve(path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        void PutGzip(string path, string text)
        {
            var file = store.Resolve(path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var gzip = new GZipStream(File.Create(file), CompressionMode.Compress);
            using var writer = new StreamWriter(gzip);
            writer.Write(text);
        }
        Put("version.txt", revision);
        Put("mods/a.jar", "a-v1");
        Put("mods/b.jar", "b-v1");
        var engine = new UpdateEngine(historyRoot, new Fake(revision));
        var stateA = engine.CaptureLaunchState(default);
        Put("mods/a.jar", "a-v2");
        Put("mods/c.jar", "c-v1");
        var stateB = engine.CaptureLaunchState(default);
        check(stateA != stateB && store.SnapshotForState(stateA)?.IncludesMods == true &&
            store.SnapshotForState("../../escape") == null,
            "mod snapshots can be resolved by state key without path inference");

        static JavaSelection Java(string version, int major, string vendor, string path) => new()
        {
            Path = path, Home = Path.GetDirectoryName(Path.GetDirectoryName(path)) ?? "", Version = version,
            MajorVersion = major, Architecture = "x64", Is64Bit = true, Vendor = vendor,
            Source = "实例目录 jdk", Reason = "test", Available = true
        };
        static LaunchParameters Params(string memory, string digest) => new()
        {
            MainClass = "com.example.Main", MemoryMb = int.Parse(memory[4..^1], CultureInfo.InvariantCulture),
            JvmArgs = ["-cp", "<classpath:2:abcd1234>", "-Djava.library.path=...", memory],
            GameArgs = ["--gameDir", ".", "--accessToken", "***"],
            ArgumentsDigest = digest, ClasspathDigest = "cp", ClasspathCount = 2, ModulePathDigest = "mp", ModulePathCount = 1
        };

        var local = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 16, 12, 0, 0));
        var baseStart = new DateTimeOffset(2026, 12, 16, 12, 0, 5, local);
        var baseEnd = new DateTimeOffset(2026, 12, 16, 12, 1, 36, local);
        var baseDiag = new LaunchDiagnostics
        {
            At = baseStart, PrecheckPassed = true, ProcessStarted = true,
            Java = Java("21.0.1", 21, "Eclipse Temurin", @"C:\Java\jdk-21\bin\java.exe"),
            Parameters = Params("-Xmx2048m", new string('1', 64))
        };
        PutGzip("logs/2026-12-16-1.log.gz",
            "[16Dec2026 12:00:05.000] [main/INFO] ModLauncher running:\n" +
            "[16Dec2026 12:00:35.000] [Render thread/INFO] Startup complete\n" +
            "[16Dec2026 12:01:35.000] [Render thread/INFO] Stopping!");
        new LaunchRecord(baseStart, stateA, baseEnd, 0, baseDiag).Write(historyRoot);
        var first = RunHistory.Scan(store, default, cache: false);
        var successId = baseStart.UtcTicks.ToString(CultureInfo.InvariantCulture);
        var success = first.Runs.Single(x => x.LaunchId == successId);
        check(success.Result == RunResult.Success && success.StateKey == stateA && success.LaunchId != null &&
            success.Sources.Contains("管理器启动记录"),
            "manager launch with start inventory links to its log session");

        var failStart = new DateTimeOffset(2026, 12, 16, 13, 0, 0, local);
        var failDiag = new LaunchDiagnostics
        {
            At = failStart, PrecheckPassed = false, ProcessStarted = false,
            FailureKind = LaunchIssueKinds.LibraryMissing,
            FailureLabel = "启动前检查未通过：classpath 依赖缺失或损坏 · 缺少 classpath 文件：libraries/com/example/lib/1.0/lib-1.0.jar",
            FailureDetail = "缺少 classpath 文件：libraries/com/example/lib/1.0/lib-1.0.jar",
            Issues = [new LaunchIssue { Kind = LaunchIssueKinds.LibraryMissing, Message = "缺少 classpath 文件：libraries/com/example/lib/1.0/lib-1.0.jar", Path = "C:\\mc\\libraries\\lib-1.0.jar", Blocking = true }],
            Java = Java("25.0.5", 25, "Oracle", @"C:\Java\jdk-25\bin\java.exe"),
            Parameters = Params("-Xmx4096m", new string('2', 64))
        };
        new LaunchRecord(failStart, stateB, failStart, null, failDiag).Write(historyRoot);
        var failId = failStart.UtcTicks.ToString(CultureInfo.InvariantCulture);
        var second = RunHistory.Scan(store, default, cache: false);
        var failedRun = second.Runs.Single(x => x.LaunchId == failId);
        check(failedRun.Status == RunStatus.LaunchFailure && failedRun.Failure?.Code == LaunchIssueKinds.LibraryMissing &&
            failedRun.Failure.Details.Any(x => x.Contains("lib-1.0.jar")) && failedRun.StateKey == stateB,
            "precheck failure is a launch failure with classification and its start inventory");
        check(failedRun.Summary.Contains("启动前检查未通过") && failedRun.Summary.Contains("与上次成功运行相比") &&
            failedRun.Evidence.Any(x => x.Contains("未创建 Java 进程")) &&
            !failedRun.Evidence.Any(x => x.Contains("已启动 Java 进程")) && failedRun.Sources.SequenceEqual(["管理器启动记录"]),
            "precheck failure evidence says java was not created and is not merged with nearby logs");
        var comparison = failedRun.Comparison!;
        check(comparison.BaselineStart == baseStart && comparison.ModsKnown && comparison.ModsChanged &&
            comparison.ModChanged.Contains("mods/a.jar") && comparison.ModAdded.Contains("mods/c.jar") &&
            comparison.JavaKnown && comparison.JavaChanged && comparison.JavaDetail.Contains("21.0.1") &&
            comparison.JavaDetail.Contains("25.0.5") && comparison.ArgumentsKnown && comparison.ArgumentsChanged &&
            comparison.ArgumentAdded.Contains("-Xmx4096m") && comparison.ArgumentRemoved.Contains("-Xmx2048m") &&
            failedRun.Summary.Contains("Mod 变化") && failedRun.Summary.Contains("Java 变化") &&
            failedRun.Summary.Contains("启动参数变化"),
            "failure compares Mod, Java and arguments against the last successful run");
        var failRecord = UpdateStore.Load<LaunchRecord>(Path.Combine(historyRoot, ".sweetpotato", "updates", "launches", failId + ".json"));
        check(failRecord.Launch is { PrecheckPassed: false, ProcessStarted: false, FailureKind: "library-missing" } &&
            failRecord.Launch.Java?.Vendor == "Oracle" && failRecord.Launch.Parameters?.JvmArgs.Contains("-Xmx4096m") == true,
            "launch record persists the structured diagnostics");

        // 中间再有失败不会成为“最近一次成功证据运行”的基线。
        var laterStart = new DateTimeOffset(2026, 12, 16, 13, 10, 0, local);
        var laterDiag = new LaunchDiagnostics
        {
            At = laterStart, PrecheckPassed = false, ProcessStarted = false,
            FailureKind = LaunchIssueKinds.JavaMissing, FailureLabel = "启动前检查未通过：缺少或无法识别 Java",
            FailureDetail = "所选 Java 不存在，请重新选择。",
            Issues = [new LaunchIssue { Kind = LaunchIssueKinds.JavaMissing, Message = "所选 Java 不存在，请重新选择。", Blocking = true }]
        };
        new LaunchRecord(laterStart, stateB, laterStart, null, laterDiag).Write(historyRoot);
        var third = RunHistory.Scan(store, default, cache: false);
        var laterRun = third.Runs.Single(x => x.LaunchId == laterStart.UtcTicks.ToString(CultureInfo.InvariantCulture));
        check(laterRun.Comparison?.BaselineStart == baseStart && laterRun.Comparison.JavaKnown == false &&
            laterRun.Summary.Contains("Java 无法比较") && laterRun.Summary.Contains("本次失败缺少"),
            "the baseline stays the last run with success evidence, not an intervening failure");

        // 旧 LaunchRecord 只有 Start/StateKey/End/Code，也必须能读取并关联运行。
        var legacyStart = new DateTimeOffset(2026, 12, 16, 14, 0, 5, local);
        PutGzip("logs/2026-12-16-2.log.gz",
            "[16Dec2026 14:00:05.000] [main/INFO] ModLauncher running:\n" +
            "[16Dec2026 14:00:35.000] [Render thread/INFO] Startup complete\n" +
            "[16Dec2026 14:01:05.000] [Render thread/INFO] Stopping!");
        var launchesFolder = store.Resolve(".sweetpotato/updates/launches", true);
        Directory.CreateDirectory(launchesFolder);
        var legacyId = legacyStart.UtcTicks.ToString(CultureInfo.InvariantCulture);
        var legacyPath = Path.Combine(launchesFolder, legacyId + ".json");
        File.WriteAllText(legacyPath,
            JsonSerializer.Serialize(new { Start = legacyStart, StateKey = stateB, End = (DateTimeOffset?)legacyStart.AddMinutes(1), Code = 0 }));
        var onlyStart = new DateTimeOffset(2026, 12, 16, 14, 30, 0, local);
        var onlyStartPath = Path.Combine(launchesFolder, onlyStart.UtcTicks.ToString(CultureInfo.InvariantCulture) + ".json");
        File.WriteAllText(onlyStartPath, JsonSerializer.Serialize(new { Start = onlyStart }));
        var legacyRecord = UpdateStore.Load<LaunchRecord>(legacyPath);
        var legacyOnlyStart = UpdateStore.Load<LaunchRecord>(onlyStartPath);
        check(legacyRecord.Launch == null && legacyRecord.StateKey == stateB && legacyRecord.End != null &&
            legacyOnlyStart is { Launch: null, StateKey: null, End: null, Code: null },
            "launch records written before diagnostics remain readable");
        var fourth = RunHistory.Scan(store, default, cache: false);
        var legacyRun = fourth.Runs.Single(x => x.LaunchId == legacyId);
        check(fourth.Skipped.Count == 0 && legacyRun.Result == RunResult.Success && legacyRun.StateKey == stateB,
            "legacy launch record still links its log session and inventory");

        // 外部启动只有日志：保留证据不足，不推断快照、不伪造对比。
        PutGzip("logs/2026-12-16-3.log.gz",
            "[16Dec2026 15:00:05.000] [main/INFO] ModLauncher running:\n" +
            "Exception in thread \"main\" java.lang.UnsupportedClassVersionError: test\n");
        var fifth = RunHistory.Scan(store, default, cache: false);
        var external = fifth.Runs.Single(x => x.Sources.Any(s => s.Contains("2026-12-16-3")));
        check(external.StateKey == null && external.LaunchId == null && external.Comparison == null &&
            external.Failure?.Code == "java-version" && !external.Summary.Contains("与上次成功运行相比"),
            "external runs keep no inferred inventory or comparison");
        var timeline = engine.Timeline(default);
        var externalEvent = timeline.Groups.SelectMany(g => g.Events)
            .First(x => x.Run?.Sources.Any(s => s.Contains("2026-12-16-3")) == true);
        check(externalEvent.Target == null && externalEvent.Run?.StateKey == null,
            "external run is not linked to a restore point in the timeline");
        var cached = RunHistory.Scan(store, default);
        var cachedExternal = cached.Runs.Single(x => x.Sources.Any(s => s.Contains("2026-12-16-3")));
        check(cached.Parsed == 0 && cachedExternal.Comparison == null && cachedExternal.StateKey == null &&
            cachedExternal.Failure?.Code == "java-version",
            "cached run index still classifies failures without inventing external associations");
    }

    private sealed record TestHttpResponse(int Status, string ContentType, byte[] Body);

    /// <summary>仅用于 authlib-injector 下载测试的极简回环 HTTP 服务（GET）。</summary>
    private sealed class TestHttpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<string, string, TestHttpResponse> _handler;
        private int _requests;

        public TestHttpServer(Func<string, string, TestHttpResponse> handler)
        {
            _handler = handler;
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = Task.Run(AcceptLoopAsync);
        }

        public string BaseUrl { get; }
        public int Requests => Volatile.Read(ref _requests);

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var requestLine = await reader.ReadLineAsync();
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                    var parts = (requestLine ?? "").Split(' ');
                    var path = parts.Length > 1 ? parts[1] : "/";
                    var query = path.IndexOf('?');
                    if (query >= 0) path = path[..query];
                    Interlocked.Increment(ref _requests);
                    var response = _handler(path, BaseUrl);
                    var head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {response.Status} {(response.Status == 200 ? "OK" : "Not Found")}\r\n" +
                        $"Content-Type: {response.ContentType}\r\nContent-Length: {response.Body.Length}\r\n" +
                        "Connection: close\r\n\r\n");
                    await stream.WriteAsync(head);
                    if (response.Body.Length > 0) await stream.WriteAsync(response.Body);
                    await stream.FlushAsync();
                }
                catch
                {
                    // 测试服务器：连接中断不应影响主流程
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            _cts.Dispose();
        }
    }

    private static Instance CreateInstance(string root)
    {
        var versionDir = Path.Combine(root, "versions", "SweetPotatoClient");
        Directory.CreateDirectory(versionDir);
        var libJar = Path.Combine(root, "libraries", "com", "example", "lib", "1.0", "lib-1.0.jar");
        var modJar = Path.Combine(root, "libraries", "com", "example", "mod", "1.0", "mod-1.0.jar");
        var nativeJar = Path.Combine(root, "libraries", "com", "example", "native", "1.0", "native-1.0-natives-windows.jar");
        var mainJar = Path.Combine(versionDir, "SweetPotatoClient.jar");
        Directory.CreateDirectory(Path.GetDirectoryName(libJar)!);
        Directory.CreateDirectory(Path.GetDirectoryName(modJar)!);
        Directory.CreateDirectory(Path.GetDirectoryName(nativeJar)!);
        var libBytes = Encoding.UTF8.GetBytes("lib-bytes-v1");
        var modBytes = Encoding.UTF8.GetBytes("mod-bytes-v1");
        var mainBytes = Encoding.UTF8.GetBytes("main-bytes-v1");
        File.WriteAllBytes(libJar, libBytes);
        File.WriteAllBytes(modJar, modBytes);
        File.WriteAllBytes(mainJar, mainBytes);
        using (var stream = File.Create(nativeJar))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("foo.dll");
            using var output = entry.Open();
            output.Write(Encoding.UTF8.GetBytes("fake-native"));
        }
        var assetBytes = Encoding.UTF8.GetBytes("asset-bytes");
        var assetHash = Sha1(assetBytes);
        var assetObject = Path.Combine(root, "assets", "objects", assetHash[..2], assetHash);
        Directory.CreateDirectory(Path.GetDirectoryName(assetObject)!);
        File.WriteAllBytes(assetObject, assetBytes);
        var indexJson = JsonSerializer.Serialize(new
        {
            objects = new Dictionary<string, object>
            {
                ["minecraft/lang/en_us.json"] = new { hash = assetHash, size = assetBytes.Length }
            }
        });
        var indexPath = Path.Combine(root, "assets", "indexes", "17.json");
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
        File.WriteAllText(indexPath, indexJson);
        var javaHome = Path.Combine(versionDir, "jdk-21.0.1");
        WriteJdk(javaHome, "21.0.1", "Eclipse Adoptium");
        var jsonPath = Path.Combine(versionDir, "SweetPotatoClient.json");
        var descriptor = new
        {
            id = "TestClient",
            type = "release",
            mainClass = "com.example.Main",
            assets = "17",
            assetIndex = new { id = "17", sha1 = Sha1(File.ReadAllBytes(indexPath)), size = new FileInfo(indexPath).Length },
            javaVersion = new { component = "java-runtime-delta", majorVersion = 21 },
            downloads = new { client = new { sha1 = Sha1(mainBytes), size = mainBytes.Length } },
            libraries = new object[]
            {
                new
                {
                    name = "com.example:lib:1.0",
                    downloads = new { artifact = new { path = "com/example/lib/1.0/lib-1.0.jar", sha1 = Sha1(libBytes), size = libBytes.Length } }
                },
                new
                {
                    name = "com.example:mod:1.0",
                    downloads = new { artifact = new { path = "com/example/mod/1.0/mod-1.0.jar", sha1 = Sha1(modBytes), size = modBytes.Length } }
                },
                new
                {
                    name = "com.example:native:1.0",
                    natives = new Dictionary<string, string> { ["windows"] = "natives-windows" },
                    downloads = new
                    {
                        classifiers = new Dictionary<string, object>
                        {
                            ["natives-windows"] = new
                            {
                                path = "com/example/native/1.0/native-1.0-natives-windows.jar",
                                sha1 = Sha1(File.ReadAllBytes(nativeJar)),
                                size = new FileInfo(nativeJar).Length
                            }
                        }
                    }
                }
            },
            arguments = new
            {
                jvm = new object[]
                {
                    "-Djava.library.path=${natives_directory}", "-cp", "${classpath}", "-p",
                    "${library_directory}/com/example/mod/1.0/mod-1.0.jar"
                },
                game = new object[]
                {
                    "--username", "${auth_player_name}", "--version", "${version_name}", "--gameDir", "${game_directory}",
                    "--assetsDir", "${assets_root}", "--assetIndex", "${assets_index_name}"
                }
            }
        };
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(descriptor));
        return new Instance
        {
            Root = root, VersionDir = versionDir, JsonPath = jsonPath, MainJar = mainJar, LibJar = libJar,
            ModJar = modJar, NativeJar = nativeJar, AssetObject = assetObject, IndexPath = indexPath,
            JavaExe = Path.Combine(javaHome, "bin", "java.exe"), ReleasePath = Path.Combine(javaHome, "release")
        };
    }

    private static void WriteJdk(string home, string version, string vendor)
    {
        var bin = Path.Combine(home, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllBytes(Path.Combine(bin, "java.exe"), FakePe(0x8664));
        File.WriteAllText(Path.Combine(home, "release"),
            $"JAVA_VERSION=\"{version}\"\nIMPLEMENTOR=\"{vendor}\"\nOS_ARCH=\"x86_64\"\n");
    }

    private static byte[] FakePe(ushort machine)
    {
        var bytes = new byte[256];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(bytes, 0x3C);
        bytes[0x80] = (byte)'P';
        bytes[0x81] = (byte)'E';
        BitConverter.GetBytes(machine).CopyTo(bytes, 0x84);
        return bytes;
    }

    private static string Sha1(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));
}
