using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Nakat.Core.Common;
using Nakat.Core.Deploy;

namespace Nakat.Agent;

/// <summary>Запускается вместо установщика внутри WinPE, выполняет задание и перезагружает компьютер.</summary>
internal static class Program
{
    static readonly StringBuilder Journal = new();
    static readonly Lock Gate = new();
    static ReinstallRunner? _runner;
    static bool _mayExit;
    static volatile bool _cancelled;

    static int Main()
    {
        // Задание есть только внутри подготовленной WinPE. Случайный запуск в обычной Windows ничего не сделает.
        string folder = AppContext.BaseDirectory, job = Path.Combine(folder, "job.json");
        bool pe = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT") is { } key;
        if (!pe || !File.Exists(job)) return 1;

        var worker = new Thread(() => Work(folder, job)) { IsBackground = true };
        worker.Start();
        Window.Run(key =>
        {
            if (key == 0x0D && Volatile.Read(ref _mayExit)) Reboot();
            if (key == 0x1B) _cancelled = true;
        });
        return 0;
    }

    static void Work(string folder, string job)
    {
        string title = T("Переустановка Windows");
        try
        {
            ReinstallPlan plan = JsonSerializer.Deserialize(File.ReadAllText(job), PlanJson.Default.ReinstallPlan) ?? throw new InvalidDataException(T("Задание повреждено."));
            Loc.Use(plan.Interface);
            title = F($"Устанавливаю {plan.EditionName}");
            string[] steps = [.. ReinstallRunner.Steps.Select(s => s.Title)];
            string note = plan.KeepOldFiles ? T("Не выключайте компьютер. Прежние файлы останутся в папке Windows.old.") : T("Не выключайте компьютер. Прежние файлы будут удалены.");
            _runner = new ReinstallRunner(plan, Path.Combine(folder, "drivers"), p => Window.Show(new Screen
            {
                Title = title, Steps = steps, Step = p.Step, Fraction = p.Overall, Detail = p.Detail, Right = Status(p), Note = note, Finished = p.Step >= steps.Length,
            }), Log, () => LastChance(plan));
            Window.Show(new Screen { Title = title, Steps = steps, Note = note });
            _runner.Run(CancellationToken.None);

            for (int i = 5; i > 0; i--)
            {
                Window.Show(new Screen { Title = T("Windows установлена"), Steps = steps, Step = steps.Length, Fraction = 1, Finished = true, Detail = F($"Перезагрузка через {i} с"), Note = T("Дальше Windows сама завершит настройку. Компьютер может перезагрузиться ещё раз.") });
                Thread.Sleep(1000);
            }
            Reboot();
        }
        catch (OperationCanceledException)
        {
            Window.Show(new Screen { Title = T("Переустановка отменена"), Error = T("Windows не изменилась."), Note = T("Компьютер перезагружается.") });
            Thread.Sleep(2500);
            Reboot();
        }
        catch (Exception e)
        {
            Log(T("ОШИБКА: ") + e);
            Volatile.Write(ref _mayExit, true);
            Window.Show(new Screen
            {
                Title = T("Установка не выполнена"),
                Failed = true,
                Error = e.Message,
                Note = (e is RolledBackException || _runner is null ? T("После перезагрузки запустится ваша прежняя Windows. ") : T("Прежняя Windows не тронута. ")) + T("Нажмите Enter, чтобы перезагрузить компьютер."),
            });
        }
    }

    /// <summary>Десять секунд на то, чтобы передумать. Без ответа установка начинается: рядом с компьютером может никого не быть.</summary>
    static bool LastChance(ReinstallPlan plan)
    {
        _cancelled = false;
        for (int i = 10; i > 0 && !_cancelled; i--)
        {
            Window.Show(new Screen
            {
                Title = F($"Начинаю через {i} с"),
                Error = plan.KeepOldFiles ? F($"{plan.EditionName} встанет вместо текущей Windows. Ваши файлы переедут в папку Windows.old.") : F($"{plan.EditionName} встанет вместо текущей Windows. Все программы и файлы на системном диске будут удалены."),
                Note = T("Чтобы отменить и вернуться в прежнюю Windows, нажмите Esc."),
            });
            for (int t = 0; t < 10 && !_cancelled; t++) Thread.Sleep(100);
        }
        return !_cancelled;
    }

    static string Status(JobProgress p)
    {
        var parts = new List<string>();
        if (p.BytesPerSecond > 1e6) parts.Add(F($"{p.BytesPerSecond / 1e6:F0} МБ/с"));
        if (p.Left is { TotalSeconds: > 1 } left) parts.Add(left.TotalMinutes >= 1 ? F($"осталось {Math.Ceiling(left.TotalMinutes):0} мин") : F($"осталось {left.TotalSeconds:0} с"));
        return string.Join("  ·  ", parts);
    }

    /// <summary>Журнал до обнаружения диска копится в памяти, потом пишется рядом с образом.</summary>
    static void Log(string line)
    {
        lock (Gate)
        {
            Journal.AppendLine(line);
            if (_runner?.LogFile is not { } file) return;
            try
            {
                File.AppendAllText(file, Journal.ToString());
                Journal.Clear();
            }
            catch (IOException) { }
        }
    }

    static void Reboot()
    {
        SystemTool.Run("wpeutil.exe", ["reboot"]);
        Thread.Sleep(3000);
        // Если wpeutil нет, WinPE сама перезагрузится, когда закроется её оболочка.
        Process.GetCurrentProcess().Kill();
    }
}
