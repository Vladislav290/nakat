using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using Nakat.Core.Common;
using Nakat.Core.Deploy;
using Nakat.Core.Disks;
using Nakat.Core.Flash;
using Nakat.Core.Wim;

namespace Nakat.App;

public enum AppMode { Flash, Install, Reinstall }
public enum AppPage { Flash, Install, Reinstall, Settings }
public sealed class LanguageChoice(string code, string name) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
    public string Code => code;
    public string Name => name;
    public bool IsSelected => Loc.Code == code;
    public override string ToString() => Name;
}
public enum OldWindows { Keep, Wipe, Upgrade }
/// <summary>Какой будет новая Windows: обычной, облегчённой или с плейбуком AME.</summary>
public enum WindowsKind { Plain, Light, Playbook }
public enum AppView { Form, Working, Result }
public enum ResultKind { Done, Failed, ReadyToReboot }

public sealed record Suggestion(string Path, string Text)
{
    public override string ToString() => Text;
}

/// <summary>Строка списка дисков.</summary>
public sealed class DiskItem(DiskInfo disk, string? blocked)
{
    /// <summary>Так строку называет экранный диктор.</summary>
    public override string ToString() => $"{Name}, {Size}, {Info}";

    public DiskInfo Disk => disk;
    public bool CanSelect => blocked is null;
    public string Name => disk.Model;
    public string Size => Format.Size(disk.Size);
    public string Glyph => disk.IsExternal ? "\uE88E" : "\uEDA2";

    public string Volumes
    {
        get
        {
            var named = disk.Volumes.Where(v => v.Letter.Length > 0).Select(v => v.Label.Length > 0 ? $"{v.Letter} {v.Label}" : v.Letter).ToList();
            return named.Count > 0 ? string.Join(", ", named) : T("без букв");
        }
    }

    public string Info
    {
        get
        {
            var parts = new List<string> { disk.BusName, Volumes };
            if (disk.UsedBytes > 0) parts.Add(F($"занято {Format.Size(disk.UsedBytes)}"));
            if (blocked is not null) parts.Add(blocked);
            return string.Join(" · ", parts);
        }
    }
}

public sealed class StepItem(string title, int state)
{
    public string Title => title;
    public string Glyph => state switch { 0 => "\uEA3A", 1 => "\uE76C", _ => "\uE73E" };
    public FontWeight Weight => state == 1 ? FontWeights.SemiBold : FontWeights.Normal;
    public double Opacity => state == 0 ? 0.55 : 1;
}

public static class Format
{
    public static string Size(long bytes) => bytes >= 1_000_000_000_000 ? F($"{bytes / 1e12:0.#} ТБ") : bytes >= 1_000_000_000 ? F($"{bytes / 1e9:0.#} ГБ") : F($"{bytes / 1e6:0} МБ");
    public static string Speed(double bytes) => F($"{bytes / 1e6:0} МБ/с");
    public static string Time(TimeSpan t) => t.TotalHours >= 1 ? F($"{(int)t.TotalHours} ч {t.Minutes} мин") : t.TotalMinutes >= 1 ? F($"{t.Minutes} мин {t.Seconds:00} с") : F($"{Math.Max(1, (int)t.TotalSeconds)} с");

    public static string Plural(long n, string one, string few, string many)
    {
        if (Code != "ru") return $"{n} {(n == 1 ? one : many)}";
        long a = n % 100, b = n % 10;
        return $"{n} {(a is >= 11 and <= 14 ? many : b == 1 ? one : b is >= 2 and <= 4 ? few : many)}";
    }
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    void Raise([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    /// <summary>Форма маленькая, поэтому после любой правки обновляем её целиком.</summary>
    void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));

    bool Set<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        RaiseAll();
        return true;
    }

    readonly StringBuilder _log = new();

    public MainViewModel()
    {
        Preferences p = Preferences.Current;
        _verify = p.Verify; _copyDrivers = p.CopyDrivers; _skipQuestions = p.SkipQuestions; _useRegional = p.UseRegional;
        _autoLogon = p.AutoLogon; _kind = p.Light ? WindowsKind.Light : WindowsKind.Plain; _computerName = p.ComputerName;
        // По умолчанию — то же имя, что и сейчас: тогда после установки сразу откроется рабочий стол.
        _userName = p.UserName ?? (AnswerFile.ValidateUserName(Environment.UserName) is null ? Environment.UserName : "");
        Playbook = new PlaybookViewModel(RaiseAll);
        Loc.Changed += () => { RefreshChoices(); Playbook.OptionChanged(); };
        Regional = ReadRegional();
        FirmwareIsUefi = Firmware.IsUefi;
        CurrentEdition = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID", "") as string ?? "";
        _scheme = Schemes[0];
    }

    static RegionalSettings? ReadRegional()
    {
        try { return RegionalSettings.Current(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    // ------------------------------------------------ Режим

    AppMode _mode = AppMode.Flash;
    public AppMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            _mode = value;
            // Диск, выбранный для флешки, не должен сам стать диском для установки.
            _disk = null;
            _scheme = Schemes[0];
            PickEdition();
            RefreshDisks();
            // Список меняется вместе с режимом, и поле со списком сбрасывает выбор. Возвращаем его после списка.
            Raise(nameof(Schemes));
            Raise(nameof(Scheme));
        }
    }

    /// <summary>Сменился раздел меню: окно показывает его плавно.</summary>
    public event Action? PageChanged;

    AppPage _page = AppPage.Flash;
    public AppPage Page
    {
        get => _page;
        set
        {
            if (_page == value) return;
            _page = value;
            if (value != AppPage.Settings) Mode = (AppMode)value;
            RaiseAll();
            PageChanged?.Invoke();
        }
    }

    public bool FirmwareIsUefi { get; }
    public string CurrentEdition { get; }
    public RegionalSettings? Regional { get; }
    public bool IsFlash => Mode == AppMode.Flash;
    public bool IsReinstall => Mode == AppMode.Reinstall;
    public bool NeedsDisk => Mode != AppMode.Reinstall;
    // ------------------------------------------------ Настройки программы

    public string ProductText => F($"Накат {AppInfo.Version}");
    public string DeveloperText => F($"Разработчик: {AppInfo.Developer}");
    public string Repository => AppInfo.Repository;
    public string IssuesLink => AppInfo.Repository + "/issues";
    public bool HasRepository => AppInfo.Repository.Length > 0;
    public IReadOnlyList<LanguageChoice> Languages { get; } = [.. Loc.Languages.Select(l => new LanguageChoice(l.Code, l.Name))];
    public IReadOnlyList<StyleChoice> StyleChoices => Look.Styles;
    public string Theme { get => Preferences.Current.Theme; set { if (Theme == value) return; Preferences.Current.Theme = value; ApplyLook(); } }
    public bool Animations { get => Preferences.Current.Animations; set { Preferences.Current.Animations = value; Preferences.Current.Save(); RaiseAll(); } }

    public void UseStyle(string key) { if (Preferences.Current.Style == key) return; Preferences.Current.Style = key; ApplyLook(); }

    void RefreshChoices()
    {
        foreach (LanguageChoice l in Languages) l.Refresh();
        foreach (StyleChoice s in StyleChoices) s.Refresh();
    }

    void ApplyLook()
    {
        Look.Apply();
        Preferences.Current.Save();
        RefreshChoices();
        RaiseAll();
    }

    public static void UseLanguage(string code)
    {
        if (code == Code) return;
        Preferences.Current.Language = code;
        Loc.Use(code);
        Preferences.Current.Save();
    }

    /// <summary>Запомнить выбор для следующего раза. Пароль, обход проверок и deGDID каждый раз выбираются заново.</summary>
    public void Remember()
    {
        Preferences p = Preferences.Current;
        p.Verify = Verify; p.CopyDrivers = CopyDrivers; p.SkipQuestions = SkipQuestions; p.UseRegional = UseRegional;
        p.AutoLogon = AutoLogon; p.Light = Kind == WindowsKind.Light; p.ComputerName = ComputerName; p.UserName = UserName;
        p.Save();
    }

    public string Heading => Mode switch
    {
        AppMode.Flash => T("Загрузочная флешка"),
        AppMode.Install => T("Установка на другой диск"),
        _ => T("Переустановка на этом диске"),
    };

    public string Lead => Mode switch
    {
        AppMode.Flash => T("Образ пишется на флешку одним непрерывным потоком, без временных файлов."),
        AppMode.Install => T("Windows распакуется на выбранный диск прямо сейчас, пока вы работаете. Флешка и перезагрузка не нужны."),
        _ => T("Компьютер перезагрузится, старая Windows уступит место новой. Если что-то пойдёт не так, старая вернётся сама."),
    };

    // ------------------------------------------------ Образ

    WindowsImage? _image;
    bool _loading;
    string _imageError = "";

    public WindowsImage? Image => _image;
    public bool HasImage => _image is not null;
    public bool HasImageError => _imageError.Length > 0;
    public string ImageError => _imageError;
    public string PickText => HasImage ? T("Другой файл") : T("Выбрать ISO");
    public string ImageTitle => _loading ? T("Читаю образ…") : _image?.Title ?? T("Файл не выбран");

    public string ImageInfo
    {
        get
        {
            if (_loading) return "";
            if (_image is null) return T("Перетащите ISO в окно или выберите файл.");
            string info = $"{Path.GetFileName(_image.Iso.Path)} · {Format.Size(_image.Iso.Length)}";
            return _image.IsWindows ? $"{info} · {Format.Plural(_image.Editions.Count, T("редакция"), T("редакции"), T("редакций"))}" : info;
        }
    }

    public ObservableCollection<Suggestion> Suggestions { get; } = [];

    public void FindSuggestions()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string downloads = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders", "{374DE290-123F-4565-9164-39C4925E467B}", null) as string ?? Path.Combine(profile, "Downloads");
        var found = new List<FileInfo>();
        foreach (string folder in new[] { downloads, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) }.Distinct())
            try { if (Directory.Exists(folder)) found.AddRange(new DirectoryInfo(folder).EnumerateFiles("*.iso")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Suggestions.Clear();
        foreach (FileInfo f in found.Where(f => f.Length > 50 << 20).OrderByDescending(f => f.LastWriteTime).Take(3))
            Suggestions.Add(new Suggestion(f.FullName, F($"Найден {f.Name}, {Format.Size(f.Length)}")));
    }

    public async Task LoadImage(string path)
    {
        _loading = true;
        _imageError = "";
        _image?.Dispose();
        _image = null;
        RaiseAll();
        try { _image = await Task.Run(() => WindowsImage.Open(path)); }
        catch (Exception e) { _imageError = e.Message; }
        _loading = false;
        PickEdition();
        RefreshDisks();
        RaiseAll();
    }

    // ------------------------------------------------ Редакция

    WimImageInfo? _edition;
    public IReadOnlyList<WimImageInfo> Editions => _image?.Editions ?? [];
    public WimImageInfo? Edition { get => _edition; set { if (value is not null || Editions.Count == 0) Set(ref _edition, value); } }
    public bool ShowEditions => Editions.Count > 0 && !(IsReinstall && OldMode == OldWindows.Upgrade);
    public bool ShowEditionList => !IsFlash || PresetEdition;
    public bool PresetEdition { get => _presetEdition; set => Set(ref _presetEdition, value); }

    public string EditionHint => IsFlash ? (PresetEdition ? T("Установщик не спросит редакцию и ключ.") : T("Редакцию спросит установщик Microsoft.")) : _edition is null ? "" : _edition.Edition == CurrentEdition
        ? T("Совпадает с вашей текущей редакцией: цифровая лицензия этого компьютера подойдёт.")
        : T("Сейчас на компьютере другая редакция. Для этой может понадобиться свой ключ.");

    void PickEdition() => _edition = Editions.FirstOrDefault(e => e.Edition == CurrentEdition) ?? Editions.FirstOrDefault(e => e.Edition == "Professional") ?? Editions.FirstOrDefault();

    // ------------------------------------------------ Диски

    DiskItem? _disk;
    bool _showInternal;

    public ObservableCollection<DiskItem> Disks { get; } = [];
    public DiskItem? Disk { get => _disk; set => Set(ref _disk, value); }
    public bool ShowInternal { get => _showInternal; set { if (Set(ref _showInternal, value)) RefreshDisks(); } }
    public bool NoDisks => Disks.Count == 0;
    public string DiskSection => IsFlash ? T("Флешка") : T("Диск");
    public string NoDisksText => IsFlash ? T("Флешка не найдена. Вставьте её, список обновится сам.") : T("Другой диск не найден. Подключите его, список обновится сам.");

    public void RefreshDisks()
    {
        string? selected = _disk?.Disk.Fingerprint;
        int isoDisk = -1;
        if (_image is not null) try { isoDisk = DiskService.VolumeOf(_image.Iso.Path)?.Disk ?? -1; } catch (IOException) { }
        long need = _image is null ? 0 : IsFlash ? FlashPlanner.RequiredBytes(_image.Iso, _image.FlashMode) : Partitioner.MinimumDiskSize;

        Disks.Clear();
        foreach (DiskInfo d in DiskService.GetDisks())
        {
            // В режиме флешки внутренние диски по умолчанию не показываем совсем: меньше шансов ошибиться.
            if (IsFlash && !d.IsExternal && !ShowInternal) continue;
            string? blocked = d.BlockReason ?? (d.Number == isoDisk ? T("на нём лежит этот ISO") : d.Size < need ? F($"мало места, нужно {Format.Size(need)}") : null);
            Disks.Add(new DiskItem(d, blocked));
        }
        _disk = Disks.FirstOrDefault(d => d.CanSelect && d.Disk.Fingerprint == selected);
        // Сами выбираем только единственную подходящую флешку. Внутренний диск человек выбирает осознанно.
        if (_disk is null && IsFlash && Disks.Count(d => d.CanSelect) == 1 && Disks.First(d => d.CanSelect).Disk.IsExternal) _disk = Disks.First(d => d.CanSelect);
        RaiseAll();
    }

    // ------------------------------------------------ Настройки

    OldWindows _oldMode = OldWindows.Keep;
    bool _verify = true, _copyDrivers = true, _bypass, _skipQuestions = true, _useRegional = true;
    bool _presetEdition, _autoLogon, _degdid;
    WindowsKind _kind;
    string _userName, _computerName, _password = "", _scheme;
    readonly Compatibility _compatibility = Compatibility.Current();

    public OldWindows OldMode { get => _oldMode; set => Set(ref _oldMode, value); }
    public bool Verify { get => _verify; set => Set(ref _verify, value); }
    public bool CopyDrivers { get => _copyDrivers; set => Set(ref _copyDrivers, value); }
    public bool Bypass { get => _bypass; set => Set(ref _bypass, value); }
    public bool SkipQuestions { get => _skipQuestions; set => Set(ref _skipQuestions, value); }
    public bool UseRegional { get => _useRegional; set => Set(ref _useRegional, value); }
    public string UserName { get => _userName; set => Set(ref _userName, value); }
    public string Password { get => _password; set => Set(ref _password, value); }
    public string ComputerName { get => _computerName; set => Set(ref _computerName, value); }
    public bool AutoLogon { get => _autoLogon; set => Set(ref _autoLogon, value); }
    public WindowsKind Kind { get => _kind; set => Set(ref _kind, value); }
    public PlaybookViewModel Playbook { get; }
    public bool UsesPlaybook => ShowFirstRun && Kind == WindowsKind.Playbook;
    string? PlaybookProblem => !UsesPlaybook ? null : Playbook.Problem(_image!.Editions[0].Version.Build, _image.Editions[0].Architecture, HasUserName);
    public bool Degdid { get => _degdid; set => Set(ref _degdid, value); }
    public bool HasUserName => _userName.Length > 0;
    public bool CanDegdid => HasUserName;
    public string DegdidText => CanDegdid
        ? T("После первого входа сотрёт номер, который Microsoft выдаёт каждой установке, и закроет адреса для нового. Вход в аккаунт Microsoft, Store, Xbox и OneDrive перестанут работать.")
        : T("Нужен локальный пользователь: впишите имя ниже.");

    bool Windows => _image?.IsWindows == true;
    public bool ShowSettings => HasImage && (IsFlash || Windows);
    public bool ShowDrivers => !IsFlash && Windows && !(IsReinstall && OldMode == OldWindows.Upgrade);
    public bool ShowRequirements => Windows && _image!.NeedsRequirementBypass;
    public string BypassText => IsFlash ? T("Для компьютеров, на которые Windows 11 не хочет ставиться. Microsoft не обещает для них обновлений.") : T("При обновлении может не сработать: Microsoft постепенно закрывает этот способ. Чистая установка надёжнее.");
    bool CannotRun => Windows && !IsFlash && _compatibility.CannotRun(_image!.Editions[0].Version.Build);

    public string CompatibilityText
    {
        get
        {
            if (!ShowRequirements) return "";
            if (_compatibility.CannotRun(_image!.Editions[0].Version.Build)) return T("Процессор этого компьютера не знает команд SSE4.2 и POPCNT. Эта Windows на нём не запустится, обход не поможет.");
            IReadOnlyList<string> missing = _compatibility.Missing();
            string here = missing.Count == 0 ? T("Этот компьютер подходит: TPM 2.0, UEFI, память и ядра в порядке. Модель процессора не проверялась.") : F($"Этому компьютеру не хватает: {string.Join(", ", missing)}.");
            return ShowBypass ? here : T("«Накат» распаковывает Windows сам, без установщика Microsoft, поэтому проверка требований здесь не мешает. ") + here;
        }
    }

    public bool ShowBypass => Windows && _image!.NeedsRequirementBypass && (IsFlash || (IsReinstall && OldMode == OldWindows.Upgrade));
    public bool ShowFirstRun => Windows && !(IsReinstall && OldMode == OldWindows.Upgrade);
    public bool ShowScheme => HasImage && !IsReinstall && (!IsFlash || _image!.FlashMode == FlashMode.WindowsFiles);
    public string RegionalText => Regional is null ? T("Не удалось прочитать настройки этого компьютера.") : $"{Regional.UserLocale}, {Regional.TimeZone}";
    public string? UserNameError => AnswerFile.ValidateUserName(_userName);
    public string? InputError => UserNameError ?? AnswerFile.ValidatePassword(_password) ?? AnswerFile.ValidateComputerName(_computerName);
    public string UserNameHint => InputError ?? (_userName.Length == 0 ? T("Если не вписать имя, Windows спросит его и учётную запись Microsoft сама.")
        : _password.Length == 0 ? T("Администратор без пароля и без аккаунта Microsoft. Пароль можно задать потом в «Параметрах».")
        : IsFlash ? T("Пароль будет лежать на флешке почти открыто. Не отдавайте её никому, а после установки сотрите.") : T("Администратор с паролем, без аккаунта Microsoft."));

    const string Universal = "На любых компьютерах (UEFI и старый BIOS)", UefiOnly = "Только UEFI, разметка GPT", InstallUefi = "Современный компьютер (UEFI, GPT)", InstallBios = "Старый компьютер (BIOS, MBR)";
    static readonly string[] FlashSchemes = [Universal, UefiOnly], UefiFirst = [InstallUefi, InstallBios], BiosFirst = [InstallBios, InstallUefi];
    public IReadOnlyList<string> Schemes => IsFlash ? FlashSchemes : FirmwareIsUefi ? UefiFirst : BiosFirst;
    public string Scheme { get => _scheme; set { if (value is not null) Set(ref _scheme, value); } }

    public SetupOptions BuildSetup() => new()
    {
        UserName = ShowFirstRun ? _userName : "",
        SkipQuestions = ShowFirstRun && SkipQuestions,
        BypassRequirements = ShowBypass && Bypass,
        Regional = ShowFirstRun && UseRegional ? Regional : null,
        Password = ShowFirstRun && HasUserName ? _password : "",
        AutoLogon = ShowFirstRun && HasUserName && AutoLogon,
        ComputerName = ShowFirstRun ? _computerName : "",
        Light = ShowFirstRun && Kind == WindowsKind.Light,
        Playbook = UsesPlaybook && Playbook.HasFile ? Playbook.ToSetup() : null,
        Degdid = ShowFirstRun && CanDegdid && Degdid,
        PresetImage = IsFlash && ShowFirstRun && PresetEdition ? _edition?.Index ?? 0 : 0,
    };

    public FlashTable FlashTable => Scheme == UefiOnly ? FlashTable.Gpt : FlashTable.Mbr;
    public bool InstallAsUefi => Scheme == InstallUefi;

    // ------------------------------------------------ Что сейчас случится

    public string StartText => Mode switch { AppMode.Flash => T("Записать флешку"), AppMode.Install => T("Установить"), _ => OldMode == OldWindows.Upgrade ? T("Открыть установщик") : T("Переустановить") };

    public string Consequence
    {
        get
        {
            if (_loading) return T("Читаю образ…");
            if (_image is null) return T("Сначала выберите ISO.");
            if (Mode != AppMode.Flash && !Windows) return T("В этом ISO нет Windows. Его можно только записать на флешку.");
            if (InputError is { } e && ShowFirstRun) return e;
            if (PlaybookProblem is { } problem) return problem;
            if (CannotRun) return T("Процессор этого компьютера не запустит эту Windows. Возьмите Windows 10 или более старую Windows 11.");
            if (NeedsDisk)
            {
                if (_disk is null) return IsFlash ? T("Выберите флешку.") : T("Выберите диск, на который ставить Windows.");
                string used = _disk.Disk.UsedBytes > 0 ? F($", занято {Format.Size(_disk.Disk.UsedBytes)}") : "";
                return F($"Всё на диске «{_disk.Name}» ({_disk.Volumes}{used}) будет стёрто.");
            }
            return OldMode switch
            {
                OldWindows.Keep => T("Программы придётся поставить заново, файлы останутся в Windows.old."),
                OldWindows.Wipe => T("Все программы и файлы на системном диске будут удалены."),
                _ => T("Программы и файлы останутся на местах."),
            };
        }
    }

    public bool CanStart => !_loading && HasImage && (IsFlash || Windows) && (!NeedsDisk || _disk is { CanSelect: true })
        && !CannotRun && (!ShowFirstRun || InputError is null) && PlaybookProblem is null && (!ShowEditions || _edition is not null);

    // ------------------------------------------------ Работа

    AppView _view = AppView.Form;
    public AppView View { get => _view; set => Set(ref _view, value); }
    public bool IsIdle => View == AppView.Form;
    public bool IsForm => IsIdle && Page != AppPage.Settings;
    public bool IsSettings => IsIdle && Page == AppPage.Settings;
    public bool IsWorking => View == AppView.Working;
    public bool IsResult => View == AppView.Result;

    public string JobTitle { get; private set; } = "";
    public string JobTarget { get; private set; } = "";
    public string WorkNote { get; private set; } = "";
    public double Fraction { get; private set; }
    public double VerifyFraction { get; private set; }
    public string PercentText { get; private set; } = "0 %";
    public string SpeedText { get; private set; } = "";
    public string LeftText { get; private set; } = "";
    public string Detail { get; private set; } = "";
    public string CoresText => F($"Загрузка процессора, {Format.Plural(Environment.ProcessorCount, T("ядро"), T("ядра"), T("ядер"))}");
    public IReadOnlyList<StepItem> Steps { get; private set; } = [];
    public bool CanCancel { get; private set; } = true;
    public string CancelText => CanCancel ? T("Отменить") : T("Останавливаю…");
    public string LogText => _log.ToString();

    IReadOnlyList<string> _stepTitles = [];
    int _stepShown = -2;

    public void StartWork(string title, string target, string note, IReadOnlyList<string> steps)
    {
        JobTitle = title;
        JobTarget = target;
        WorkNote = note;
        _stepTitles = steps;
        _stepShown = -2;
        Fraction = VerifyFraction = 0;
        PercentText = "0 %";
        SpeedText = LeftText = Detail = "";
        CanCancel = true;
        _log.Clear();
        ShowStep(-1);
        View = AppView.Working;
        RaiseAll();
    }

    void ShowStep(int step)
    {
        if (step == _stepShown) return;
        _stepShown = step;
        Steps = [.. _stepTitles.Select((t, i) => new StepItem(t, i < step ? 2 : i == step ? 1 : 0))];
        Raise(nameof(Steps));
    }

    public void ShowProgress(JobProgress p)
    {
        ShowStep(p.Step);
        Publish(p.Overall, 0, p.BytesPerSecond, p.Left, p.Detail);
    }

    /// <summary>Флешка: запись заполняет карту, проверка перекрашивает её вторым проходом.</summary>
    public void ShowProgress(FlashProgress p)
    {
        bool checking = p.Checking;
        ShowStep(checking ? 1 : 0);
        double part = (double)p.Done / Math.Max(1, p.Total);
        TimeSpan? left = p.BytesPerSecond > 1e5 ? TimeSpan.FromSeconds((p.Total - p.Done) / p.BytesPerSecond) : null;
        Publish(checking ? 1 : part, checking ? part : 0, p.BytesPerSecond, left, F($"{(checking ? T("Проверено") : T("Записано"))} {Format.Size(p.Done)} из {Format.Size(p.Total)}"), part);
    }

    void Publish(double fraction, double verified, double speed, TimeSpan? left, string detail, double? percent = null)
    {
        Fraction = fraction;
        VerifyFraction = verified;
        PercentText = $"{Math.Floor((percent ?? fraction) * 100):0} %";
        SpeedText = speed > 5e5 ? Format.Speed(speed) : "";
        LeftText = left is { TotalSeconds: > 1 } l ? T("осталось ") + Format.Time(l) : "";
        Detail = detail;
        foreach (string n in new[] { nameof(Fraction), nameof(VerifyFraction), nameof(PercentText), nameof(SpeedText), nameof(LeftText), nameof(Detail) }) Raise(n);
    }

    public void AddLog(string line)
    {
        _log.AppendLine(line);
        Raise(nameof(LogText));
    }

    public void Cancelling()
    {
        CanCancel = false;
        Raise(nameof(CanCancel));
        Raise(nameof(CancelText));
    }

    // ------------------------------------------------ Итог

    public ResultKind Result { get; private set; }
    public string ResultTitle { get; private set; } = "";
    public string ResultText { get; private set; } = "";
    public string ResultAction { get; private set; } = "";
    public bool ShowBack => Result == ResultKind.ReadyToReboot || (Result == ResultKind.Done && !IsFlash);
    public string ResultGlyph => Result == ResultKind.Failed ? "\uE783" : "\uE73E";
    public Brush? ResultBrush => Application.Current.TryFindResource(Result == ResultKind.Failed ? "SystemFillColorCriticalBrush" : "SystemFillColorSuccessBrush") as Brush;

    public void ShowResult(ResultKind kind, string title, string text, string action)
    {
        Result = kind;
        ResultTitle = title;
        ResultText = text;
        ResultAction = action;
        View = AppView.Result;
        RaiseAll();
    }
}
