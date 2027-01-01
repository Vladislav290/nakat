using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using System.Windows.Threading;

namespace Nakat.App.Controls;

/// <summary>Карта диска: каждая клетка — равная доля данных. Заполняется по мере записи, при проверке клетки меняют цвет.</summary>
public sealed class DiskMap : FrameworkElement
{
    const double Cell = 10, Gap = 3, Radius = 2;

    static DependencyProperty Register(string name, Type type, object? value) =>
        DependencyProperty.Register(name, type, typeof(DiskMap), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>То, что нарисовано: плавно догоняет настоящее значение.</summary>
    static readonly DependencyProperty ShownProperty = Register("Shown", typeof(double), 0.0), ShownCheckedProperty = Register("ShownChecked", typeof(double), 0.0);

    static DependencyProperty Target(string name, DependencyProperty shown) =>
        DependencyProperty.Register(name, typeof(double), typeof(DiskMap), new PropertyMetadata(0.0, (d, e) => Motion.Glide((DiskMap)d, shown, (double)e.NewValue)));

    public static readonly DependencyProperty ValueProperty = Target(nameof(Value), ShownProperty);
    public static readonly DependencyProperty CheckedProperty = Target(nameof(Checked), ShownCheckedProperty);
    public static readonly DependencyProperty EmptyProperty = Register(nameof(Empty), typeof(Brush), null);
    public static readonly DependencyProperty FilledProperty = Register(nameof(Filled), typeof(Brush), null);
    public static readonly DependencyProperty VerifiedProperty = Register(nameof(Verified), typeof(Brush), null);

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Checked { get => (double)GetValue(CheckedProperty); set => SetValue(CheckedProperty, value); }
    public Brush? Empty { get => (Brush?)GetValue(EmptyProperty); set => SetValue(EmptyProperty, value); }
    public Brush? Filled { get => (Brush?)GetValue(FilledProperty); set => SetValue(FilledProperty, value); }
    public Brush? Verified { get => (Brush?)GetValue(VerifiedProperty); set => SetValue(VerifiedProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        int columns = (int)((ActualWidth + Gap) / (Cell + Gap)), rows = (int)((ActualHeight + Gap) / (Cell + Gap));
        if (columns < 1 || rows < 1) return;
        // Растягиваем шаг, чтобы правый край карты совпадал с краем страницы.
        double step = (ActualWidth + Gap) / columns;
        int total = columns * rows;
        double filled = Math.Clamp((double)GetValue(ShownProperty), 0, 1) * total, verified = Math.Clamp((double)GetValue(ShownCheckedProperty), 0, 1) * total;
        for (int i = 0; i < total; i++)
        {
            var cell = new Rect(i % columns * step, i / columns * (Cell + Gap), step - Gap, Cell);
            dc.DrawRoundedRectangle(Empty, null, cell, Radius, Radius);
            Fill(Filled, filled - i);
            Fill(Verified, verified - i);

            void Fill(Brush? brush, double amount)
            {
                if (amount <= 0) return;
                if (amount < 1) { dc.PushOpacity(amount); dc.DrawRoundedRectangle(brush, null, cell, Radius, Radius); dc.Pop(); }
                else dc.DrawRoundedRectangle(brush, null, cell, Radius, Radius);
            }
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>Экранный диктор видит карту как обычную полосу прогресса.</summary>
    sealed class Peer(DiskMap owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;
        protected override string GetClassNameCore() => nameof(DiskMap);
        public override object? GetPattern(PatternInterface pattern) => pattern == PatternInterface.RangeValue ? this : base.GetPattern(pattern);
        double IRangeValueProvider.Value => Math.Round(((DiskMap)Owner).Value * 100);
        double IRangeValueProvider.Maximum => 100;
        double IRangeValueProvider.Minimum => 0;
        double IRangeValueProvider.LargeChange => 10;
        double IRangeValueProvider.SmallChange => 1;
        bool IRangeValueProvider.IsReadOnly => true;
        void IRangeValueProvider.SetValue(double value) => throw new InvalidOperationException();
    }
}

/// <summary>Загрузка каждого логического процессора.</summary>
public sealed unsafe partial class CoreMeter : FrameworkElement
{
    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySystemInformation(int type, void* buffer, int length, out int returned);

    readonly DispatcherTimer _timer;
    long[] _idle = [], _total = [];
    double[] _load = [];

    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(nameof(Track), typeof(Brush), typeof(CoreMeter), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BarProperty = DependencyProperty.Register(nameof(Bar), typeof(Brush), typeof(CoreMeter), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush? Track { get => (Brush?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public Brush? Bar { get => (Brush?)GetValue(BarProperty); set => SetValue(BarProperty, value); }

    public CoreMeter()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _timer.Tick += (_, _) => { Sample(); InvalidateVisual(); };
        IsVisibleChanged += (_, _) => { if (IsVisible) { Sample(); _timer.Start(); } else _timer.Stop(); };
        ToolTip = T("Загрузка ядер процессора");
    }

    public double Average => _load.Length == 0 ? 0 : _load.Average();

    void Sample()
    {
        int cores = Environment.ProcessorCount;
        // SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION: простой, ядро (включая простой), пользователь — по 8 байт, всего 48.
        var buffer = new byte[cores * 48];
        fixed (byte* p = buffer)
        {
            if (NtQuerySystemInformation(8, p, buffer.Length, out int got) != 0) return;
            cores = got / 48;
            if (_idle.Length != cores) { _idle = new long[cores]; _total = new long[cores]; _load = new double[cores]; }
            for (int i = 0; i < cores; i++)
            {
                long* c = (long*)(p + i * 48);
                long idle = c[0], total = c[1] + c[2];
                long dt = total - _total[i];
                if (dt > 0 && _total[i] != 0) _load[i] = Math.Clamp(1 - (double)(idle - _idle[i]) / dt, 0, 1);
                _idle[i] = idle;
                _total[i] = total;
            }
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_load.Length == 0) return;
        double gap = _load.Length > 24 ? 2 : 3, width = Math.Min(14, (ActualWidth - gap * (_load.Length - 1)) / _load.Length);
        for (int i = 0; i < _load.Length; i++)
        {
            double x = i * (width + gap), h = Math.Max(2, ActualHeight * _load[i]);
            dc.DrawRoundedRectangle(Track, null, new Rect(x, 0, width, ActualHeight), 2, 2);
            dc.DrawRoundedRectangle(Bar, null, new Rect(x, ActualHeight - h, width, h), 2, 2);
        }
    }
}

/// <summary>
/// Список без собственных «строк» для экранного диктора: он сразу видит кнопки внутри.
/// Обычный ItemsControl после смены темы показывает диктору пустые строки от старых элементов.
/// </summary>
public sealed class PlainItems : System.Windows.Controls.ItemsControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
