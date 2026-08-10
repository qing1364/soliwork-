using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PartReuse.Core;

namespace PartReuse.App;

public sealed record ApiKeyDialogResult(
    bool Accepted,
    string? ApiKey = null,
    bool DeleteExisting = false,
    string? Model = null,
    string? Endpoint = null);

public interface IUiDialogService
{
    string? SelectProductFolder();
    string? SelectExcelPath(string suggestedName);
    void ShowError(string message);
    void ShowInformation(string message);
    void ShowPayload(string json);
    void ShowPartData(PartVariant variant);
    void ShowComparisonData(SimilarityBreakdown comparison);
    bool ConfirmClearCurrentData(IReadOnlyList<string> sourceNames);
    bool ConfirmDeleteHistory(string projectName) => true;
    ApiKeyDialogResult ConfigureBailian(
        bool hasExistingKey,
        string currentModel,
        string currentEndpoint);
}

public sealed class WpfDialogService(Window owner) : IUiDialogService
{
    public string? SelectProductFolder()
    {
        var dialog = new OpenFolderDialog { Title = "选择产品文件夹", Multiselect = false };
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }

    public string? SelectExcelPath(string suggestedName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出零件通用性分析报告",
            FileName = suggestedName,
            DefaultExt = ".xlsx",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx"
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    public void ShowError(string message) =>
        MessageBox.Show(owner, message, "PartReuse Studio", MessageBoxButton.OK, MessageBoxImage.Error);

    public void ShowInformation(string message) =>
        MessageBox.Show(owner, message, "PartReuse Studio", MessageBoxButton.OK, MessageBoxImage.Information);

    public void ShowPayload(string json)
    {
        var text = new TextBox
        {
            Text = json, IsReadOnly = true, AcceptsReturn = true, AcceptsTab = true,
            TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var copy = new Button { Content = "复制 JSON", Width = 110, Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        copy.Click += (_, _) => Clipboard.SetText(json);
        var panel = new Grid { Margin = new Thickness(18) };
        panel.RowDefinitions.Add(new RowDefinition());
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.Children.Add(text); Grid.SetRow(copy, 1); panel.Children.Add(copy);
        new Window
        {
            Owner = owner, Title = "发送给百炼的数据预览", Width = 820, Height = 620,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel
        }.ShowDialog();
    }

    public void ShowPartData(PartVariant variant) =>
        new PartDataWindow(owner, PartDataDialogViewModel.ForVariant(variant)).ShowDialog();

    public void ShowComparisonData(SimilarityBreakdown comparison) =>
        new PartDataWindow(owner, PartDataDialogViewModel.ForComparison(comparison)).ShowDialog();

    public bool ConfirmClearCurrentData(IReadOnlyList<string> sourceNames)
    {
        var names = sourceNames
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var listed = names.Length == 0
            ? "当前分析数据"
            : string.Join("、", names.Take(4)) + (names.Length > 4 ? $" 等 {names.Length} 项" : "");
        var message = $"确定清除以下当前数据吗？\n\n{listed}\n\n" +
                      "将清除：当前报告、候选结果、问答上下文、提取记录、特征/点云缓存及相关评分缓存。\n\n" +
                      "不会删除任何源 SLDPRT/SLDASM 文件，也不会清除百炼 API Key 和模型设置。";
        return MessageBox.Show(
                   owner,
                   message,
                   "清除当前数据与缓存",
                   MessageBoxButton.YesNo,
                   MessageBoxImage.Warning,
                   MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    public bool ConfirmDeleteHistory(string projectName) =>
        MessageBox.Show(
            owner,
            $"确定从项目历史中删除“{projectName}”吗？\n\n此操作只删除已保存的分析报告，不会删除源 CAD 文件。",
            "删除项目历史",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes;

    public ApiKeyDialogResult ConfigureBailian(
        bool hasExistingKey,
        string currentModel,
        string currentEndpoint)
    {
        var password = new PasswordBox { MinHeight = 38, Padding = new Thickness(8), Margin = new Thickness(0, 6, 0, 0) };
        var models = new ComboBox
        {
            IsEditable = true,
            MinHeight = 38,
            Margin = new Thickness(0, 6, 0, 0),
            ItemsSource = new[] { "qwen-plus", "qwen3.7-plus", "qwen3.6-flash", "qwen-flash" },
            Text = currentModel
        };
        var endpoint = new TextBox
        {
            Text = currentEndpoint,
            Margin = new Thickness(0, 6, 0, 0)
        };
        var delete = new CheckBox
        {
            Content = "清除已保存的 API Key",
            IsEnabled = hasExistingKey,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var hint = new TextBlock
        {
            Text = hasExistingKey
                ? "当前已配置 DASHSCOPE_API_KEY。留空不会覆盖；如需更换，请输入新密钥。"
                : "API Key 将写入当前用户环境变量 DASHSCOPE_API_KEY；模型和端点保存在本地设置文件。",
            Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 0)
        };
        var save = new Button { Content = "保存", Width = 96, Margin = new Thickness(8, 0, 0, 0) };
        var cancel = new Button { Content = "取消", Width = 96 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        buttons.Children.Add(cancel); buttons.Children.Add(save);
        var body = new StackPanel { Margin = new Thickness(22) };
        body.Children.Add(new TextBlock { Text = "百炼 API Key", FontSize = 17, FontWeight = FontWeights.SemiBold });
        body.Children.Add(hint); body.Children.Add(password); body.Children.Add(delete); body.Children.Add(buttons);
        body.Children.Insert(3, new TextBlock { Text = "模型型号（可直接输入）", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 0) });
        body.Children.Insert(4, models);
        body.Children.Insert(5, new TextBlock { Text = "API 端点", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 0) });
        body.Children.Insert(6, endpoint);
        var window = new Window
        {
            Owner = owner, Title = "百炼设置", Width = 560, Height = 460,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = body
        };
        ApiKeyDialogResult result = new(false);
        cancel.Click += (_, _) => window.Close();
        save.Click += (_, _) =>
        {
            if (delete.IsChecked != true && string.IsNullOrWhiteSpace(password.Password) && !hasExistingKey)
            {
                MessageBox.Show(window, "请输入百炼 API Key。", "百炼设置", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(models.Text) || string.IsNullOrWhiteSpace(endpoint.Text))
            {
                MessageBox.Show(window, "模型型号和 API 端点不能为空。", "百炼设置", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            result = new ApiKeyDialogResult(
                true,
                password.Password,
                delete.IsChecked == true,
                models.Text,
                endpoint.Text);
            window.Close();
        };
        window.ShowDialog();
        return result;
    }
}
