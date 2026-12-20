using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SweetPotatoManager.Services;

/// <summary>
/// 皮肤/披风相关：拉取第三方 sessionserver 贴图、下载并缓存皮肤与头像、校验并准备上传的皮肤文件、
/// 生成披风正面预览。缓存命名参考 PCL-CE 的 Cache/Skin 思路，但文件放在配置目录的 Cache 下。
/// </summary>
public static class AuthSkinService
{
    public static string CacheDirectory => Path.Combine(ConfigStore.ConfigDirectory, "Cache", "Skins");
    public static string CapeDirectory => Path.Combine(ConfigStore.ConfigDirectory, "Cache", "Capes");

    public static string CacheKey(PlayerAccount account)
    {
        var key = (account.Uuid ?? "").Trim().ToLowerInvariant() + "|" +
                  (account.Mode ?? "").Trim().ToLowerInvariant();
        if (account.Mode == "thirdparty")
        {
            try { key += "|" + ThirdPartyAuthService.NormalizeServer(account.Server).ToLowerInvariant(); }
            catch { key += "|" + (account.Server ?? "").Trim().ToLowerInvariant(); }
        }
        return HashHex(Encoding.UTF8.GetBytes(key));
    }

    public static string? GetCachedSkinPath(PlayerAccount account) => CacheFile(account.SkinFile);

    public static string? GetCachedAvatarPath(PlayerAccount account) => CacheFile(account.AvatarFile);

    public static string? GetCachedCapePath(PlayerAccount account) => CacheFile(account.CapeFile);

    private static string? CacheFile(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        var name = Path.GetFileName(fileName);
        if (string.IsNullOrEmpty(name) || !string.Equals(name, fileName, StringComparison.Ordinal)) return null;
        return ExistingFile(Path.Combine(CacheDirectory, name));
    }

    /// <summary>
    /// 读取第三方验证服务器的 sessionserver 档案并解析 textures（SKIN / CAPE）。
    /// 地址与 PCL-CE 的 GetOnlineSkinAddressAsync 一致：{apiRoot}/sessionserver/session/minecraft/profile/{uuid}。
    /// </summary>
    public static async Task<MinecraftProfileInfo> FetchThirdPartyProfileAsync(string server, string uuid,
        CancellationToken ct = default)
    {
        var root = ThirdPartyAuthService.NormalizeServer(server);
        if (string.IsNullOrWhiteSpace(uuid))
            throw new AuthException("invalid_profile", "当前账户缺少 UUID，无法获取皮肤。");
        var url = $"{root}/sessionserver/session/minecraft/profile/{Uri.EscapeDataString(uuid)}";
        var response = await AuthHttp.GetAsync(url, null, ct).ConfigureAwait(false);
        if (!response.IsSuccess)
            throw new AuthException("skin_unavailable",
                $"验证服务器未提供皮肤档案（{(int)response.StatusCode}），该服务器可能未启用 sessionserver。");

        var profile = new MinecraftProfileInfo();
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            var rootElement = document.RootElement;
            if (rootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("档案不是 JSON 对象。");
            profile.Id = GetString(rootElement, "id") ?? uuid;
            profile.Name = GetString(rootElement, "name") ?? "";
            string? texturesValue = null;
            if (rootElement.TryGetProperty("properties", out var properties) &&
                properties.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in properties.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        string.Equals(GetString(item, "name"), "textures", StringComparison.Ordinal))
                    {
                        texturesValue = GetString(item, "value");
                        break;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(texturesValue)) return profile;

            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(texturesValue!));
            using var textureDocument = JsonDocument.Parse(decoded);
            if (textureDocument.RootElement.ValueKind != JsonValueKind.Object ||
                !textureDocument.RootElement.TryGetProperty("textures", out var textures) ||
                textures.ValueKind != JsonValueKind.Object) return profile;

            if (textures.TryGetProperty("SKIN", out var skin) && skin.ValueKind == JsonValueKind.Object)
            {
                var skinUrl = GetString(skin, "url");
                if (!string.IsNullOrWhiteSpace(skinUrl))
                {
                    string? model = null;
                    if (skin.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
                        model = GetString(metadata, "model");
                    profile.Skins.Add(new MinecraftSkinInfo
                    {
                        Id = "thirdparty-skin",
                        State = "ACTIVE",
                        Url = skinUrl!,
                        Variant = string.Equals(model, "slim", StringComparison.OrdinalIgnoreCase) ? "slim" : "classic",
                    });
                }
            }
            if (textures.TryGetProperty("CAPE", out var cape) && cape.ValueKind == JsonValueKind.Object)
            {
                var capeUrl = GetString(cape, "url");
                if (!string.IsNullOrWhiteSpace(capeUrl))
                {
                    profile.Capes.Add(new MinecraftCapeInfo
                    {
                        Id = "thirdparty-cape",
                        State = "ACTIVE",
                        Url = capeUrl!,
                        Alias = "Cape",
                    });
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            throw new AuthException("invalid_response", "验证服务器返回的皮肤档案无法解析。", ex);
        }
        return profile;
    }

    /// <summary>
    /// 把档案中的皮肤/披风下载到缓存并更新账号的缓存元数据。
    /// 皮肤文件按内容哈希命名，刷新后头像路径即变化，避免旧 BitmapImage 缓存与文件占用。
    /// </summary>
    public static async Task UpdateCacheAsync(PlayerAccount account, MinecraftProfileInfo profile, bool skin, bool cape,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(CacheDirectory);
        var key = CacheKey(account);
        if (skin)
        {
            var active = profile.ActiveSkin;
            if (active is null || string.IsNullOrWhiteSpace(active.Url))
            {
                account.SkinUrl = "";
                account.SkinVariant = "classic";
                account.SkinFile = "";
                account.AvatarFile = "";
            }
            else
            {
                var bytes = await AuthHttp.DownloadBytesAsync(active.Url, 2 * 1024 * 1024, ct).ConfigureAwait(false);
                var hash = HashHex(bytes)[..12];
                var skinFile = $"{key}-{hash}.png";
                var avatarFile = $"{key}-{hash}-head.png";
                var skinPath = Path.Combine(CacheDirectory, skinFile);
                var avatarPath = Path.Combine(CacheDirectory, avatarFile);
                if (ExistingFile(skinPath) is null) WriteAtomic(skinPath, bytes);
                if (ExistingFile(avatarPath) is null) WriteAtomic(avatarPath, BuildHead(bytes));
                account.SkinUrl = active.Url;
                account.SkinVariant = string.Equals(active.Variant, "slim", StringComparison.OrdinalIgnoreCase)
                    ? "slim"
                    : "classic";
                account.SkinFile = skinFile;
                account.AvatarFile = avatarFile;
            }
        }
        if (cape)
        {
            var activeCape = profile.ActiveCape;
            if (activeCape is null || string.IsNullOrWhiteSpace(activeCape.Url))
            {
                account.CapeUrl = "";
                account.CapeFile = "";
            }
            else
            {
                account.CapeUrl = activeCape.Url;
                account.CapeFile = "";
                try
                {
                    var bytes = await AuthHttp.DownloadBytesAsync(activeCape.Url, 1024 * 1024, ct).ConfigureAwait(false);
                    var hash = HashHex(bytes)[..12];
                    var capeFile = $"{key}-{hash}-cape.png";
                    var path = Path.Combine(CacheDirectory, capeFile);
                    if (ExistingFile(path) is null) WriteAtomic(path, bytes);
                    account.CapeFile = capeFile;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppEnvironment.Log("下载披风纹理失败：" + ex.Message);
                }
            }
        }
    }

    /// <summary>
    /// 校验并准备要上传到 Minecraft Services 的皮肤：仅接受 64×32 / 64×64，原始文件不超过 24 KB
    /// （与 PCL-CE 的 ReadSkinAsync 一致）；非 PNG 先转换为 PNG。
    /// </summary>
    public static (byte[] Content, string FileName) PrepareSkinUpload(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new AuthException("file_not_found", "找不到所选的皮肤文件。");
        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(filePath);
        }
        catch (Exception ex)
        {
            throw new AuthException("file_unreadable", "无法读取皮肤文件：" + ex.Message, ex);
        }

        try
        {
            using var stream = new MemoryStream(raw);
            using var image = Image.FromStream(stream);
            if (image.Width != 64 || (image.Height != 32 && image.Height != 64))
                throw new AuthException("invalid_skin_size", "皮肤图片必须为 64×32 或 64×64 像素。");
            if (raw.Length > 24 * 1024)
                throw new AuthException("skin_too_large",
                    $"皮肤文件过大（{raw.Length / 1024d:N2} KB）。Minecraft 仅接受不超过 24 KB 的皮肤图片。");
            var fileName = Path.GetFileName(filePath);
            if (image.RawFormat.Guid == ImageFormat.Png.Guid) return (raw, fileName);
            using var output = new MemoryStream();
            using (var bitmap = new Bitmap(image)) bitmap.Save(output, ImageFormat.Png);
            return (output.ToArray(), Path.ChangeExtension(fileName, ".png"));
        }
        catch (AuthException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new AuthException("invalid_skin", "无法识别皮肤图片，请选择有效的 64×32 或 64×64 图片。", ex);
        }
    }

    /// <summary>下载并生成披风正面预览（12×17 → 60×85），用于“修改披风”列表；失败返回 null。</summary>
    public static async Task<string?> GetCapeFrontAsync(MinecraftCapeInfo cape, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cape.Url)) return null;
        try
        {
            Directory.CreateDirectory(CapeDirectory);
            var hash = HashHex(Encoding.UTF8.GetBytes(cape.Url))[..16];
            var frontPath = Path.Combine(CapeDirectory, $"front-{hash}.png");
            if (ExistingFile(frontPath) is not null) return frontPath;
            var bytes = await AuthHttp.DownloadBytesAsync(cape.Url, 1024 * 1024, ct).ConfigureAwait(false);
            if (ExistingFile(frontPath) is null) WriteAtomic(frontPath, BuildCapeFront(bytes));
            return ExistingFile(frontPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppEnvironment.Log("获取披风预览失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>常见披风别名 → 中文显示名；未知别名原样返回。</summary>
    public static string GetCapeDisplayName(string? alias)
    {
        var value = (alias ?? "").Trim();
        if (value.Length == 0) return "披风";
        return value switch
        {
            "Cape" => "披风",
            "Migrator" => "迁移者披风",
            "Vanilla" or "Vanilla Cape" => "原版披风",
            "Founder's Cape" or "Founder" => "创始人披风",
            "Cherry Blossom" => "樱花披风",
            "15th Anniversary" => "15 周年披风",
            "Purple Heart" => "紫心披风",
            "MCC15Year" => "MCC 15 周年披风",
            "Pan" => "煎饼披风",
            "Twitch" => "Twitch 披风",
            "Follower's Cape" => "关注者披风",
            "Mojang" or "Mojang Cape" => "Mojang 披风",
            "MineCon 2011" or "MineCon 2012" or "MineCon 2013" or "MineCon 2015" or "MineCon 2016" => value,
            _ => value,
        };
    }

    // ---------------- 图像处理 ----------------

    private static byte[] BuildHead(byte[] skinBytes)
    {
        try
        {
            using var stream = new MemoryStream(skinBytes);
            using var source = Image.FromStream(stream);
            if (source.Width < 64 || source.Height < 32)
                throw new AuthException("invalid_skin", "皮肤图片尺寸不足（至少 64×32）。");
            var scale = Math.Max(1, (int)Math.Round(source.Width / 64d));
            var faceSize = Math.Max(1, source.Width / 8);
            using var bitmap = new Bitmap(128, 128, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                graphics.DrawImage(source, new Rectangle(0, 0, 128, 128),
                    new Rectangle(scale * 8, scale * 8, faceSize, faceSize), GraphicsUnit.Pixel);
                var hatX = scale * 40;
                var hatY = scale * 8;
                if (source.Width >= hatX + faceSize && source.Height >= hatY + faceSize)
                    graphics.DrawImage(source, new Rectangle(0, 0, 128, 128),
                        new Rectangle(hatX, hatY, faceSize, faceSize), GraphicsUnit.Pixel);
            }
            using var output = new MemoryStream();
            bitmap.Save(output, ImageFormat.Png);
            return output.ToArray();
        }
        catch (AuthException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new AuthException("invalid_skin", "下载的皮肤图片无法解析。", ex);
        }
    }

    private static byte[] BuildCapeFront(byte[] capeBytes)
    {
        using var stream = new MemoryStream(capeBytes);
        using var source = Image.FromStream(stream);
        if (source.Width < 11 || source.Height < 17)
            throw new InvalidDataException("披风纹理尺寸无效。");
        using var bitmap = new Bitmap(60, 85, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Transparent);
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.DrawImage(source, new Rectangle(5, 0, 50, 85), new Rectangle(1, 0, 10, 17), GraphicsUnit.Pixel);
        }
        using var output = new MemoryStream();
        bitmap.Save(output, ImageFormat.Png);
        return output.ToArray();
    }

    // ---------------- 缓存文件 ----------------

    private static string? ExistingFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0 ? path : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, true);
                    return;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(80);
                }
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static string HashHex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
