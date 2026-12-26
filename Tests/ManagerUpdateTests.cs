using System.Security.Cryptography;
using System.Text.Json;
using SweetPotatoManager.Services;

internal static class ManagerUpdateTests
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        var old = Path.Combine(root, "legacy", "Config");
        var target = Path.Combine(root, "便携", "Data", "Config");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "config.yaml"), "clientPath: D:/游戏\nmemoryMb: 6144\n");
        File.WriteAllText(Path.Combine(old, "home.json"), "{}");
        File.WriteAllText(Path.Combine(old, "account.json"), "{");
        File.WriteAllText(Path.Combine(old, "other.txt"), "private");
        bool Reject(Action action)
        {
            try { action(); return false; }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { return true; }
        }
        check(Reject(() => ManagerMigration.Import(old, target)) && !Directory.Exists(target),
            "broken account cancels migration without a partial target");
        File.WriteAllText(Path.Combine(old, "account.json"), "{\"Name\":\"Offline\"}");
        ManagerMigration.Import(old, target);
        check(Directory.GetFiles(target).Length == 3 && Directory.GetFiles(old).Length == 4 &&
            File.ReadAllText(Path.Combine(target, "config.yaml")).Contains("D:/游戏") &&
            File.ReadAllText(Path.Combine(target, "account.json")).Contains("Offline"),
            "migration preserves original instance path, player and home while excluding unrelated files");
        check(Reject(() => ManagerMigration.Import(old, target)), "existing user configuration is never overwritten");

        using var key = RSA.Create(2048);
        string publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var content = "package"u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(content));
        const string tag = "v0.4.1-04027";
        byte[] Feed(string file, string version = "0.4.1", string release = tag) =>
            JsonSerializer.SerializeToUtf8Bytes(new { SpcmTag = release, Assets = new[] {
                new { PackageId = "SPCM", Version = version, Type = "Full", FileName = file,
                    Size = content.Length, SHA256 = hash, SHA1 = new string('a', 40) } } });
        byte[] Sign(byte[] data) => key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var data = Feed("SPCM-0.4.1-win-x64-full.nupkg");
        var sig = Sign(data);
        var valid = ReleaseService.Validate(data, sig, tag, false, [], publicKey);
        check(valid.Latest.Version.ToString() == "0.4.1", "valid signed stable index is accepted");
        check(Reject(() => ReleaseService.Validate(data, sig, tag, false, [], ReleaseService.Key)),
            "self-signed replacement index cannot authorize updates");
        check(Reject(() => ReleaseService.Validate(data, sig, "v0.4.2-04028", false, [], publicKey)),
            "release tag must match the signed index");
        var traversal = Feed("../other.nupkg");
        check(Reject(() => ReleaseService.Validate(traversal, Sign(traversal), tag, false, [], publicKey)),
            "unsafe asset name rejected even in signed metadata");
        const string preview = tag + "-preview.1";
        var beta = Feed("SPCM-0.4.1-preview.1-win-x64-full.nupkg", "0.4.1-preview.1", preview);
        check(Reject(() => ReleaseService.Validate(beta, Sign(beta), preview, false, [], publicKey)) &&
            ReleaseService.Validate(beta, Sign(beta), preview, true, [], publicKey).Latest.Version.IsPrerelease,
            "preview builds require explicit opt-in");
        var path = Path.Combine(root, "package");
        File.WriteAllBytes(path, content);
        await ReleaseService.Verify(path, valid.Latest, default);
        var inventory = new Dictionary<string, string> { ["lib/app/file"] = hash };
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(data)!;
        manifest["SpcmFiles"] = JsonSerializer.SerializeToNode(inventory);
        var signed = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var source = ReleaseService.Validate(signed, Sign(signed), tag, false, [], publicKey);
        var zipPath = path + ".zip";
        using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            using var stream = zip.CreateEntry("lib/app/file").Open();
            stream.Write(content);
        }
        await source.VerifyStaged(zipPath, default);
        using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Update))
            zip.CreateEntry("extra.dll");
        check(Reject(() => source.VerifyStaged(zipPath, default).GetAwaiter().GetResult()),
            "signed file inventory accepts rebuilt package and rejects extra files");
        File.WriteAllText(path, "changed");
        check(Reject(() => ReleaseService.Verify(path, valid.Latest, default).GetAwaiter().GetResult()),
            "same-size corruption rejected before installation");
    }
}
