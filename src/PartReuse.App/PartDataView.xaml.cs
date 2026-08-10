using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PartReuse.Core;

namespace PartReuse.App;

public sealed class LocatePartRequestedEventArgs(PartVariant part, string side) : EventArgs
{
    public PartVariant Part { get; } = part;
    public string Side { get; } = side;
}

public partial class PartDataView : UserControl
{
    public event EventHandler? BackRequested;
    public event EventHandler<LocatePartRequestedEventArgs>? RevealPartRequested;
    public event EventHandler<LocatePartRequestedEventArgs>? LocatePartRequested;

    public PartDataView() => InitializeComponent();

    private PartDataDialogViewModel? ViewModel => DataContext as PartDataDialogViewModel;

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void LocateLeft_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.LeftVariant is { } part)
            LocatePartRequested?.Invoke(this, new LocatePartRequestedEventArgs(part, "A"));
    }

    private void RevealLeft_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.LeftVariant is { } part)
            RevealPartRequested?.Invoke(this, new LocatePartRequestedEventArgs(part, "A"));
    }

    private void RevealRight_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.RightVariant is { } part)
            RevealPartRequested?.Invoke(this, new LocatePartRequestedEventArgs(part, "B"));
    }

    private void LocateRight_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.RightVariant is { } part)
            LocatePartRequested?.Invoke(this, new LocatePartRequestedEventArgs(part, "B"));
    }

    public void SetActionStatus(string message, bool isError = false)
    {
        CopyStatus.Foreground = isError
            ? System.Windows.Media.Brushes.Crimson
            : System.Windows.Media.Brushes.SeaGreen;
        CopyStatus.Text = message;
    }

    private void PartDataView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    private void CopyPage_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedPage is null) return;
        Copy(ViewModel.SelectedPage.ToPlainText(), "当前页数据已复制");
    }

    private void CopyJson_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        Copy(ViewModel.RawJson, "完整 JSON 已复制");
    }

    private void Copy(string text, string success)
    {
        try
        {
            Clipboard.SetText(text);
            CopyStatus.Text = success;
        }
        catch (Exception ex)
        {
            CopyStatus.Text = $"复制失败：{ex.Message}";
        }
    }
}
