using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using PartReuse.Core;
using PartReuse.Infrastructure;

namespace PartReuse.App;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class RelayCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) => execute();
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class RelayCommand<T>(Action<T> execute, Func<T, bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => parameter is T value && (canExecute?.Invoke(value) ?? true);
    public void Execute(object? parameter)
    {
        if (parameter is T value) execute(value);
    }
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null) : ICommand
{
    private bool _executing;
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => !_executing && (canExecute?.Invoke() ?? true);
    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _executing = true; RaiseCanExecuteChanged();
        try { await execute(); }
        finally { _executing = false; RaiseCanExecuteChanged(); }
    }
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class SimilarityLevelTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is SimilarityLevel level ? BailianNarrator.LevelText(level) : "未分类";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SimilarityLevelBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        new SolidColorBrush(value is SimilarityLevel level ? level switch
        {
            SimilarityLevel.HighReuse => Color.FromRgb(4, 120, 87),
            SimilarityLevel.AdaptationReuse => Color.FromRgb(180, 83, 9),
            SimilarityLevel.ProcessReference => Color.FromRgb(51, 65, 85),
            _ => Color.FromRgb(100, 116, 139)
        } : Color.FromRgb(100, 116, 139));
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class PublicMatchStatusTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is SimilarityBreakdown match &&
        PartLevelMatchAggregator.IsSamePhysicalFile(match.Left, match.Right)
            ? "文件一致（已确认）"
            : value is SimilarityBreakdown candidate &&
              PartLevelMatchAggregator.IsHighConfidencePublicCandidate(candidate)
                ? "高置信候选（需确认）"
                : "通用零件（需核对）";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BoolTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? "是" : "否";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class InverseBoolVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class IssueStatusTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        (value as string) switch
        {
            "ASSEMBLY_REFERENCE_MISSING" => "历史引用 / 文件不存在",
            "ASSEMBLY_EXTERNAL_REFERENCE_EXCLUDED" => "目录外引用 / 未参与比较",
            "ASSEMBLY_CROSS_PRODUCT_REFERENCE_EXCLUDED" => "跨产品引用 / 未参与比较",
            "VARIANT_PRODUCT_PATH_MISMATCH_EXCLUDED" => "产品归属与路径不一致 / 已排除",
            _ => "提取问题"
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class IssueSeverityTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is IssueSeverity severity ? severity switch
        {
            IssueSeverity.Information => "提示",
            IssueSeverity.Warning => "警告",
            IssueSeverity.Error => "错误",
            _ => "未知"
        } : "未知";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class FileNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var path = value as string;
        return string.IsNullOrWhiteSpace(path) ? "重新分析后可定位" : Path.GetFileName(path);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class MetersToMillimetersConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double meters ? (meters * 1000d).ToString("F2", culture) : "—";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BoundingBoxDimensionsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is BoundingBox3D box
            ? $"{box.LengthX * 1000d:F2} × {box.LengthY * 1000d:F2} × {box.LengthZ * 1000d:F2}"
            : "—";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ScoreArcGeometryConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var score = value is double number ? Math.Clamp(number, 0d, 100d) : 0d;
        if (score <= 0) return Geometry.Empty;

        const double center = 60d;
        const double radius = 48d;
        var angle = Math.Min(score * 3.6d, 359.999d) * Math.PI / 180d;
        var start = new Point(center, center - radius);
        var end = new Point(center + radius * Math.Sin(angle), center - radius * Math.Cos(angle));
        var figure = new PathFigure { StartPoint = start, IsClosed = false };
        figure.Segments.Add(new ArcSegment
        {
            Point = end,
            Size = new Size(radius, radius),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = score > 50d
        });
        return new PathGeometry([figure]);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ConfigurationRoleTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is ConfigurationRole role ? role switch
        {
            ConfigurationRole.Design => "设计配置",
            ConfigurationRole.FlatPattern => "展开图",
            ConfigurationRole.Preview => "预览配置",
            _ => "未知"
        } : "未知";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ManufacturingKindTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is ManufacturingKind kind ? kind switch
        {
            ManufacturingKind.Machined => "机加工件",
            ManufacturingKind.SheetMetal => "钣金件",
            _ => "未知"
        } : "未知";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
