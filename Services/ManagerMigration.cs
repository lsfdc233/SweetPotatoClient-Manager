using System.Text.Json;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace SweetPotatoManager.Services;

internal static class ManagerMigration
{
    public static void Import(string source, string target)
    {
        var config = Path.Combine(source, "config.yaml");
        if (!File.Exists(config)) throw new IOException("所选目录中没有旧版 Config/config.yaml。");
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException("目标配置目录非空，已保留原有内容。");
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("请选择真实配置目录。");
        var stage = target + ".import-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(stage);
        try
        {
            foreach (var name in new[] { "config.yaml", "account.json", "home.json" })
            {
                var path = Path.Combine(source, name);
                if (!File.Exists(path)) continue;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("无法迁移链接文件 " + name);
                var copy = Path.Combine(stage, name);
                File.Copy(path, copy);
                File.SetAttributes(copy, FileAttributes.Normal);
                if (name == "config.yaml")
                {
                    var value = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
                        .IgnoreUnmatchedProperties().Build().Deserialize<AppConfig>(File.ReadAllText(copy));
                    if (value == null) throw new InvalidDataException("旧配置为空。");
                }
                else
                {
                    using var parsed = JsonDocument.Parse(File.ReadAllBytes(copy));
                    if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("旧配置格式错误：" + name);
                }
            }
            if (Directory.Exists(target)) Directory.Delete(target);
            Directory.Move(stage, target);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }
}
