using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Nakat.Core.Common;
using Nakat.Core.Deploy;
using Nakat.Core.Disks;
using Nakat.Core.Flash;

namespace Nakat.App;

public sealed class HideConverter : IValueConverter
{
    public object Convert(object? value, Type type, object? parameter, CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object? value, Type type, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Переключатель ↔ значение перечисления.</summary>
public sealed class EqualsConverter : IValueConverter
{
    public object Convert(object? value, Type type, object? parameter, CultureInfo culture) => value?.ToString() == parameter as string;
    public object ConvertBack(object? value, Type type, object? parameter, CultureInfo culture) => value is not true ? Binding.DoNothing
        : type == typeof(bool) ? bool.Parse((string)parameter!) : type.IsEnum ? Enum.Parse(type, (string)parameter!) : parameter!;
}

public partial class MainWindow : Window
{
    readonly MainViewModel _vm = new();
    readonly DispatcherTimer _deviceTimer;
    CancellationTokenSource? _cancel;
    Action? _resultAction;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        // Подключение диска — это пачка событий. Обновляем список один раз, когда она закончится.
        _deviceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _deviceTimer.Tick += (_, _) => { _deviceTimer.Stop(); if (_vm.IsForm) _vm.RefreshDisks(); };
        Look.Dress(this);
        Loaded += (_, _) => { _vm.FindSuggestions(); _vm.RefreshDisks(); MoveMark(false); };
        // Строка «Настройки» прижата к низу окна: её место известно только после раскладки.
        SizeChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => MoveMark(false));
        _vm.PageChanged += () =>
        {
            MoveMark(true);
            if (!_vm.IsForm) return;
            FormScroll.ScrollToTop();
            Motion.Play(FormBody);
        };
        Loc.Changed += () => { _vm.FindSuggestions(); _vm.RefreshDisks(); };
        ResultIcon.IsVisibleChanged += (_, e) => { if (e.NewValue is true) Motion.Pop(ResultIcon); };
    }

    internal MainViewModel Model => _vm;

    void MoveMark(bool smooth)
    {
        FrameworkElement tab = _vm.Page switch { AppPage.Flash => FlashTab, AppPage.Install => InstallTab, AppPage.Reinstall => ReinstallTab, _ => SettingsTab };
        if (!tab.IsLoaded) return;
        double y = tab.TranslatePoint(new Point(0, tab.ActualHeight / 2), NavLayer).Y - NavMark.Height / 2;
        if (smooth) Motion.Slide(NavShift, y);
        else { NavShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null); NavShift.Y = y; }
    }

    void OnPassword(object sender, RoutedEventArgs e) => _vm.Password = PasswordInput.Password;
    void OnLanguage(object sender, RoutedEventArgs e) => MainViewModel.UseLanguage((string)((FrameworkElement)sender).Tag);
    void OnStyle(object sender, RoutedEventArgs e) => _vm.UseStyle((string)((FrameworkElement)sender).Tag);

    /// <summary>Программа работает от администратора. Ссылки и журнал открывает Проводник, то есть с обычными правами.</summary>
    static void OpenOutside(string target) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = false })?.Dispose();
    void OnLink(object sender, RoutedEventArgs e) => OpenOutside((string)((FrameworkElement)sender).Tag);
    void OnOpenLog(object sender, RoutedEventArgs e) => OpenOutside(AppLog.Ready());

    // ------------------------------------------------ Окно: перетаскивание файла и новые диски

    const int WM_DROPFILES = 0x0233, WM_DEVICECHANGE = 0x0219, WM_COPYGLOBALDATA = 0x0049;

    [DllImport("user32.dll")] static extern bool ChangeWindowMessageFilterEx(nint window, uint message, uint action, nint info);
    [DllImport("shell32.dll")] static extern void DragAcceptFiles(nint window, bool accept);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern uint DragQueryFile(nint drop, uint index, char[]? path, int length);
    [DllImport("shell32.dll")] static extern void DragFinish(nint drop);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Программа работает от администратора, а Проводник — нет. Обычное перетаскивание между ними Windows блокирует,
        // поэтому принимаем файл старым сообщением и явно его разрешаем.
        nint handle = new WindowInteropHelper(this).Handle;
        foreach (uint message in new uint[] { WM_DROPFILES, 0x004A, WM_COPYGLOBALDATA }) ChangeWindowMessageFilterEx(handle, message, 1, 0);
        DragAcceptFiles(handle, true);
        HwndSource.FromHwnd(handle)!.AddHook(Hook);
    }

    nint Hook(nint window, int message, nint w, nint l, ref bool handled)
    {
        if (message == WM_DEVICECHANGE) { _deviceTimer.Stop(); _deviceTimer.Start(); }
        else if (message == WM_DROPFILES)
        {
            uint length = DragQueryFile(w, 0, null, 0);
            var path = new char[length + 1];
            _ = DragQueryFile(w, 0, path, path.Length);
            DragFinish(w);
            handled = true;
            string file = new(path, 0, (int)length);
            if (!_vm.IsForm) return 0;
            if (!file.EndsWith(".apbx", StringComparison.OrdinalIgnoreCase)) _ = _vm.LoadImage(file);
            else { _vm.Kind = WindowsKind.Playbook; _ = _vm.Playbook.Load(file); }
        }
        return 0;
    }

    /// <summary>Список дисков не прокручивается сам, колесо должно двигать страницу.</summary>
    void OnListWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        ((UIElement)((FrameworkElement)sender).Parent).RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
    }

    void OnLogChanged(object sender, TextChangedEventArgs e) => ((TextBox)sender).ScrollToEnd();

    async void OnPickIso(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = T("Выберите образ"), Filter = T("Образы дисков (*.iso;*.img)|*.iso;*.img|Все файлы|*.*") };
        if (dialog.ShowDialog(this) == true) await _vm.LoadImage(dialog.FileName);
    }

    async void OnPickPlaybook(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = T("Выберите плейбук"), Filter = T("Плейбуки AME (*.apbx)|*.apbx|Все файлы|*.*") };
        if (dialog.ShowDialog(this) == true) await _vm.Playbook.Load(dialog.FileName);
    }

    async void OnDownloadFsos(object sender, RoutedEventArgs e) => await _vm.Playbook.DownloadFsos();
    async void OnDownloadEngine(object sender, RoutedEventArgs e) => await _vm.Playbook.DownloadEngine();

    /// <summary>Распаковка плейбука занимает до полуминуты, поэтому идёт уже внутри работы.</summary>
    AgentFiles? PreparePlaybook(Playbook? playbook)
    {
        if (playbook is null) return null;
        Log(F($"Готовлю плейбук {playbook.Name} {playbook.Version}"));
        return PlaybookPayload.Create(playbook);
    }

    Playbook? ChosenPlaybook => _vm.UsesPlaybook ? _vm.Playbook.File : null;

    async void OnSuggestion(object sender, RoutedEventArgs e) => await _vm.LoadImage((string)((Button)sender).Tag);

    // ------------------------------------------------ Запуск

    async void OnStart(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanStart) return;
        _vm.Remember();
        switch (_vm.Mode)
        {
            case AppMode.Flash: await StartFlash(); break;
            case AppMode.Install: await StartInstall(); break;
            default:
                if (_vm.OldMode == OldWindows.Upgrade) await StartUpgrade(); else await StartReinstall();
                break;
        }
    }

    bool Confirm(string title, string text, IEnumerable<string> items, string check, string action) =>
        new ConfirmWindow(title, text, items, check, action) { Owner = this }.ShowDialog() == true;

    static IEnumerable<string> Contents(DiskInfo d) => d.Volumes.Count == 0
        ? [F($"{d.Model}, {Format.Size(d.Size)}: разделов нет")]
        : d.Volumes.Select(v => F($"{(v.Letter.Length > 0 ? v.Letter : T("Раздел без буквы"))}{(v.Label.Length > 0 ? $" «{v.Label}»" : "")}, занято {Format.Size(Math.Max(0, v.Size - v.Free))} из {Format.Size(v.Size)}"));

    async Task StartFlash()
    {
        DiskInfo disk = _vm.Disk!.Disk;
        WindowsImage image = _vm.Image!;
        if (!Confirm(T("Стереть и записать?"), F($"На диске «{disk.Model}» ({Format.Size(disk.Size)}) пропадёт всё:"), Contents(disk),
            disk.IsExternal ? "" : T("Это внутренний диск, и я понимаю, что все данные на нём пропадут"), T("Стереть и записать"))) return;

        bool verify = _vm.Verify;
        Playbook? playbook = ChosenPlaybook;
        var options = new FlashOptions { Table = _vm.FlashTable, Label = image.IsWindows ? LabelOf(image) : "", AnswerFile = image.IsWindows ? AnswerFile.Build(_vm.BuildSetup(), image.Editions[0].Architecture, image.Editions[0].Language, true) : null };
        string source = image.Iso.Path;
        FlashPlan? plan = null;
        FlashResult? result = null;
        string letter = "";
        _vm.StartWork(T("Записываю флешку"), $"{image.Title} → {disk.Model}", T("Не вынимайте флешку."), verify ? [T("Запись"), T("Проверка"), T("Завершение")] : [T("Запись"), T("Завершение")]);
        await RunJob(ct =>
        {
            DiskInfo now = DiskService.Revalidate(disk, source);
            using AgentFiles? payload = PreparePlaybook(playbook);
            plan = FlashPlanner.Create(image.Iso, image.FlashMode, now.Size, now.SectorSize, options with { Payload = payload?.Folder });
            Log(F($"{plan.Summary}; записать {Format.Size(plan.Image.BytesToWrite)}"));
            result = new FlashWriter(plan.Image, p => Post(() => _vm.ShowProgress(p))).WriteToDisk(now, verify, ct);
            Log(F($"Записано за {result.WriteTime.TotalSeconds:F0} с, {Format.Speed(result.WriteSpeed)}; проверка {result.VerifyTime.TotalSeconds:F0} с"));
            if (plan.Partitions.Count == 0) return;
            VolumeInfo volume = DiskService.WaitForVolume(now.Number, plan.Partitions[0].Offset, TimeSpan.FromSeconds(20), ct);
            letter = DiskService.AssignLetter(volume, "DEFGHIJKLMNOPQRSTUVWXYZ");
            if (!plan.WantsBiosBootCode) return;
            // Загрузчик старого BIOS ставит штатная программа Microsoft. Для UEFI он не нужен, поэтому сбой здесь не отменяет флешку.
            SystemTool.Result boot = SystemTool.Run("bootsect.exe", ["/nt60", letter, "/mbr", "/force"], ct: ct);
            Log(F($"bootsect: код {boot.ExitCode}"));
        }, () =>
        {
            string speed = F($"{Format.Size(result!.Bytes)} записано за {Format.Time(result.WriteTime)}, в среднем {Format.Speed(result.WriteSpeed)}.");
            _vm.ShowResult(ResultKind.Done, T("Флешка готова"),
                speed + (verify ? T(" Каждый блок прочитан обратно и совпал.") : "") + T("\n\nЧтобы загрузиться с неё, вставьте флешку, включите компьютер и сразу нажимайте клавишу выбора загрузки: чаще всего это F12, F11, F8 или Esc."),
                T("Записать ещё одну"));
            _resultAction = Back;
        });
    }

    static string LabelOf(WindowsImage image) => $"WIN{(image.Editions[0].Version.Build >= 22000 ? "11" : "10")}_{image.Editions[0].Version.Build}";

    async Task StartInstall()
    {
        DiskInfo disk = _vm.Disk!.Disk;
        if (!Confirm(T("Стереть диск и установить Windows?"), F($"На диске «{disk.Model}» ({Format.Size(disk.Size)}) пропадёт всё:"), Contents(disk),
            T("Я понимаю, что все данные на этом диске пропадут"), T("Стереть и установить"))) return;
        var request = new InstallRequest(_vm.Image!.Iso.Path, _vm.Edition!.Index, disk, _vm.InstallAsUefi, _vm.BuildSetup(), _vm.CopyDrivers);
        string name = _vm.Edition.DisplayName;
        _vm.StartWork(T("Устанавливаю Windows"), F($"{name}, сборка {_vm.Edition.Build} → {disk.Model}"), T("Компьютером можно пользоваться. Не отключайте диск."), [.. InstallJob.Steps.Select(s => s.Title)]);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Playbook? playbook = ChosenPlaybook;
        await RunJob(ct =>
        {
            using AgentFiles? payload = PreparePlaybook(playbook);
            new InstallJob(request with { Payload = payload?.Folder }, p => Post(() => _vm.ShowProgress(p)), Log).Run(ct);
        }, () =>
        {
            _vm.ShowResult(ResultKind.Done, T("Windows установлена"),
                F($"{name} на диске «{disk.Model}», всё заняло {Format.Time(clock.Elapsed)}.\n\nПерезагрузите компьютер и выберите этот диск в меню загрузки: чаще всего его открывает F12, F11, F8 или Esc. Первый запуск займёт несколько минут."),
                T("Закрыть"));
            _resultAction = Close;
        });
    }

    async Task StartReinstall()
    {
        bool keep = _vm.OldMode == OldWindows.Keep;
        if (Power.OnBattery) { _vm.ShowResult(ResultKind.Failed, T("Подключите зарядку"), T("Компьютер работает от батареи. Если она сядет во время переустановки, придётся начинать заново."), T("Назад")); _resultAction = Back; return; }
        if (!Confirm(keep ? T("Переустановить Windows?") : T("Удалить всё и переустановить Windows?"),
            keep ? T("Что произойдёт после перезагрузки:") : T("С системного диска исчезнет всё:"),
            keep
                ? [T("Программы и настройки пропадут, их нужно будет поставить заново"), T("Документы, загрузки и рабочий стол переедут в C:\\Windows.old\\Users"), T("Ваши папки в корне диска, например C:\\Games, останутся на месте")]
                : [T("Программы, игры и настройки"), T("Документы, фото, загрузки и рабочий стол всех пользователей"), T("Останется только файл этого ISO")],
            keep ? T("Я сохранил открытые документы и готов переустановить Windows") : T("Я скопировал всё нужное на другой диск и понимаю, что остальное пропадёт"),
            keep ? T("Подготовить") : T("Удалить и переустановить"))) return;

        using AgentFiles agent = AgentFiles.Extract();
        var request = new ReinstallRequest(_vm.Image!.Iso.Path, _vm.Edition!.Index, keep, _vm.BuildSetup(), _vm.CopyDrivers, agent.Folder);
        ReinstallStager? stager = null;
        Playbook? playbook = ChosenPlaybook;
        _vm.StartWork(T("Готовлю переустановку"), F($"{_vm.Edition.DisplayName}, сборка {_vm.Edition.Build}"), T("Текущая Windows пока не меняется, можно отменить."), [.. ReinstallStager.Steps.Select(s => s.Title)]);
        await RunJob(ct =>
        {
            using AgentFiles? payload = PreparePlaybook(playbook);
            stager = new ReinstallStager(request with { Payload = payload?.Folder }, OsTarget.Current(), p => Post(() => _vm.ShowProgress(p)), Log);
            stager.Run(ct);
        }, () =>
        {
            _vm.ShowResult(ResultKind.ReadyToReboot, T("Всё готово к переустановке"),
                T("Сохраните документы и закройте программы. После перезагрузки появится экран с прогрессом, участвовать не нужно.\n\nЕсли передумали, нажмите «К началу»: подготовка отменится, и Windows останется как есть."),
                T("Перезагрузить сейчас"));
            _resultAction = () =>
            {
                _undo = null;
                SystemTool.Run("shutdown.exe", ["/r", "/t", "0"]);
                Application.Current.Shutdown();
            };
            _undo = () => stager!.TryUndo();
        });
    }

    async Task StartUpgrade()
    {
        if (!Confirm(T("Открыть установщик Microsoft?"), T("Он обновит Windows с этого ISO поверх текущей:"),
            [T("Программы, файлы и настройки останутся"), T("Компьютер несколько раз перезагрузится, это займёт до часа"), T("В окне установщика можно отказаться до начала установки")], "", T("Открыть установщик"))) return;
        string iso = _vm.Image!.Iso.Path;
        bool bypass = _vm.ShowBypass && _vm.Bypass;
        try
        {
            string setup = await Task.Run(() => IsoMount.FindSetup(iso));
            if (bypass) Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\Setup\MoSetup", "AllowUpgradesWithUnsupportedTPMOrCPU", 1, RegistryValueKind.DWord);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(setup, "/auto upgrade /dynamicupdate disable") { UseShellExecute = true });
            _vm.ShowResult(ResultKind.Done, T("Установщик открыт"), T("Дальше следуйте подсказкам в окне Microsoft. Эту программу можно закрыть."), T("Закрыть"));
            _resultAction = Close;
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    // ------------------------------------------------ Общее

    Action? _undo;

    void Post(Action action) => Dispatcher.BeginInvoke(DispatcherPriority.Background, action);

    void Log(string line)
    {
        AppLog.Write(line);
        Post(() => _vm.AddLog(line));
    }

    async Task RunJob(Action<CancellationToken> work, Action done)
    {
        _cancel = new CancellationTokenSource();
        CancellationToken token = _cancel.Token;
        // Компьютер не должен уснуть посреди записи.
        Power.KeepAwake(true);
        try
        {
            await Task.Factory.StartNew(() => work(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            done();
        }
        catch (OperationCanceledException)
        {
            Log(T("Остановлено"));
            _vm.ShowResult(ResultKind.Failed, T("Остановлено"), _vm.Mode == AppMode.Reinstall ? T("Подготовка отменена, ваша Windows не изменилась.") : T("Диск остался без данных и разметки. Можно начать запись заново."), T("Назад"));
            _resultAction = Back;
        }
        catch (Exception e) { Fail(e); }
        finally
        {
            Power.KeepAwake(false);
            _cancel.Dispose();
            _cancel = null;
        }
    }

    void Fail(Exception e)
    {
        Log(T("ОШИБКА: ") + e);
        _vm.ShowResult(ResultKind.Failed, T("Не получилось"), e is AggregateException a ? a.GetBaseException().Message : e.Message, T("Назад"));
        _resultAction = Back;
    }

    void OnCancel(object sender, RoutedEventArgs e)
    {
        _vm.Cancelling();
        _cancel?.Cancel();
    }

    void OnResultAction(object sender, RoutedEventArgs e) => _resultAction?.Invoke();

    async void OnBack(object sender, RoutedEventArgs e)
    {
        if (_undo is { } undo)
        {
            _undo = null;
            IsEnabled = false;
            await Task.Run(undo);
            IsEnabled = true;
        }
        Back();
    }

    void Back()
    {
        _vm.View = AppView.Form;
        _vm.RefreshDisks();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_undo is { } undo)
        {
            // Забытая подготовка сработала бы при любой следующей перезагрузке, хоть через месяц. Закрытие окна её отменяет.
            if (Confirm(T("Отменить переустановку?"), T("Всё уже подготовлено. Если закрыть программу, подготовка отменится и Windows останется как есть."), [], "", T("Отменить и закрыть"))) undo();
            else e.Cancel = true;
            return;
        }
        if (_cancel is null) return;
        // Закрытие окна посреди записи оставило бы диск без таблицы разделов. Сначала отмена, потом закрытие.
        e.Cancel = true;
        if (Confirm(T("Остановить работу?"), _vm.Mode == AppMode.Reinstall ? T("Подготовка отменится, Windows останется как есть.") : T("Диск останется пустым, его нужно будет записать заново."), [], "", T("Остановить")))
        {
            _vm.Cancelling();
            _cancel?.Cancel();
        }
    }
}
