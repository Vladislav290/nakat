using System.Diagnostics;
using System.Text;

namespace Nakat.Core.Common;

/// <summary>Состояние работы для окна программы.</summary>
public sealed record JobProgress(int Step, double StepFraction, double Overall, string Detail, double BytesPerSecond, TimeSpan? Left);

public sealed record JobStep(string Key, double Weight)
{
    public string Title => T(Key);
}

/// <summary>Числа в том виде, который принят в выбранном языке.</summary>
public static class Num
{
    public static string Count(long n) => n.ToString("#,0", Numbers);
    public static string Gigabytes(long bytes) => F($"{bytes / 1e9:0.#} ГБ");
}

/// <summary>Шаги работы, общий процент, скорость и журнал.</summary>
public sealed class JobReporter(IReadOnlyList<JobStep> steps, Action<JobProgress>? onProgress, Action<string>? onLog)
{
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly double _total = steps.Sum(s => s.Weight);
    int _step = -1;
    double _before;
    TimeSpan _stepStart;

    public IReadOnlyList<JobStep> Steps => steps;

    public void Begin(int step, string detail = "")
    {
        _step = step;
        _before = steps.Take(step).Sum(s => s.Weight);
        _stepStart = _clock.Elapsed;
        Log($"== {steps[step].Title}");
        Report(0, detail);
    }

    public void Report(double fraction, string detail = "", double bytesPerSecond = 0, TimeSpan? left = null)
    {
        fraction = double.IsNaN(fraction) ? 0 : Math.Clamp(fraction, 0, 1);
        if (left is null && fraction > 0.03)
        {
            double spent = (_clock.Elapsed - _stepStart).TotalSeconds;
            if (spent > 3) left = TimeSpan.FromSeconds(spent / fraction * (1 - fraction));
        }
        onProgress?.Invoke(new JobProgress(_step, fraction, (_before + steps[_step].Weight * fraction) / _total, detail, bytesPerSecond, left));
    }

    public void Finish()
    {
        onProgress?.Invoke(new JobProgress(steps.Count, 1, 1, "", 0, TimeSpan.Zero));
        Log(F($"== Готово за {_clock.Elapsed:mm\\:ss}"));
    }

    public void Log(string text) => onLog?.Invoke($"[{_clock.Elapsed:mm\\:ss}] {text}");
}

/// <summary>Запуск системных программ Microsoft: bcdboot, dism, pnputil и других.</summary>
public static class SystemTool
{
    public sealed record Result(int ExitCode, string Output)
    {
        public Result Check(string what)
        {
            if (ExitCode == 0) return this;
            string tail = string.Join(" ", Output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(3));
            throw new IOException(F($"{what} (код {ExitCode}). {tail}"));
        }
    }

    public static string PathOf(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    public static Result Run(string exe, IEnumerable<string> arguments, Action<string>? onLine = null, CancellationToken ct = default)
    {
        string path = Path.IsPathRooted(exe) ? exe : PathOf(exe);
        if (!File.Exists(path)) return new Result(2, F($"Не найден {path}"));
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Environment.SystemDirectory,
        };
        foreach (string a in arguments) info.ArgumentList.Add(a);
        using var process = new Process { StartInfo = info };
        var output = new StringBuilder();
        void Line(object _, DataReceivedEventArgs e)
        {
            if (e.Data is null) return;
            lock (output) output.AppendLine(e.Data);
            onLine?.Invoke(e.Data);
        }
        process.OutputDataReceived += Line;
        process.ErrorDataReceived += Line;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        while (!process.WaitForExit(200))
            if (ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                ct.ThrowIfCancellationRequested();
            }
        process.WaitForExit();
        return new Result(process.ExitCode, output.ToString());
    }
}
