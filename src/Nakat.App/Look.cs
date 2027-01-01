using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using Nakat.Core.Common;

namespace Nakat.App;

/// <summary>То, что программа помнит между запусками. Пароль сюда не попадает никогда.</summary>
public sealed class Preferences
{
    public string Language { get; set; } = "";
    public string Theme { get; set; } = "System";
    public string Style { get; set; } = "Windows";
    public bool Animations { get; set; } = true;
    public string? UserName { get; set; }
    public string ComputerName { get; set; } = "";
    public bool SkipQuestions { get; set; } = true;
    public bool AutoLogon { get; set; } = true;
    public bool UseRegional { get; set; } = true;
    public bool CopyDrivers { get; set; } = true;
    public bool Verify { get; set; } = true;
    public bool Light { get; set; }

    static string PathOf => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nakat", "settings.json");

    public static Preferences Current { get; private set; } = new();

    public static void Load()
    {
        try { if (File.Exists(PathOf)) Current = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(PathOf)) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { AppLog.Write("settings: " + e.Message); }
        if (Current.Language.Length == 0) Current.Language = Guess();
    }

    /// <summary>Русский, если на нём Windows, регион или одна из раскладок. Иначе английский.</summary>
    static string Guess()
    {
        bool russian = CultureInfo.InstalledUICulture.Name.StartsWith("ru", StringComparison.Ordinal) || CultureInfo.CurrentUICulture.Name.StartsWith("ru", StringComparison.Ordinal) || CultureInfo.CurrentCulture.Name is { } c && (c.StartsWith("ru", StringComparison.Ordinal) || c.EndsWith("-RU", StringComparison.Ordinal));
        using RegistryKey? layouts = Registry.CurrentUser.OpenSubKey(@"Keyboard Layout\Preload");
        russian |= layouts?.GetValueNames().Any(n => layouts.GetValue(n) is string id && id.EndsWith("0419", StringComparison.Ordinal)) == true;
        return russian ? "ru" : "en";
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathOf)!);
            File.WriteAllText(PathOf, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write("settings: " + e.Message); }
    }
}

/// <summary>Переводит значение из списка. Второе значение — код языка: из-за него текст обновляется сразу.</summary>
public sealed class TranslateConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type type, object? parameter, CultureInfo culture) => values[0] is string key ? Loc.T(key) : "";
    public object[] ConvertBack(object value, Type[] types, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Разметка l:T с русским текстом — строка, которая сама меняется вместе с языком.</summary>
public sealed class TExtension(string key) : MarkupExtension
{
    public sealed class Source : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public Source() => Loc.Changed += () => PropertyChanged?.Invoke(this, new(nameof(Code)));
        public string Code => Loc.Code;
    }

    sealed class Converter : IValueConverter
    {
        public object Convert(object? value, Type type, object? key, CultureInfo culture) => Loc.T((string)key!);
        public object ConvertBack(object? value, Type type, object? key, CultureInfo culture) => throw new NotSupportedException();
    }

    public static Source Shared { get; } = new();
    static readonly Converter Translate = new();

    public override object ProvideValue(IServiceProvider services) =>
        new Binding(nameof(Source.Code)) { Source = Shared, Converter = Translate, ConverterParameter = key, Mode = BindingMode.OneWay }.ProvideValue(services);
}

/// <summary>Стиль: акцентный цвет и тон фона для светлой и тёмной темы.</summary>
public sealed class StyleChoice(string key, string title, string accentLight, string accentDark, string pageLight, string pageDark) : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new(""));

    public string Key => key;
    public string Title => title;
    public string AccentLight => accentLight;
    public string AccentDark => accentDark;
    public string PageLight => pageLight;
    public string PageDark => pageDark;
    public string Name => Loc.T(Title);
    public Brush Swatch => Paint(AccentLight.Length == 0 ? (Look.IsDark ? SystemColors.AccentColorLight2 : SystemColors.AccentColorDark1) : Look.IsDark ? Parse(AccentDark) : Parse(AccentLight));
    public Brush Page => Paint(AccentLight.Length == 0 ? Parse(Look.IsDark ? "#202020" : "#F3F3F3") : Parse(Look.IsDark ? PageDark : PageLight));
    public bool IsSelected => Preferences.Current.Style == Key;
    /// <summary>Так стиль называет экранный диктор.</summary>
    public override string ToString() => Name;

    internal static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    static SolidColorBrush Paint(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

/// <summary>Темы и стили поверх стандартного оформления Windows 11.</summary>
public static class Look
{
    public static readonly IReadOnlyList<StyleChoice> Styles =
    [
        new("Windows", "Как в Windows", "", "", "", ""),
        new("Pine", "Хвоя", "#1F6B4A", "#7CC8A2", "#F2F5F0", "#151C18"),
        new("Clay", "Глина", "#A4452C", "#F0A58C", "#F8F3EF", "#201815"),
        new("Ink", "Чернила", "#3B4FA8", "#A9B7FF", "#F1F3F9", "#14161F"),
        new("Graphite", "Графит", "#2B2B2B", "#E4E4E4", "#F5F5F4", "#161616"),
    ];

    static readonly List<object> Overridden = [];
    static bool _listening;

    public static bool IsDark => Preferences.Current.Theme switch
    {
        "Light" => false,
        "Dark" => true,
        _ => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0,
    };

    public static void Apply()
    {
        Application app = Application.Current;
        foreach (object key in Overridden) app.Resources.Remove(key);
        Overridden.Clear();
        app.ThemeMode = Preferences.Current.Theme switch { "Light" => ThemeMode.Light, "Dark" => ThemeMode.Dark, _ => ThemeMode.System };

        StyleChoice style = Styles.FirstOrDefault(s => s.Key == Preferences.Current.Style) ?? Styles[0];
        if (style.AccentLight.Length > 0)
        {
            bool dark = IsDark;
            Color accent = StyleChoice.Parse(dark ? style.AccentDark : style.AccentLight);
            Color[] system = [SystemColors.AccentColor, SystemColors.AccentColorLight1, SystemColors.AccentColorLight2, SystemColors.AccentColorLight3, SystemColors.AccentColorDark1, SystemColors.AccentColorDark2, SystemColors.AccentColorDark3];
            // Основные кисти стандартной темы узнаём по имени, остальные (галочки, поля) — по цвету акцента Windows.
            foreach (object key in Brushes(app.Resources).ToList())
            {
                string name = key.ToString()!;

                if (name.Contains("TextOnAccentFillColor", StringComparison.Ordinal))
                {
                    if (name.Contains("Primary", StringComparison.Ordinal)) Put(key, dark ? Color.FromRgb(0x10, 0x12, 0x10) : Colors.White);
                }
                else if (name.StartsWith("AccentFillColor", StringComparison.Ordinal) && !name.Contains("Disabled", StringComparison.Ordinal))
                    Put(key, Color.FromArgb(name.Contains("Secondary", StringComparison.Ordinal) ? (byte)230 : name.Contains("Tertiary", StringComparison.Ordinal) ? (byte)204 : (byte)255, accent.R, accent.G, accent.B));
                else if (name.StartsWith("AccentTextFillColor", StringComparison.Ordinal) && !name.Contains("Disabled", StringComparison.Ordinal)) Put(key, accent);
                else if (app.TryFindResource(key) is SolidColorBrush b && system.Any(c => c.R == b.Color.R && c.G == b.Color.G && c.B == b.Color.B)) Put(key, Color.FromArgb(b.Color.A, accent.R, accent.G, accent.B));
            }
            // Второстепенный текст стандартной светлой темы на цветном фоне слишком бледный.
            if (!dark) Put("TextFillColorSecondaryBrush", Color.FromArgb(0xC4, 0, 0, 0));
            Put("PageBrush", StyleChoice.Parse(dark ? style.PageDark : style.PageLight));
        }
        foreach (Window w in app.Windows)
        {
            Dress(w);
        }

        if (_listening) return;
        _listening = true;
        SystemEvents.UserPreferenceChanged += (_, e) => { if (e.Category == UserPreferenceCategory.General) app.Dispatcher.BeginInvoke(Apply); };

        void Put(object key, Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            app.Resources[key] = brush;
            Overridden.Add(key);
        }
    }

    /// <summary>В стиле «Как в Windows» фон окна рисует сама система, в остальных — ровный тон стиля.</summary>
    public static void Dress(Window window)
    {
        if (Application.Current.Resources.Contains("PageBrush")) window.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "PageBrush");
        else window.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
        PaintCaption(window);
    }


    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint window, int attribute, ref uint value, int size);

    /// <summary>Заголовок окна в тон странице. Windows 10 этого не умеет и просто вернёт ошибку.</summary>
    static void PaintCaption(Window window)
    {
        nint handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (handle == 0) { window.SourceInitialized += (_, _) => PaintCaption(window); return; }
        uint color = Application.Current.Resources["PageBrush"] is SolidColorBrush b ? (uint)(b.Color.R | b.Color.G << 8 | b.Color.B << 16) : 0xFFFFFFFF;
        _ = DwmSetWindowAttribute(handle, 35, ref color, 4);
    }

    static HashSet<object> Brushes(ResourceDictionary root)
    {
        var found = new HashSet<object>();
        void Walk(ResourceDictionary d)
        {
            foreach (object key in d.Keys) if (key is string) found.Add(key);
            foreach (ResourceDictionary inner in d.MergedDictionaries) Walk(inner);
        }
        Walk(root);
        return found;
    }
}

/// <summary>Плавное появление. Отключается и в программе, и общей настройкой Windows «Эффекты анимации».</summary>
public static class Motion
{
    public static bool Enabled => Preferences.Current.Animations && SystemParameters.ClientAreaAnimation;

    static readonly IEasingFunction Ease = Frozen(new CubicEase { EasingMode = EasingMode.EaseOut });
    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    public static readonly DependencyProperty AppearProperty = DependencyProperty.RegisterAttached("Appear", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
    {
        if (d is FrameworkElement element && e.NewValue is true) element.IsVisibleChanged += (_, v) => { if (v.NewValue is true) Play(element); };
    }));
    public static bool GetAppear(DependencyObject d) => (bool)d.GetValue(AppearProperty);
    public static void SetAppear(DependencyObject d, bool value) => d.SetValue(AppearProperty, value);

    public static void Play(FrameworkElement element, double distance = 14, int delay = 0)
    {
        if (!Enabled) return;
        var shift = new TranslateTransform();
        element.RenderTransform = shift;
        element.BeginAnimation(UIElement.OpacityProperty, Make(0, 1, 220, delay));
        shift.BeginAnimation(TranslateTransform.YProperty, Make(distance, 0, 280, delay));
    }

    /// <summary>Значок результата: чуть вырастает и встаёт на место.</summary>
    public static void Pop(FrameworkElement element)
    {
        if (!Enabled) return;
        var scale = new ScaleTransform();
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = scale;
        DoubleAnimation grow = Make(0.4, 1, 420, 60);
        grow.EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    public static void Slide(TranslateTransform shift, double to)
    {
        if (!Enabled) { shift.BeginAnimation(TranslateTransform.YProperty, null); shift.Y = to; return; }
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(260)) { EasingFunction = Ease });
    }

    public static void Glide(UIElement element, DependencyProperty property, double to)
    {
        if (!Enabled || to < (double)element.GetValue(property)) { element.BeginAnimation(property, null); element.SetValue(property, to); return; }
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(320));
        // Тридцати кадров хватает, а ядра нужны распаковке.
        Timeline.SetDesiredFrameRate(a, 30);
        element.BeginAnimation(property, a);
    }

    static DoubleAnimation Make(double from, double to, int time, int delay) => new(from, to, TimeSpan.FromMilliseconds(time))
    {
        EasingFunction = Ease, FillBehavior = FillBehavior.Stop, BeginTime = TimeSpan.FromMilliseconds(delay),
    };
}
