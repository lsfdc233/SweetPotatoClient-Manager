using System.Globalization;

namespace SweetPotatoManager.Services;

public enum GameContentOptionEditor
{
    Toggle,
    Volume,
    Number,
    Choice,
    Text,
}

public sealed record GameContentOptionChoice(string Value, string Label);

public sealed record GameContentOptionDefinition(
    string Key,
    string Label,
    string Description,
    GameContentOptionEditor Editor,
    bool Integer = false,
    double Min = 0,
    double Max = 0,
    IReadOnlyList<GameContentOptionChoice>? Choices = null);

public sealed record GameContentOptionGroup(
    string Title,
    string Glyph,
    IReadOnlyList<GameContentOptionDefinition> Options);

public sealed record GameContentOptionEntry(GameContentOptionDefinition Definition, ConfigField Field);

public sealed record GameContentOptionGroupView(
    GameContentOptionGroup Group,
    IReadOnlyList<GameContentOptionEntry> Entries);

public sealed class GameContentOptionsWorkspace
{
    public ConfigDocument Document { get; init; } = null!;
    public IReadOnlyList<GameContentOptionGroupView> Groups { get; init; } = [];
    public int OtherFieldCount { get; init; }
    public string? Error { get; init; }
    public string FileVersion { get; init; } = "";
    public bool IsReadOnly => Error != null;
}

/// <summary>
/// 游戏设置页的常用字段目录与安全校验。实际写回复用现有 ConfigDocumentLoader：
/// 只替换变化的字段字面量、写前校验哈希、自动备份并进行原子替换。
/// </summary>
public static class GameContentOptions
{
    private static readonly GameContentOptionDefinition[] WindowOptions =
    [
        new("fullscreen", "全屏模式", "游戏自身的全屏偏好。若启动设置请求全屏，启动时还会传入全屏参数。", GameContentOptionEditor.Toggle),
        new("overrideWidth", "全屏宽度", "全屏覆盖分辨率的宽度；0 表示使用显示器当前分辨率。", GameContentOptionEditor.Number, Integer: true, Min: 0, Max: 7680),
        new("overrideHeight", "全屏高度", "全屏覆盖分辨率的高度；0 表示使用显示器当前分辨率。", GameContentOptionEditor.Number, Integer: true, Min: 0, Max: 4320),
        new("graphicsMode", "图像品质", "0 = 流畅，1 = 高品质，2 = 极佳。", GameContentOptionEditor.Choice,
            Choices: [new("0", "流畅"), new("1", "高品质"), new("2", "极佳")]),
        new("renderDistance", "渲染距离", "可见区块半径（2–32），值越大地形越远，也越吃配置。", GameContentOptionEditor.Number, Integer: true, Min: 2, Max: 32),
        new("simulationDistance", "模拟距离", "实体与方块更新的区块半径（5–32）。", GameContentOptionEditor.Number, Integer: true, Min: 5, Max: 32),
        new("maxFps", "最大帧率", "每秒最大帧数上限（10–260）。", GameContentOptionEditor.Number, Integer: true, Min: 10, Max: 260),
        new("enableVsync", "垂直同步", "将帧率与显示器刷新率同步。", GameContentOptionEditor.Toggle),
        new("guiScale", "界面缩放", "0 = 自动，1–4 为逐级增大。", GameContentOptionEditor.Choice,
            Choices: [new("0", "自动"), new("1", "小"), new("2", "普通"), new("3", "大"), new("4", "超大")]),
        new("fov", "视野", "-1.0 至 1.0；0.0 为默认 70°，-1.0 约 30°，1.0 约 110°。", GameContentOptionEditor.Number, Min: -1, Max: 1),
        new("gamma", "亮度", "0.0（最暗）至 1.0（最亮）。", GameContentOptionEditor.Number, Min: 0, Max: 1),
        new("particles", "粒子效果", "0 = 全部，1 = 较少，2 = 最少。", GameContentOptionEditor.Choice,
            Choices: [new("0", "全部"), new("1", "较少"), new("2", "最少")]),
        new("mipmapLevels", "Mipmap 级别", "0 至 4；越高远处纹理越平滑。", GameContentOptionEditor.Number, Integer: true, Min: 0, Max: 4),
        new("entityShadows", "实体阴影", "为实体渲染阴影。", GameContentOptionEditor.Toggle),
        new("entityDistanceScaling", "实体渲染距离", "0.5 至 5.0 倍。", GameContentOptionEditor.Number, Min: 0.5, Max: 5),
        new("ao", "平滑光照", "启用环境光遮蔽（Ambient Occlusion）。", GameContentOptionEditor.Toggle),
        new("bobView", "视角摇晃", "行走时轻微晃动镜头。", GameContentOptionEditor.Toggle),
        new("hideLightningFlashes", "隐藏闪电闪烁", "打雷时不再让天空闪白。", GameContentOptionEditor.Toggle),
        new("hideSplashTexts", "隐藏闪烁标语", "隐藏主菜单的黄色标语。", GameContentOptionEditor.Toggle),
        new("biomeBlendRadius", "生物群系过渡半径", "0 至 7。", GameContentOptionEditor.Number, Integer: true, Min: 0, Max: 7),
        new("pauseOnLostFocus", "失焦时暂停", "窗口失去焦点时自动暂停游戏。", GameContentOptionEditor.Toggle),
        new("rawMouseInput", "原始鼠标输入", "绕过系统鼠标加速。", GameContentOptionEditor.Toggle),
    ];

    private static readonly GameContentOptionDefinition[] AudioOptions =
    [
        Volume("soundCategory_master", "主音量"),
        Volume("soundCategory_music", "音乐"),
        Volume("soundCategory_record", "唱片机 / 音符盒"),
        Volume("soundCategory_weather", "天气"),
        Volume("soundCategory_block", "方块"),
        Volume("soundCategory_hostile", "敌对生物"),
        Volume("soundCategory_neutral", "中立生物"),
        Volume("soundCategory_player", "玩家"),
        Volume("soundCategory_ambient", "环境"),
        Volume("soundCategory_voice", "语音"),
        new("showSubtitles", "显示字幕", "为声音显示字幕。", GameContentOptionEditor.Toggle),
        new("directionalAudio", "定向音频", "使用 HRTF 增强方向感。", GameContentOptionEditor.Toggle),
        new("narrator", "旁白", "0 = 关闭，1 = 仅朗读聊天与系统消息，2 = 全部朗读。", GameContentOptionEditor.Choice,
            Choices: [new("0", "关闭"), new("1", "仅聊天"), new("2", "全部")]),
        new("narratorHotkey", "旁白快捷键", "允许用快捷键切换旁白。", GameContentOptionEditor.Toggle),
    ];

    private static readonly GameContentOptionDefinition[] ControlOptions =
    [
        new("mouseSensitivity", "鼠标灵敏度", "0.0 至 1.0；默认 0.5。", GameContentOptionEditor.Number, Min: 0, Max: 1),
        new("invertYMouse", "反转鼠标 Y 轴", "反转上下视角。", GameContentOptionEditor.Toggle),
        new("discrete_mouse_scroll", "离散滚动", "关闭平滑滚轮滚动。", GameContentOptionEditor.Toggle),
        new("autoJump", "自动跳跃", "遇到一格高的障碍时自动跳跃。", GameContentOptionEditor.Toggle),
        new("toggleSprint", "切换疾跑", "疾跑键改为切换而不是按住。", GameContentOptionEditor.Toggle),
        new("toggleCrouch", "切换潜行", "潜行键改为切换而不是按住。", GameContentOptionEditor.Toggle),
        new("touchscreen", "触摸屏模式", "使用触摸控制方式。", GameContentOptionEditor.Toggle),
        new("skipMultiplayerWarning", "跳过多人游戏警告", "启动时不再显示多人游戏提示。", GameContentOptionEditor.Toggle),
        new("advancedItemTooltips", "高级物品提示", "在物品提示中显示更多信息。", GameContentOptionEditor.Toggle),
        new("reducedDebugInfo", "简化调试信息", "F3 调试界面只显示基础信息。", GameContentOptionEditor.Toggle),
        new("forceUnicodeFont", "强制 Unicode 字体", "使用 Unicode 字体显示文字。", GameContentOptionEditor.Toggle),
        new("highContrast", "高对比度", "提高界面文字与背景的对比度。", GameContentOptionEditor.Toggle),
    ];

    private static readonly GameContentOptionDefinition[] ChatOptions =
    [
        new("lang", "语言", "语言代码，例如 zh_cn、en_us；需与游戏内置或资源包提供的语言一致。", GameContentOptionEditor.Text),
        new("chatVisibility", "聊天可见性", "0 = 显示全部，1 = 仅命令，2 = 隐藏。", GameContentOptionEditor.Choice,
            Choices: [new("0", "显示全部"), new("1", "仅命令"), new("2", "隐藏")]),
        new("chatOpacity", "聊天背景不透明度", "0.0 至 1.0。", GameContentOptionEditor.Number, Min: 0, Max: 1),
        new("chatScale", "聊天文字大小", "0.0 至 1.0。", GameContentOptionEditor.Number, Min: 0, Max: 1),
        new("chatWidth", "聊天宽度", "0.0 至 1.0。", GameContentOptionEditor.Number, Min: 0, Max: 1),
        new("chatHeightFocused", "聊天输入时高度", "0.0 至 1.0。", GameContentOptionEditor.Number, Min: 0, Max: 1),
        new("chatHeightUnfocused", "聊天收起时高度", "0.0 至 1.0。", GameContentOptionEditor.Number, Min: 0, Max: 1),
        new("chatLineSpacing", "聊天行间距", "0.0 至 1.0。", GameContentOptionEditor.Number, Min: 0, Max: 1),
        new("textBackgroundOpacity", "文字背景不透明度", "0.0 至 1.0。", GameContentOptionEditor.Number, Min: 0, Max: 1),
        new("backgroundForChatOnly", "仅聊天显示背景", "只在聊天框显示背景而不是全屏。", GameContentOptionEditor.Toggle),
        new("chatColors", "聊天颜色", "允许聊天消息使用颜色。", GameContentOptionEditor.Toggle),
        new("chatLinks", "聊天链接", "允许点击聊天中的链接。", GameContentOptionEditor.Toggle),
        new("chatLinksPrompt", "链接确认提示", "打开链接前显示确认提示。", GameContentOptionEditor.Toggle),
        new("showAutosaveIndicator", "自动保存指示器", "自动保存时显示提示。", GameContentOptionEditor.Toggle),
        new("onlyShowSecureChat", "仅显示安全聊天", "只显示经过签名验证的聊天消息。", GameContentOptionEditor.Toggle),
        new("allowServerListing", "允许服务器列表显示", "允许其他玩家看到你在服务器列表中。", GameContentOptionEditor.Toggle),
        new("telemetryOptInExtra", "额外遥测", "允许发送额外的游戏遥测数据。", GameContentOptionEditor.Toggle),
        new("menuBackgroundBlurriness", "菜单背景模糊", "0 至 10；主菜单与暂停菜单的背景模糊程度。", GameContentOptionEditor.Number, Integer: true, Min: 0, Max: 10),
        new("darkMojangStudiosBackground", "深色 Mojang 背景", "Mojang 加载界面使用深色背景。", GameContentOptionEditor.Toggle),
        new("hideBundleTutorial", "隐藏收纳袋教程", "不再显示收纳袋教程提示。", GameContentOptionEditor.Toggle),
        new("japaneseGlyphVariants", "日文字形变体", "使用日文字形变体。", GameContentOptionEditor.Toggle),
    ];

    public static IReadOnlyList<GameContentOptionGroup> Catalog { get; } =
    [
        new("窗口与显示", "\uE7F4", WindowOptions),
        new("声音", "\uE767", AudioOptions),
        new("控制与交互", "\uE7C9", ControlOptions),
        new("聊天、语言与界面", "\uE8BD", ChatOptions),
    ];

    private static GameContentOptionDefinition Volume(string key, string label) =>
        new(key, label, "0% 为静音，100% 为最大音量。", GameContentOptionEditor.Volume, Min: 0, Max: 1);

    internal static bool IsVolume(string key) =>
        ByKey.TryGetValue(key, out var definition) && definition.Editor == GameContentOptionEditor.Volume;

    /// <summary>读取 options.txt 并只保留当前文件里存在、可编辑且类型匹配的常用字段。</summary>
    public static GameContentOptionsWorkspace Load(string optionsPath)
    {
        if (string.IsNullOrWhiteSpace(optionsPath) || !File.Exists(optionsPath))
        {
            return new GameContentOptionsWorkspace
            {
                Document = new ConfigDocument(),
                Error = "没有找到 options.txt。请至少启动一次游戏，或先确认实例目录。",
            };
        }

        var full = Path.GetFullPath(optionsPath);
        var info = new FileInfo(full);
        var entry = new ConfigFileEntry
        {
            FullPath = full,
            RelativePath = "options.txt",
            FileName = "options.txt",
            FolderLabel = "Minecraft",
            Format = ConfigFileFormat.Options,
            FormatLabel = "options.txt",
            OwnerName = "Minecraft",
            Size = info.Length,
        };
        var document = ConfigDocumentLoader.Load(entry, new ConfigOwnerInfo(), new ConfigLanguageCatalog());
        return ForDocument(document);
    }

    // 常用视图与全部字段使用相同的字段对象和原始哈希。
    public static GameContentOptionsWorkspace ForDocument(ConfigDocument document)
    {
        if (document.ReadOnlyReason != null)
        {
            return new GameContentOptionsWorkspace
            {
                Document = document,
                Error = "options.txt 当前为只读：" + document.ReadOnlyReason,
            };
        }

        var byKey = new Dictionary<string, ConfigField>(StringComparer.Ordinal);
        foreach (var field in document.Fields)
        {
            if (!field.Editable) continue;
            byKey.TryAdd(field.Key, field);
        }

        var groups = new List<GameContentOptionGroupView>();
        var shown = new HashSet<int>();
        foreach (var group in Catalog)
        {
            var entries = new List<GameContentOptionEntry>();
            foreach (var definition in group.Options)
            {
                if (!byKey.TryGetValue(definition.Key, out var field)) continue;
                if (!Matches(definition, field)) continue;
                entries.Add(new GameContentOptionEntry(definition, field));
                shown.Add(field.Index);
            }
            if (entries.Count > 0) groups.Add(new GameContentOptionGroupView(group, entries));
        }

        var version = document.Fields.FirstOrDefault(f => f.Key == "version")?.Value ?? "";
        return new GameContentOptionsWorkspace
        {
            Document = document,
            Groups = groups,
            OtherFieldCount = Math.Max(0, document.EditableFieldCount - shown.Count),
            FileVersion = version,
        };
    }

    private static readonly Dictionary<string, GameContentOptionDefinition> ByKey =
        Catalog.SelectMany(group => group.Options).ToDictionary(option => option.Key, StringComparer.Ordinal);

    public static GameContentOptionDefinition? Definition(ConfigField field) =>
        ByKey.TryGetValue(field.Key, out var definition) && Matches(definition, field) ? definition : null;

    internal static void Describe(ConfigDocument document)
    {
        if (document.Format != ConfigFileFormat.Options) return;
        foreach (var field in document.Fields)
        {
            if (Definition(field) is not { } definition) continue;
            field.DisplayName = definition.Label;
            field.Description = definition.Description;
        }
    }

    private static bool Matches(GameContentOptionDefinition definition, ConfigField field)
    {
        return definition.Editor switch
        {
            GameContentOptionEditor.Toggle => field.Kind == ConfigValueKind.Boolean,
            GameContentOptionEditor.Choice => field.Kind == ConfigValueKind.Integer && definition.Choices is { Count: > 0 },
            GameContentOptionEditor.Volume => field.Kind == ConfigValueKind.Float,
            GameContentOptionEditor.Number => definition.Integer
                ? field.Kind == ConfigValueKind.Integer
                : field.Kind is ConfigValueKind.Float or ConfigValueKind.Integer,
            GameContentOptionEditor.Text => field.Kind == ConfigValueKind.String,
            _ => false,
        };
    }

    /// <summary>校验并规范化界面输入，返回可直接交给 ConfigDocumentLoader 的文本。</summary>
    public static bool TryNormalize(GameContentOptionDefinition definition, ConfigField field, string? input,
        out string normalized, out string error)
    {
        normalized = "";
        error = "";
        var raw = input ?? "";
        switch (definition.Editor)
        {
            case GameContentOptionEditor.Toggle:
            {
                var value = raw.Trim().ToLowerInvariant();
                if (value is not ("true" or "false"))
                {
                    error = "需要 true 或 false";
                    return false;
                }
                normalized = value;
                return true;
            }
            case GameContentOptionEditor.Volume:
            case GameContentOptionEditor.Number:
            {
                var text = raw.Trim();
                if (definition.Integer)
                {
                    if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
                    {
                        error = $"需要 {FormatRange(definition)} 的整数。";
                        return false;
                    }
                    if (integer < definition.Min || integer > definition.Max)
                    {
                        error = $"超出范围：需要 {FormatRange(definition)}。";
                        return false;
                    }
                    normalized = integer.ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                    double.IsNaN(number) || double.IsInfinity(number))
                {
                    error = $"需要 {FormatRange(definition)} 的数值。";
                    return false;
                }
                if (number < definition.Min || number > definition.Max)
                {
                    error = $"超出范围：需要 {FormatRange(definition)}。";
                    return false;
                }
                normalized = text;
                return true;
            }
            case GameContentOptionEditor.Choice:
            {
                var text = raw.Trim();
                if (definition.Choices == null || !definition.Choices.Any(choice => choice.Value == text))
                {
                    error = "不是可选的取值。";
                    return false;
                }
                normalized = text;
                return true;
            }
            case GameContentOptionEditor.Text:
            {
                if (raw.Contains('\r') || raw.Contains('\n') || raw.Contains('\0'))
                {
                    error = "不能包含换行或空字符。";
                    return false;
                }
                normalized = raw.Trim();
                if (normalized.Length > 200)
                {
                    error = "长度不能超过 200 个字符。";
                    return false;
                }
                return true;
            }
            default:
                error = "不支持的编辑类型。";
                return false;
        }
    }

    private static string FormatRange(GameContentOptionDefinition definition)
    {
        if (definition.Integer)
            return $"{(long)definition.Min}–{(long)definition.Max}";
        return $"{definition.Min.ToString("0.###", CultureInfo.InvariantCulture)}–{definition.Max.ToString("0.###", CultureInfo.InvariantCulture)}";
    }
}
