using System.Windows;

namespace PartReuse.App;

public partial class PartDataWindow : Window
{
    private readonly PartDataDialogViewModel _viewModel;

    public PartDataWindow(Window owner, PartDataDialogViewModel viewModel)
    {
        InitializeComponent();
        Owner = owner;
        _viewModel = viewModel;
        DataContext = viewModel;
    }

    private void CopyPage_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPage is null) return;
        CopyToClipboard(_viewModel.SelectedPage.ToPlainText(), "当前页数据已复制。" );
    }

    private void CopyJson_Click(object sender, RoutedEventArgs e) =>
        CopyToClipboard(_viewModel.RawJson, "完整 JSON 已复制。" );

    private void CopyToClipboard(string text, string successMessage)
    {
        try
        {
            Clipboard.SetText(text);
            MessageBox.Show(this, successMessage, "零件实际数据", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"复制失败：{ex.Message}", "零件实际数据", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
