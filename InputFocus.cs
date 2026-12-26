using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace SweetPotatoManager;

internal static class InputFocus
{
    // WinUI 的空白区域不会自动获取焦点。让文本框正常触发 LostFocus 和 NumberBox 校验。
    internal static void Attach(FrameworkElement root, Control target)
    {
        root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source ||
                !e.GetCurrentPoint(root).Properties.IsLeftButtonPressed) return;
            Release(root, target, source);
        }), true);
    }

    internal static void Release(FrameworkElement root, Control target, DependencyObject source)
    {
        if (FocusManager.GetFocusedElement(root.XamlRoot) is not (TextBox or PasswordBox or RichEditBox or NumberBox)) return;
        for (var node = source; node != null && node != root; node = VisualTreeHelper.GetParent(node))
        {
            if (node is TextBox or PasswordBox or RichEditBox or NumberBox or AutoSuggestBox) return;
        }
        // Frame 默认将焦点转发给第一个输入控件，可能重新聚焦原输入框。
        if (target.IsTabStop) { target.Focus(FocusState.Pointer); return; }
        target.IsTabStop = true;
        void Restore(object sender, RoutedEventArgs args)
        {
            target.LostFocus -= Restore;
            target.IsTabStop = false;
        }
        target.LostFocus += Restore;
        if (!target.Focus(FocusState.Pointer)) Restore(target, new RoutedEventArgs());
    }
}
