using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SweetPotatoManager.Services;
using Windows.System;

namespace SweetPotatoManager.Views;

public sealed partial class GameSettingsPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private ConfigWorkspace? _workspace;
    private ConfigFileEntry? _selected;
    private ConfigDocument? _document;
    private string? _loadedSourceDir;
    private readonly List<ConfigListItem> _searchItems = [];
    private readonly Dictionary<ConfigField, FieldView> _fieldViews = [];
    private readonly List<ConfigDocument> _documents = [];
    private readonly Dictionary<ConfigFileEntry, FrameworkElement> _headers = [];
    private bool _saving;
    private readonly List<GroupView> _groupViews = [];
    private readonly ConcurrentDictionary<string, SearchDocCache> _docCache = new(StringComparer.OrdinalIgnoreCase);
    private FieldView? _highlighted;
    private bool _subscribed;
    private bool _scanning;
    private bool _autoJumpFirst;
    private int _searchVersion;
    private int _loadVersion;
    private int _workspaceVersion;

    private static readonly Brush TransparentBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

    private sealed class GroupView(ConfigDocument document, ConfigGroup group, Expander expander, Action ensureContent)
    {
        public ConfigDocument Document { get; } = document;
        public ConfigGroup Group { get; } = group;
        public Expander Expander { get; } = expander;
        public void EnsureContent() => ensureContent();
    }

    private sealed class FieldView
    {
        public ConfigField Field { get; init; } = null!;
        public Control Control { get; init; } = null!;
        public Border Row { get; init; } = null!;
        public TextBlock Modified { get; init; } = null!;
    }

    private sealed record SearchDocCache(string Stamp, int WorkspaceVersion, ConfigDocument Doc);

    public GameSettingsPage()
    {
        InitializeComponent();
        FieldsScroll.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) => _locating = false), true);
        FieldsScroll.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _locating = false), true);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        OpenSection(_requestedSection);
        if (!_subscribed)
        {
            _context.GameChanged += GameChanged;
            _subscribed = true;
        }
        UpdateEditorEnabled();
        if (SettingsPivot.SelectedIndex == 1 && ConfigTab.IsChecked == true) EnsureWorkspace();
    }

    private string _requestedSection = "launch";

    internal void OpenSection(string section)
    {
        _requestedSection = section;
        if (!IsLoaded) return;
        var install = section == "install" && !_context.SessionActive;
        var type = install ? typeof(InstallPage) : typeof(LaunchPage);
        if (StartFrame.Content?.GetType() != type) StartFrame.Navigate(type);
        StartFrame.BackStack.Clear();
        SettingsPivot.SelectedIndex = section == "config" ? 1 : 0;
        if (section == "config") { ConfigTab.IsChecked = true; EnsureWorkspace(); }
        if (section == "java" && StartFrame.Content is LaunchPage launch) launch.FocusJava();
        if (section == "session" && StartFrame.Content is LaunchPage details) details.FocusSession();
        _requestedSection = "launch";
    }

    internal void OpenEditor(string? query)
    {
        OpenSection("config");
        SearchBox.Text = query ?? "";
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void GameSectionChanged(object sender, RoutedEventArgs e)
    {
        if (ConfigPane == null || OptionsFrame == null) return;
        var config = ReferenceEquals(sender, ConfigTab);
        ConfigPane.Visibility = config ? Visibility.Visible : Visibility.Collapsed;
        OptionsFrame.Visibility = config ? Visibility.Collapsed : Visibility.Visible;
        if (config) EnsureWorkspace();
        else if (OptionsFrame.Content == null) OptionsFrame.Navigate(typeof(GameOptionsPage));
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed)
        {
            _context.GameChanged -= GameChanged;
            _subscribed = false;
        }
        if (StartFrame.Content is LaunchPage) StartFrame.BackStack.Clear();
    }

    private void PivotChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SearchBox is null || ConfigTab is null) return;
        if (SettingsPivot.SelectedIndex == 1 && ConfigTab.IsChecked == true) EnsureWorkspace();
    }

    private void GameChanged()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(UpdateEditorEnabled);
            return;
        }
        UpdateEditorEnabled();
    }

    // ---------- 工作区扫描 ----------

    private async void EnsureWorkspace()
    {
        var version = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
        var sourceDir = version?.Directory ?? "";
        if (_scanning && _scanDir == sourceDir) return;
        if (_workspace != null && string.Equals(_loadedSourceDir, sourceDir, StringComparison.OrdinalIgnoreCase)) return;
        await ScanWorkspaceAsync(version, preferPath: null);
    }

    private string? _scanDir;
    private async Task ScanWorkspaceAsync(MinecraftVersion? version, string? preferPath)
    {
        var versionNo = ++_workspaceVersion;
        _scanDir = version?.Directory ?? "";
        _loadVersion++;
        _scanning = true;
        _searchVersion++;
        _autoJumpFirst = false;
        RescanButton.IsEnabled = false;
        ListSummary.Text = "正在扫描 Mod、语言文件与配置…";
        ToolTipService.SetToolTip(ListSummary, null);
        ConfigWorkspace workspace;
        if (version == null)
        {
            workspace = ConfigWorkspace.Empty("未找到客户端目录或版本 JSON。请先在「启动」页完成客户端设置。");
        }
        else
        {
            try
            {
                workspace = await Task.Run(() => ConfigWorkspace.Scan(version.Directory, version.Root, version.JsonPath));
            }
            catch (Exception ex)
            {
                workspace = ConfigWorkspace.Empty("扫描配置失败：" + ex.Message, version.Directory);
            }
        }
        if (versionNo != _workspaceVersion) return;
        _scanning = false;
        _loadedSourceDir = version?.Directory ?? "";
        ApplyWorkspace(workspace, preferPath);
    }

    private void ApplyWorkspace(ConfigWorkspace workspace, string? preferPath)
    {
        _workspace = workspace;
        BuildDirectory(workspace);
        _docCache.Clear();
        _searchVersion++;
        _searchItems.Clear();
        var wanted = preferPath ?? _selected?.FullPath;
        var restore = !string.IsNullOrWhiteSpace(wanted)
            ? workspace.Files.FirstOrDefault(f => f.FullPath.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            : null;
        restore ??= workspace.Files.FirstOrDefault(x => x.Format == ConfigFileFormat.Options) ?? workspace.Files.FirstOrDefault();
        _selected = restore;
        _document = null;
        _loadVersion++;
        _highlighted = null;
        _fieldViews.Clear();
        _groupViews.Clear();
        _headers.Clear();
        _documents.Clear();
        FieldsHost.Children.Clear();
        ActionNotice.IsOpen = false;
        DocNotice.IsOpen = false;
        RescanButton.IsEnabled = true;
        _scanning = false;

        if (!string.IsNullOrWhiteSpace(SearchBox.Text)) QueueSearch();
        else ShowFileList();

        if (restore != null) _ = OpenEntryAsync(restore, null);
        else ClearEditor();
    }

    private void ClearEditor()
    {
        _loadVersion++;
        _selected = null;
        _document = null;
        _highlighted = null;
        _fieldViews.Clear();
        _groupViews.Clear();
        _headers.Clear();
        _documents.Clear();
        FieldsHost.Children.Clear();
        EditorHost.Visibility = Visibility.Collapsed;
        NoSelectionState.Visibility = Visibility.Visible;
        ActionNotice.IsOpen = false;
        DocNotice.IsOpen = false;
        FilePathText.Text = "";
        DocStatsText.Text = "";
        UpdateEditorEnabled();
    }

    // ---------- 文件列表 ----------

    private static string RelativeTitle(ConfigFileEntry entry)
    {
        var title = entry.RelativePath;
        if (title.StartsWith("config\\", StringComparison.OrdinalIgnoreCase) || title.StartsWith("config/", StringComparison.OrdinalIgnoreCase))
            title = title[7..];
        return title.Replace('\\', '/');
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning) return;
        var previous = _selected?.FullPath;
        var version = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
        await ScanWorkspaceAsync(version, previous);
    }

    // ---------- 打开与呈现文档 ----------

    private async Task OpenEntryAsync(ConfigFileEntry entry, int? jumpFieldIndex)
    {
        var workspace = _workspace;
        if (workspace == null) return;
        _selected = entry;
        _document = null;
        var loadNo = ++_loadVersion;
        _highlighted = null;
        _fieldViews.Clear();
        _groupViews.Clear();
        _headers.Clear();
        _documents.Clear();
        if (string.IsNullOrWhiteSpace(SearchBox.Text)) ShowFileList();
        FieldsHost.Children.Clear();
        DocNotice.IsOpen = false;
        ActionNotice.IsOpen = false;
        ShowEntryHeader(entry);
        FieldsHost.Children.Add(new TextBlock { Text = "正在读取配置…", FontSize = 12, Opacity = 0.7, Margin = new Thickness(2, 8, 0, 0) });
        UpdateEditorEnabled();
        var files = FilesFor(workspace, entry);
        var docs = await Task.Run(() =>
        {
            var results = new List<ConfigDocument>();
            foreach (var file in files)
            {
                if (loadNo != Volatile.Read(ref _loadVersion)) break;
                try { results.Add(workspace.LoadDocument(file)); }
                catch (Exception ex)
                {
                    results.Add(new ConfigDocument { Entry = file, Format = file.Format, ReadOnlyReason = "读取失败：" + ex.Message });
                }
            }
            return results;
        });
        if (loadNo != _loadVersion || !ReferenceEquals(workspace, _workspace)) return;
        _documents.AddRange(docs);
        _document = docs.FirstOrDefault(x => x.Entry == entry);
        if (_document == null) { ClearEditor(); return; }
        FieldsHost.Children.Clear();
        var multi = docs.Count > 1;
        if (multi)
        {
            FileTitleText.Text = entry.OwnerName;
            FormatBadgeText.Text = $"{docs.Count} 个文件";
            FilePathText.Text = "修改按各自来源文件独立校验、备份和保存。";
            DocStatsText.Text = $"共 {docs.Sum(d => d.Fields.Count)} 个字段";
        }
        foreach (var doc in docs) BuildDocumentView(doc, multi);
        UpdateEditorEnabled();
        if (string.IsNullOrWhiteSpace(SearchBox.Text)) ShowFileList();
        FieldsHost.UpdateLayout();
        FieldsScroll.ChangeView(null, 0, null, true);
        if (jumpFieldIndex.HasValue) FocusField(_document, jumpFieldIndex.Value);
        else if (multi && entry != docs[0].Entry) ScrollTo(_headers[entry]);
    }

    private void ShowEntryHeader(ConfigFileEntry entry)
    {
        _highlighted = null;
        NoSelectionState.Visibility = Visibility.Collapsed;
        EditorHost.Visibility = Visibility.Visible;
        FileTitleText.Text = entry.FileName;
        OwnerBadgeText.Text = entry.IsModOwner ? "MOD" : "MINECRAFT";
        FormatBadgeText.Text = entry.FormatLabel;
        var owner = _workspace?.OwnerFor(entry.OwnerId);
        OwnerCaptionText.Text = owner?.Caption ?? entry.OwnerName;
        FilePathText.Text = entry.FullPath;
        DocStatsText.Text = "";
    }

    private void BuildDocumentView(ConfigDocument doc, bool multi)
    {
        if (multi)
        {
            var label = new TextBlock { Text = RelativeTitle(doc.Entry), FontSize = 16,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4) };
            ToolTipService.SetToolTip(label, doc.Entry.FullPath);
            _headers[doc.Entry] = label;
            FieldsHost.Children.Add(label);
        }
        var noticeParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(doc.ReadOnlyReason)) noticeParts.Add(doc.ReadOnlyReason!);
        if (doc.Warnings.Count > 0)
            noticeParts.Add(string.Join(" ", doc.Warnings.Take(2)) + (doc.Warnings.Count > 2 ? $" 等 {doc.Warnings.Count} 条提示" : ""));
        if (multi && noticeParts.Count > 0)
            FieldsHost.Children.Add(new TextBlock { Text = string.Join(" ", noticeParts), TextWrapping = TextWrapping.Wrap, Opacity = 0.8 });
        else if (noticeParts.Count > 0)
        {
            DocNotice.Severity = InfoBarSeverity.Warning;
            DocNotice.Title = string.IsNullOrWhiteSpace(doc.ReadOnlyReason) ? "解析提示" : "只读预览";
            DocNotice.Message = string.Join(" ", noticeParts);
            DocNotice.IsOpen = true;
        }
        else
        {
            DocNotice.IsOpen = false;
        }

        if (!multi) DocStatsText.Text = BuildDocStats(doc);

        if (doc.NeedsRawPreview)
        {
            if (string.IsNullOrEmpty(doc.Text))
            {
                FieldsHost.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(doc.ReadOnlyReason) ? "没有可显示的文本内容。" : doc.ReadOnlyReason,
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.75,
                    FontSize = 13,
                    Margin = new Thickness(2, 8, 0, 0),
                });
            }
            else
            {
                const int maxPreviewChars = 120_000;
                var truncated = doc.Text.Length > maxPreviewChars;
                var shown = truncated ? doc.Text[..maxPreviewChars] + "\n\n…（内容过长，仅显示前 120000 个字符）" : doc.Text;
                var box = new TextBox
                {
                    Text = shown,
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.NoWrap,
                    FontFamily = new FontFamily("Cascadia Mono"),
                    FontSize = 12,
                    MinHeight = 320,
                    MaxHeight = 900,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    IsSpellCheckEnabled = false,
                };
                ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
                ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
                FieldsHost.Children.Add(box);
            }
            UpdateEditorEnabled();
            return;
        }

        var expandAll = _documents.Sum(x => x.Fields.Count) <= 260;
        foreach (var group in doc.Groups)
        {
            var groupRef = group;
            var expander = new Expander
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = false,
                Padding = new Thickness(0),
            };
            var header = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 4, 0, 4) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var titleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new TextBlock
            {
                Text = group.Title,
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (group.HasTranslatedTitle)
            {
                titleStack.Children.Add(new TextBlock
                {
                    Text = group.Path,
                    FontSize = 11,
                    Foreground = ThemeBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            header.Children.Add(titleStack);
            var count = new TextBlock
            {
                Text = $"{group.Fields.Count} 项",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128)),
            };
            Grid.SetColumn(count, 1);
            header.Children.Add(count);
            expander.Header = header;

            var content = new StackPanel { Spacing = 6, Padding = new Thickness(2, 4, 2, 10) };
            var built = false;
            void EnsureContent()
            {
                if (built) return;
                built = true;
                var lockedNow = _context.StartingGame || _context.IsGameRunning;
                foreach (var field in groupRef.Fields) content.Children.Add(BuildFieldRow(field, lockedNow));
                UpdateEditorEnabled();
            }
            expander.Expanding += (_, _) => EnsureContent();
            expander.Content = content;
            if (expandAll)
            {
                EnsureContent();
                expander.IsExpanded = true;
            }
            FieldsHost.Children.Add(expander);
            _groupViews.Add(new GroupView(doc, group, expander, EnsureContent));
        }

        UpdateEditorEnabled();
    }

    private static string BuildDocStats(ConfigDocument doc)
    {
        var parts = new List<string>
        {
            ConfigFormatting.FormatSize(doc.Entry.Size),
            $"{doc.Fields.Count} 个字段",
            $"{doc.Groups.Count} 个分组",
        };
        if (doc.EditableFieldCount > 0) parts.Add($"{doc.EditableFieldCount} 个可编辑");
        if (doc.TranslatedFieldCount > 0) parts.Add($"语言文件中文名 {doc.TranslatedFieldCount} 项");
        if (doc.Warnings.Count > 0) parts.Add($"{doc.Warnings.Count} 条解析提示");
        return string.Join(" · ", parts);
    }

    // ---------- 字段控件 ----------

    private Border BuildFieldRow(ConfigField field, bool locked)
    {
        var secondary = ThemeBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128));
        var tertiary = ThemeBrush("TextFillColorTertiaryBrush", Windows.UI.Color.FromArgb(150, 128, 128, 128));
        var accent = ThemeBrush("AccentTextFillColorPrimaryBrush", Windows.UI.Color.FromArgb(255, 0, 120, 212));

        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6),
            BorderThickness = new Thickness(1),
            BorderBrush = TransparentBrush,
            Background = TransparentBrush,
        };
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(292) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var title = new TextBlock { Text = field.Title, FontSize = 13, TextWrapping = TextWrapping.Wrap };
        if (!string.IsNullOrWhiteSpace(field.DisplayName)) title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        titleRow.Children.Add(title);
        var modified = new TextBlock
        {
            Text = "已修改",
            FontSize = 10,
            Foreground = accent,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleRow.Children.Add(modified);
        labels.Children.Add(titleRow);
        if (!string.IsNullOrWhiteSpace(field.DisplayName) || field.FullPath != field.Key)
            labels.Children.Add(new TextBlock { Text = field.FullPath, FontSize = 11, Foreground = secondary, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(field.Description))
        {
            var description = new TextBlock
            {
                Text = field.Description,
                FontSize = 11,
                Foreground = secondary,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            labels.Children.Add(description);
            ToolTipService.SetToolTip(description, field.Description);
        }
        if (field.IsReadOnly)
            labels.Children.Add(new TextBlock { Text = "只读 · " + (field.ReadOnlyReason ?? "复杂值"), FontSize = 10, Foreground = tertiary });
        var labelTip = field.Title + "\n" + field.FullPath + (string.IsNullOrWhiteSpace(field.Description) ? "" : "\n" + field.Description);
        ToolTipService.SetToolTip(labels, labelTip);
        grid.Children.Add(labels);

        Control control;
        ToggleSwitch? toggle = null;
        NumberBox? number = null;
        TextBox? textBox = null;

        if (!field.Editable)
        {
            var previewRaw = field.RawLiteral.Length > 0 ? field.RawLiteral : field.Value;
            var preview = field.Kind == ConfigValueKind.Null ? "null" : SingleLinePreview(previewRaw, 240);
            textBox = new TextBox
            {
                Text = preview,
                IsReadOnly = true,
                IsTabStop = false,
                FontFamily = new FontFamily("Cascadia Mono"),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                TextWrapping = TextWrapping.NoWrap,
                IsSpellCheckEnabled = false,
                IsEnabled = !locked,
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(textBox, ScrollBarVisibility.Auto);
            control = textBox;
            ToolTipService.SetToolTip(textBox, ConfigFormatting.Truncate(previewRaw, 1200));
        }
        else if (field.Kind == ConfigValueKind.Boolean)
        {
            toggle = new ToggleSwitch
            {
                IsOn = field.Value == "true",
                OnContent = "开",
                OffContent = "关",
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Left,
                IsEnabled = !locked,
            };
            control = toggle;
        }
        else if (field.Kind == ConfigValueKind.Integer)
        {
            if (long.TryParse(field.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer) &&
                integer >= -9007199254740991L && integer <= 9007199254740991L)
            {
                number = new NumberBox
                {
                    Value = integer,
                    SmallChange = 1,
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    IsWrapEnabled = false,
                    IsEnabled = !locked,
                };
                control = number;
            }
            else
            {
                textBox = new TextBox
                {
                    Text = field.Value,
                    FontFamily = new FontFamily("Cascadia Mono"),
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    IsSpellCheckEnabled = false,
                    IsEnabled = !locked,
                };
                ScrollViewer.SetHorizontalScrollBarVisibility(textBox, ScrollBarVisibility.Auto);
                ToolTipService.SetToolTip(textBox, "超出 NumberBox 精确范围的 64 位整数，直接编辑十进制数字。");
                control = textBox;
            }
        }
        else if (field.Kind == ConfigValueKind.Float)
        {
            if (double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var numberValue) &&
                !double.IsNaN(numberValue) && !double.IsInfinity(numberValue))
            {
                number = new NumberBox
                {
                    Value = numberValue,
                    SmallChange = 0.1,
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    IsWrapEnabled = false,
                    IsEnabled = !locked,
                };
                control = number;
            }
            else
            {
                textBox = new TextBox
                {
                    Text = field.Value,
                    FontFamily = new FontFamily("Cascadia Mono"),
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    IsSpellCheckEnabled = false,
                    IsEnabled = !locked,
                };
                ScrollViewer.SetHorizontalScrollBarVisibility(textBox, ScrollBarVisibility.Auto);
                control = textBox;
            }
        }
        else
        {
            var multiline = field.IsMultiline || field.Value.Contains('\n') || field.Value.Contains('\r');
            textBox = new TextBox
            {
                Text = field.Value,
                AcceptsReturn = multiline,
                TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsSpellCheckEnabled = false,
                IsEnabled = !locked,
            };
            if (multiline)
            {
                textBox.MinHeight = 64;
                textBox.MaxHeight = 180;
                textBox.AcceptsReturn = true;
                ScrollViewer.SetVerticalScrollBarVisibility(textBox, ScrollBarVisibility.Auto);
            }
            else
            {
                ScrollViewer.SetHorizontalScrollBarVisibility(textBox, ScrollBarVisibility.Auto);
            }
            control = textBox;
        }

        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        border.Child = grid;

        var view = new FieldView { Field = field, Control = control, Row = border, Modified = modified };
        if (field.Editable)
        {
            if (toggle != null) toggle.Toggled += (_, _) => UpdateFieldModified(view);
            else if (number != null) number.ValueChanged += (_, _) => UpdateFieldModified(view);
            else if (textBox != null) textBox.TextChanged += (_, _) => UpdateFieldModified(view);
        }
        _fieldViews[field] = view;
        return border;
    }

    private static string ReadInput(FieldView view)
    {
        var field = view.Field;
        switch (view.Control)
        {
            case ToggleSwitch toggle when field.Kind == ConfigValueKind.Boolean:
                return toggle.IsOn ? "true" : "false";
            case NumberBox box when field.Kind == ConfigValueKind.Integer:
                if (double.IsNaN(box.Value)) return "";
                if (box.Value != Math.Truncate(box.Value) || box.Value < long.MinValue || box.Value > long.MaxValue)
                    return box.Value.ToString("R", CultureInfo.InvariantCulture);
                return ((long)box.Value).ToString(CultureInfo.InvariantCulture);
            case NumberBox box when field.Kind == ConfigValueKind.Float:
                if (double.IsNaN(box.Value) || double.IsInfinity(box.Value)) return "";
                if (double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var originalFloat) &&
                    originalFloat == box.Value)
                    return field.Value;
                return ConfigFormatting.FormatFloat(box.Value);
            case TextBox tb:
                return tb.Text;
            default:
                return field.Value;
        }
    }

    private void UpdateFieldModified(FieldView view)
    {
        if (!view.Field.Editable) return;
        var changed = !string.Equals(ReadInput(view), view.Field.Value, StringComparison.Ordinal);
        view.Modified.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string SingleLinePreview(string text, int max)
    {
        var sb = new System.Text.StringBuilder(Math.Min(text.Length, max + 8));
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(ch);
            if (sb.Length >= max)
            {
                sb.Append('…');
                break;
            }
        }
        return sb.ToString();
    }

    private static Brush ThemeBrush(string key, Windows.UI.Color fallback)
    {
        try
        {
            if (Application.Current?.Resources is { } resources && resources[key] is Brush brush) return brush;
        }
        catch
        {
        }
        return new SolidColorBrush(fallback);
    }

    // ---------- 运行只读与保存 ----------

    private void UpdateEditorEnabled()
    {
        var locked = _context.SessionActive;
        foreach (var view in _fieldViews.Values) view.Control.IsEnabled = !locked && !_saving;
        var editable = !locked && !_saving && _documents.Any(d => d.IsEditable && d.ReadOnlyReason == null);
        FileList.IsEnabled = SearchBox.IsEnabled = !_saving;
        RescanButton.IsEnabled = !_saving && !_scanning;
        SaveButton.IsEnabled = editable;
        ReloadButton.IsEnabled = !_saving && _document != null;
        ExpandAllButton.IsEnabled = _groupViews.Count > 0;
        CollapseAllButton.IsEnabled = _groupViews.Count > 0;
        RunNotice.IsOpen = locked;
        RunNotice.Title = locked ? "游戏运行中" : "";
        RunNotice.Message = locked
            ? "游戏运行中：身份、Java、内存、窗口和 Mod 配置只读；退出游戏后再修改。"
            : "";
    }

    private void ShowAction(InfoBarSeverity severity, string message)
    {
        ActionNotice.Severity = severity;
        ActionNotice.Title = "";
        ActionNotice.Message = message;
        ActionNotice.IsOpen = true;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || _selected == null || _context.SessionActive || _context.State.Busy) return;
        var edits = _documents.Where(doc => doc.ReadOnlyReason == null && doc.IsEditable)
            .Select(doc => (Doc: doc, Inputs: doc.Fields.Where(f => f.Editable && _fieldViews.ContainsKey(f))
                .Select(f => (Field: f, Value: ReadInput(_fieldViews[f])))
                .Where(x => x.Value != x.Field.Value).ToDictionary(x => x.Field.Index, x => x.Value)))
            .Where(x => x.Inputs.Count != 0).ToList();
        if (edits.Count == 0) { ShowAction(InfoBarSeverity.Informational, "没有检测到修改。"); return; }
        var backupDir = Path.Combine(AppEnvironment.DataRoot, "options-backup", "config-editor");
        _saving = true;
        _context.State.Busy = true;
        UpdateEditorEnabled();
        var saved = new List<string>();
        var errors = new List<string>();
        try
        {
            foreach (var (doc, inputs) in edits)
            {
                var result = await Task.Run(() => ConfigDocumentLoader.Save(doc, inputs, backupDir));
                if (!result.Success)
                {
                    errors.Add(doc.Entry.FileName + "：" + result.Message);
                    continue;
                }
                saved.Add(doc.Entry.FileName);
                _docCache.TryRemove(doc.Entry.FullPath, out _);
            }
            if (errors.Count > 0)
            {
                var prefix = saved.Count == 0 ? "" : "已保存 " + string.Join("、", saved) + "。其余文件未覆盖，请保留修改内容后重新读取。";
                ShowAction(InfoBarSeverity.Error, prefix + string.Join(" ", errors));
                return;
            }
            await OpenEntryAsync(edits[0].Doc.Entry, edits[0].Inputs.Keys.First());
            ShowAction(InfoBarSeverity.Success, $"已保存 {saved.Count} 个文件，将在下次启动游戏时生效。备份目录：{backupDir}");
        }
        catch (Exception ex) { ShowAction(InfoBarSeverity.Error, ex.Message); }
        finally
        {
            _saving = false;
            _context.State.Busy = false;
            UpdateEditorEnabled();
        }
    }

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var entry = _documents.FirstOrDefault(d => _highlighted != null && d.Fields.Contains(_highlighted.Field))?.Entry ?? _selected;
        var keep = _highlighted?.Field.Index;
        await OpenEntryAsync(entry, keep);
        ShowAction(InfoBarSeverity.Informational, "已从磁盘重新读取配置。");
    }

    private void ExpandAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var group in _groupViews)
        {
            group.EnsureContent();
            group.Expander.IsExpanded = true;
        }
    }

    private void CollapseAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var group in _groupViews) group.Expander.IsExpanded = false;
    }

    // ---------- 搜索：字段直达 ----------

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchBox is null) return;
        _autoJumpFirst = false;
        QueueSearch();
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            if (string.IsNullOrWhiteSpace(SearchBox.Text)) return;
            if (_searchItems.Count > 0) JumpToSearchHit(_searchItems[0]);
            else _autoJumpFirst = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            if (SearchBox.Text.Length > 0) SearchBox.Text = "";
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void QueueSearch()
    {
        if (_workspace == null || SearchBox is null) return;
        ClearSearchButton.Visibility = SearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var query = SearchBox.Text.Trim();
        if (query.Length == 0)
        {
            _searchVersion++;
            _searchItems.Clear();
            ShowFileList();
            return;
        }
        _searchItems.Clear();
        var version = ++_searchVersion;
        _ = RunSearchAsync(query, version);
    }

    private async Task RunSearchAsync(string query, int version)
    {
        var workspace = _workspace;
        if (workspace == null) return;
        if (version == _searchVersion) ListSummary.Text = "正在搜索字段…";
        try { await Task.Delay(160); } catch { }
        if (version != _searchVersion) return;
        List<ConfigSearchHit> hits;
        try
        {
            hits = await Task.Run(() => SearchWorkspace(workspace, query, version));
        }
        catch (Exception ex)
        {
            if (version == _searchVersion) ListSummary.Text = "搜索失败：" + ex.Message;
            return;
        }
        if (version != _searchVersion) return;
        ApplySearchResults(query, hits);
    }

    private List<ConfigSearchHit> SearchWorkspace(ConfigWorkspace workspace, string query, int version)
    {
        var fieldHits = new List<ConfigSearchHit>();
        var fileHits = new List<ConfigSearchHit>();
        foreach (var entry in workspace.Files)
        {
            if (version != Volatile.Read(ref _searchVersion)) break;
            var owner = workspace.OwnerFor(entry.OwnerId);
            var metaMatch = entry.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            entry.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            owner.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrEmpty(owner.ModId) && owner.ModId!.Contains(query, StringComparison.OrdinalIgnoreCase));
            var doc = GetSearchDocument(workspace, entry);
            if (doc != null)
            {
                foreach (var field in doc.Fields)
                {
                    var score = FieldMatchScore(field, query);
                    if (score <= 0) continue;
                    fieldHits.Add(new ConfigSearchHit { Entry = entry, Field = field, Title = field.Title, Score = score });
                }
            }
            if (metaMatch)
            {
                var ownerLabel = entry.IsModOwner
                    ? "Mod · " + entry.OwnerName
                    : entry.Format == ConfigFileFormat.Options ? "Minecraft · 原版游戏选项" : "Minecraft · 未匹配到 Mod";
                fileHits.Add(new ConfigSearchHit { Entry = entry, Title = RelativeTitle(entry), Subtitle = ownerLabel, Score = 0 });
            }
        }
        fieldHits.Sort((a, b) =>
        {
            var compare = b.Score.CompareTo(a.Score);
            if (compare != 0) return compare;
            compare = string.Compare(a.Entry.RelativePath, b.Entry.RelativePath, StringComparison.OrdinalIgnoreCase);
            return compare != 0 ? compare : a.Field!.Index.CompareTo(b.Field!.Index);
        });
        // 为文件名/归属命中预留一部分位置，避免按配置名搜索时被大量字段命中淹没。
        var fileReserve = Math.Min(fileHits.Count, 40);
        var results = fieldHits.Take(ConfigLimits.MaxSearchHits - fileReserve).ToList();
        if (results.Count < ConfigLimits.MaxSearchHits) results.AddRange(fileHits.Take(ConfigLimits.MaxSearchHits - results.Count));
        return results;
    }

    private ConfigDocument? GetSearchDocument(ConfigWorkspace workspace, ConfigFileEntry entry)
    {
        if (!entry.IsEditableFormat || entry.Size > ConfigLimits.MaxLoadBytes) return null;
        string stamp;
        try
        {
            var info = new FileInfo(entry.FullPath);
            if (!info.Exists) return null;
            stamp = info.Length.ToString(CultureInfo.InvariantCulture) + "|" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
        var workspaceVersion = Volatile.Read(ref _workspaceVersion);
        if (_docCache.TryGetValue(entry.FullPath, out var cached) &&
            cached.WorkspaceVersion == workspaceVersion && cached.Stamp == stamp)
            return cached.Doc;
        var doc = workspace.LoadDocument(entry);
        _docCache[entry.FullPath] = new SearchDocCache(stamp, workspaceVersion, doc);
        return doc;
    }

    private static int FieldMatchScore(ConfigField field, string query)
    {
        var score = 0;
        if (!string.IsNullOrEmpty(field.DisplayName))
        {
            if (field.DisplayName.StartsWith(query, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 100);
            else if (field.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 90);
        }
        if (field.Key.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
            field.FullPath.EndsWith("." + query, StringComparison.OrdinalIgnoreCase))
            score = Math.Max(score, 80);
        else if (field.FullPath.Contains(query, StringComparison.OrdinalIgnoreCase))
            score = Math.Max(score, 70);
        if (!string.IsNullOrEmpty(field.Description) && field.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            score = Math.Max(score, 45);
        if (!string.IsNullOrEmpty(field.Value) && field.Value.Contains(query, StringComparison.OrdinalIgnoreCase))
            score = Math.Max(score, 30);
        return score;
    }

    private void ApplySearchResults(string query, List<ConfigSearchHit> hits)
    {
        var items = new List<ConfigListItem>();
        foreach (var hit in hits)
        {
            if (hit.Field != null)
            {
                var title = string.IsNullOrWhiteSpace(hit.Field.DisplayName) ? hit.Field.Key : hit.Field.DisplayName!;
                items.Add(new ConfigListItem
                {
                    Title = title,
                    Subtitle = hit.Entry.FileName + " · " + hit.Field.FullPath,
                    Badge = "字段",
                    Entry = hit.Entry,
                    Field = hit.Field,
                });
            }
            else
            {
                items.Add(new ConfigListItem
                {
                    Title = RelativeTitle(hit.Entry),
                    Subtitle = hit.Subtitle,
                    Badge = hit.Entry.FormatLabel,
                    Entry = hit.Entry,
                });
            }
        }
        _searchItems.Clear();
        _searchItems.AddRange(items);
        FileList.ItemsSource = items;
        FileList.SelectedItem = null;
        var fieldHits = hits.Count(h => h.Field != null);
        var fileHits = hits.Count - fieldHits;
        if (items.Count == 0)
        {
            ListSummary.Text = $"没有找到与「{ConfigFormatting.Truncate(query, 30)}」匹配的字段、配置名或归属。";
        }
        else
        {
            var files = hits.Where(h => h.Field != null).Select(h => h.Entry.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var clipped = fieldHits + fileHits >= ConfigLimits.MaxSearchHits ? " · 仅显示前 250 条" : "";
            ListSummary.Text = fieldHits > 0
                ? $"「{ConfigFormatting.Truncate(query, 24)}」：{fieldHits} 个字段（{files} 个文件）" + (fileHits > 0 ? $" · {fileHits} 个文件名/归属" : "") + clipped
                : $"「{ConfigFormatting.Truncate(query, 24)}」：{fileHits} 个文件名/归属匹配（未找到字段）";
        }
        ToolTipService.SetToolTip(ListSummary, null);
        if (_autoJumpFirst)
        {
            _autoJumpFirst = false;
            if (items.Count > 0) JumpToSearchHit(items[0]);
        }
    }

    private void JumpToSearchHit(ConfigListItem item)
    {
        if (item.Entry == null) return;
        var current = _documents.FirstOrDefault(d => d.Entry == item.Entry);
        SearchBox.Text = "";
        if (current != null)
        {
            if (item.Field != null) FocusField(current, item.Field.Index);
            else if (_headers.TryGetValue(item.Entry, out var header)) ScrollTo(header);
            else FieldsScroll.ChangeView(null, 0, null);
            return;
        }
        _ = OpenEntryAsync(item.Entry, item.Field?.Index);
    }

    private void FocusField(ConfigDocument doc, int fieldIndex)
    {
        var field = doc.Fields.FirstOrDefault(f => f.Index == fieldIndex);
        if (field == null) return;
        GroupView? targetGroup = null;
        foreach (var group in _groupViews)
        {
            if (group.Document != doc || !group.Group.Fields.Contains(field)) continue;
            targetGroup = group;
            break;
        }
        if (targetGroup != null)
        {
            targetGroup.EnsureContent();
            targetGroup.Expander.IsExpanded = true;
        }
        if (!_fieldViews.TryGetValue(field, out var view)) return;
        FieldsHost.UpdateLayout();
        HighlightField(view);
        _ = ClearHighlightAsync(view);
        var options = new BringIntoViewOptions
        {
            AnimationDesired = true,
            VerticalAlignmentRatio = 0.28,
            HorizontalAlignmentRatio = 0.0,
        };
        view.Row.StartBringIntoView(options);
        if (view.Field.Editable && view.Control.IsEnabled) view.Control.Focus(FocusState.Programmatic);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_fieldViews.TryGetValue(field, out var current) && ReferenceEquals(current, view) && _document != null)
                view.Row.StartBringIntoView(options);
        });
    }

    private async Task ClearHighlightAsync(FieldView view)
    {
        await Task.Delay(1600);
        if (ReferenceEquals(view, _highlighted)) HighlightField(null);
    }

    private void HighlightField(FieldView? view)
    {
        if (_highlighted != null)
        {
            _highlighted.Row.Background = TransparentBrush;
            _highlighted.Row.BorderBrush = TransparentBrush;
        }
        _highlighted = view;
        if (view == null) return;
        if (Resources["ConfigFieldHighlightFill"] is Brush fill) view.Row.Background = fill;
        if (Resources["ConfigFieldHighlightStroke"] is Brush stroke) view.Row.BorderBrush = stroke;
    }
}

public sealed class ConfigListItem
{
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string Badge { get; init; } = "";
    public ConfigFileEntry? Entry { get; init; }
    public ConfigField? Field { get; init; }
    public Visibility SubtitleVisibility => Subtitle.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public FrameworkElement? Anchor { get; init; }
    public override string ToString() => Title;
}
