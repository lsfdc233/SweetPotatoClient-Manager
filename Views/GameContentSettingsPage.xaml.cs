using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

/// <summary>
/// 「设置」页：只呈现经过挑选、类型明确且带范围校验的 options.txt 常用字段；
/// 保存复用现有 ConfigDocumentLoader（区间替换、外部修改检测、备份、原子替换）。
/// </summary>
public sealed partial class GameContentSettingsPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private readonly List<OptionEditor> _editors = [];
    private GameContentOptionsWorkspace? _workspace;
    private string _optionsPath = "";
    private bool _subscribed;
    private bool _busy;

    private sealed class OptionEditor
    {
        public GameContentOptionDefinition Definition { get; init; } = null!;
        public ConfigField Field { get; init; } = null!;
        public Control Control { get; init; } = null!;
        public Func<string> Read { get; init; } = null!;
    }

    public GameContentSettingsPage()
    {
        InitializeComponent();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!_subscribed)
        {
            _context.GameChanged += OnGameChanged;
            _subscribed = true;
        }
        await ReloadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        if (_subscribed)
        {
            _context.GameChanged -= OnGameChanged;
            _subscribed = false;
        }
        base.OnNavigatedFrom(e);
    }

    private void OnGameChanged()
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(UpdateWritable); return; }
        UpdateWritable();
    }

    private string ResolveOptionsPath()
    {
        var version = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
        return version == null ? "" : Path.Combine(version.Directory, "options.txt");
    }

    private async Task ReloadAsync(bool clearNotice = true)
    {
        if (_busy) return;
        if (clearNotice) Notice.IsOpen = false;
        _optionsPath = ResolveOptionsPath();
        if (_optionsPath.Length == 0)
        {
            ShowEmptyState("未找到游戏实例", "请先在「启动」页确认 SweetPotatoClient 实例，再回来编辑 options.txt。");
            return;
        }
        if (!File.Exists(_optionsPath))
        {
            ShowEmptyState("没有 options.txt", "启动一次游戏后，Minecraft 会在实例目录生成 options.txt。\n当前目录：" + Path.GetDirectoryName(_optionsPath));
            return;
        }

        SetBusy(true);
        GameContentOptionsWorkspace workspace;
        try
        {
            var path = _optionsPath;
            workspace = await Task.Run(() => GameContentOptions.Load(path));
        }
        catch (Exception ex)
        {
            SetBusy(false);
            ShowEmptyState("读取 options.txt 失败", ex.Message);
            return;
        }

        if (workspace.IsReadOnly)
        {
            SetBusy(false);
            ShowEmptyState("无法编辑 options.txt", (workspace.Error ?? "文件当前只读。") +
                "\n可以点「完整配置编辑器…」查看，或退出游戏、检查文件权限后重新读取。");
            return;
        }
        if (workspace.Groups.Count == 0)
        {
            SetBusy(false);
            ShowEmptyState("没有可编辑的常用字段",
                "options.txt 已读取，但没有匹配到本页支持的常用字段。请使用「完整配置编辑器…」查看全部内容。" +
                (workspace.OtherFieldCount > 0 ? $"\n文件里还有其他 {workspace.OtherFieldCount} 个可编辑字段。" : ""));
            return;
        }

        _workspace = workspace;
        BuildGroups(workspace);
        EmptyState.Visibility = Visibility.Collapsed;
        Scroll.Visibility = Visibility.Visible;
        var shown = workspace.Groups.Sum(group => group.Entries.Count);
        FileInfoText.Text = $"options.txt · 选项版本 {workspace.FileVersion} · 已载入 {shown} 个常用字段" +
                            (workspace.OtherFieldCount > 0
                                ? $"；另有 {workspace.OtherFieldCount} 个字段（按键绑定、资源包列表等）请在完整编辑器中修改。"
                                : "。");
        SetBusy(false);
    }

    private void ShowEmptyState(string title, string message)
    {
        _workspace = null;
        _editors.Clear();
        GroupsHost.Children.Clear();
        EmptyTitle.Text = title;
        EmptyMessage.Text = message;
        EmptyState.Visibility = Visibility.Visible;
        Scroll.Visibility = Visibility.Collapsed;
        FileInfoText.Text = _optionsPath.Length == 0 ? "未找到实例目录。" : _optionsPath;
        SetBusy(false);
    }

    private void BuildGroups(GameContentOptionsWorkspace workspace)
    {
        GroupsHost.Children.Clear();
        _editors.Clear();
        foreach (var group in workspace.Groups)
        {
            var panel = new StackPanel { Spacing = 2 };
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 2, 0, 4) };
            header.Children.Add(new FontIcon { Glyph = group.Group.Glyph, FontSize = 16 });
            header.Children.Add(new TextBlock
            {
                Text = group.Group.Title,
                FontSize = 16,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            panel.Children.Add(header);
            foreach (var entry in group.Entries) panel.Children.Add(BuildFieldRow(entry));
            GroupsHost.Children.Add(panel);
        }
    }

    private FrameworkElement BuildFieldRow(GameContentOptionEntry entry)
    {
        var definition = entry.Definition;
        var field = entry.Field;
        var row = new Grid { ColumnSpacing = 16, Margin = new Thickness(0, 6, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });

        var labels = new StackPanel { Spacing = 2 };
        labels.Children.Add(new TextBlock { Text = definition.Label, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        labels.Children.Add(new TextBlock
        {
            Text = definition.Description,
            FontSize = 11,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
        });
        row.Children.Add(labels);

        Control control;
        Func<string> read;
        switch (definition.Editor)
        {
            case GameContentOptionEditor.Toggle:
            {
                var check = new CheckBox
                {
                    IsChecked = string.Equals(field.Value, "true", StringComparison.Ordinal),
                    MinWidth = 0,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetName(check, definition.Label);
                control = check;
                read = () => check.IsChecked == true ? "true" : "false";
                break;
            }
            case GameContentOptionEditor.Choice:
            {
                var choices = definition.Choices ?? [];
                var values = choices.Select(choice => choice.Value).ToList();
                var itemLabels = choices.Select(choice => choice.Label).ToList();
                if (!values.Contains(field.Value, StringComparer.Ordinal))
                {
                    values.Insert(0, field.Value);
                    itemLabels.Insert(0, field.Value + "（当前值）");
                }
                var selected = Math.Max(0, values.IndexOf(field.Value));
                var combo = new ComboBox
                {
                    Width = 230,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    ItemsSource = itemLabels,
                    SelectedIndex = selected,
                };
                AutomationProperties.SetName(combo, definition.Label);
                control = combo;
                read = () => combo.SelectedIndex >= 0 && combo.SelectedIndex < values.Count
                    ? values[combo.SelectedIndex]
                    : field.Value;
                break;
            }
            default:
            {
                var box = new TextBox
                {
                    Text = field.Value,
                    Width = 230,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    IsSpellCheckEnabled = false,
                    PlaceholderText = definition.Editor == GameContentOptionEditor.Number ? "输入数值" : "",
                };
                AutomationProperties.SetName(box, definition.Label);
                control = box;
                read = () => box.Text;
                break;
            }
        }

        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        _editors.Add(new OptionEditor
        {
            Definition = definition,
            Field = field,
            Control = control,
            Read = read,
        });
        return row;
    }

    private void UpdateWritable()
    {
        var running = _context.SessionActive;
        var editable = _workspace is { IsReadOnly: false };
        SaveButton.IsEnabled = editable && !running && !_busy;
        ReloadButton.IsEnabled = !_busy;
        ConfigEditorButton.IsEnabled = !_busy;
        OpenFolderButton.IsEnabled = !_busy && _optionsPath.Length > 0 && Directory.Exists(Path.GetDirectoryName(_optionsPath));
        BusyRing.IsActive = _busy;
        BusyRing.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        foreach (var editor in _editors) editor.Control.IsEnabled = editable && !running && !_busy;
    }

    private void SetBusy(bool value)
    {
        _busy = value;
        UpdateWritable();
    }

    private void ShowNotice(InfoBarSeverity severity, string title, string message)
    {
        Notice.Severity = severity;
        Notice.Title = title;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    private async void SaveClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _context.State.Busy || _workspace is not { IsReadOnly: false } workspace || _optionsPath.Length == 0) return;
        if (_context.SessionActive)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "请先退出游戏，再保存 options.txt。");
            return;
        }

        var inputs = new Dictionary<int, string>();
        foreach (var editor in _editors)
        {
            var raw = editor.Read();
            if (string.Equals(raw, editor.Field.Value, StringComparison.Ordinal)) continue;
            if (!GameContentOptions.TryNormalize(editor.Definition, editor.Field, raw, out var normalized, out var error))
            {
                ShowNotice(InfoBarSeverity.Error, "无法保存",
                    $"字段「{editor.Definition.Label}」输入无效：{error}\n请修正后重试；文件尚未改动。");
                return;
            }
            inputs[editor.Field.Index] = normalized;
        }
        if (inputs.Count == 0)
        {
            ShowNotice(InfoBarSeverity.Informational, "没有修改", "没有检测到发生变化的字段。");
            return;
        }

        SetBusy(true);
        _context.State.Busy = true;
        ConfigSaveResult result;
        try
        {
            var document = workspace.Document;
            result = await Task.Run(() => ConfigDocumentLoader.Save(document, inputs, GameContentStorage.OptionsBackupsRoot));
        }
        catch (Exception ex)
        {
            result = new ConfigSaveResult { Message = "保存失败，原文件保持不变：" + ex.Message };
        }
        finally { _context.State.Busy = false; SetBusy(false); }

        if (result.NoChanges)
        {
            ShowNotice(InfoBarSeverity.Informational, "没有修改", result.Message);
            return;
        }
        if (!result.Success)
        {
            ShowNotice(InfoBarSeverity.Error, "保存失败", result.Message);
            return;
        }
        _context.AddLog($"已保存 options.txt（{inputs.Count} 个字段）。");
        await ReloadAsync(clearNotice: false);
        var message = "已写入 options.txt，将在下次启动游戏时生效。";
        if (!string.IsNullOrEmpty(result.BackupPath)) message += "\n备份：" + result.BackupPath;
        ShowNotice(InfoBarSeverity.Success, "设置已保存", message);
    }

    private async void ReloadClicked(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await ReloadAsync();
        if (_workspace is { IsReadOnly: false })
            ShowNotice(InfoBarSeverity.Informational, "已重新读取", "已从磁盘重新读取 options.txt。");
    }

    private void OpenFolderClicked(object sender, RoutedEventArgs e)
    {
        if (_optionsPath.Length == 0 || !GameContentUi.OpenInExplorer(_optionsPath, select: true))
            ShowNotice(InfoBarSeverity.Warning, "无法打开目录", "没有找到 options.txt 或所在目录。");
    }

    private async void ConfigEditorClicked(object sender, RoutedEventArgs e)
    {
        var ok = await GameContentUi.OpenConfigEditorAsync(this, "options.txt");
        if (!ok)
            ShowNotice(InfoBarSeverity.Informational, "请手动切换",
                "请在「游戏设置」上方切换到「Minecraft 与 Mod 配置」，在左侧搜索 options.txt 或所需字段。");
    }
}
