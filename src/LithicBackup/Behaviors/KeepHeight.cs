using System.Windows;

namespace LithicBackup.Behaviors;

/// <summary>
/// Attached property for text that changes every moment, wrapping on some lines
/// and not on others: while it is on, the element grows as it needs to and does not
/// shrink again, so that what lies below it moves at most once and not with
/// every change. Turned off, it takes the height of its content once more.
/// </summary>
public static class KeepHeight
{
    public static readonly DependencyProperty WhileProperty =
        DependencyProperty.RegisterAttached(
            "While",
            typeof(bool),
            typeof(KeepHeight),
            new PropertyMetadata(false, OnWhileChanged));

    public static void SetWhile(DependencyObject o, bool value) => o.SetValue(WhileProperty, value);
    public static bool GetWhile(DependencyObject o) => (bool)o.GetValue(WhileProperty);

    private static void OnWhileChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;
        element.SizeChanged -= KeepWhatItReached;
        if ((bool)e.NewValue)
            element.SizeChanged += KeepWhatItReached;
        else
            element.ClearValue(FrameworkElement.MinHeightProperty);
    }

    private static void KeepWhatItReached(object sender, SizeChangedEventArgs e)
    {
        var element = (FrameworkElement)sender;
        if (e.NewSize.Height > element.MinHeight)
            element.MinHeight = e.NewSize.Height;
    }
}
