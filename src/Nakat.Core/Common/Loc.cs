using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Nakat.Core.Common;

/// <summary>
/// Языки программы. Исходный текст в коде — русский, он же служит ключом. Переводы лежат в Lang\*.json:
/// чтобы добавить язык, достаточно положить туда файл и дописать строку в <see cref="Languages"/>.
/// </summary>
public static class Loc
{
    public sealed record Language(string Code, string Name);

    sealed record State(string Code, IReadOnlyDictionary<string, string> Map, NumberFormatInfo Numbers);

    public static readonly IReadOnlyList<Language> Languages = [new("ru", "Русский"), new("en", "English")];

    // В WinPE языковых данных нет, поэтому вид чисел задаём сами.
    static readonly NumberFormatInfo Russian = new() { NumberGroupSeparator = "\u00A0", NumberDecimalSeparator = "," };
    static readonly NumberFormatInfo English = new() { NumberGroupSeparator = ",", NumberDecimalSeparator = "." };

    static volatile State _state = new("ru", new Dictionary<string, string>(), Russian);

    public static event Action? Changed;

    public static string Code => _state.Code;
    public static NumberFormatInfo Numbers => _state.Numbers;

    public static void Use(string code)
    {
        if (Languages.All(l => l.Code != code)) code = "en";
        _state = new State(code, Load(code), code == "ru" ? Russian : English);
        Changed?.Invoke();
    }

    /// <summary>Переведённая строка. Если перевода нет, остаётся русский текст.</summary>
    public static string T(string text) => _state.Map.TryGetValue(text, out string? found) ? found : text;

    /// <summary>То же для строк с подстановками: ключ — исходный шаблон, например «Осталось {0} с».</summary>
    public static string F(FormattableString text)
    {
        State s = _state;
        return string.Format(s.Numbers, s.Map.TryGetValue(text.Format, out string? found) ? found : text.Format, text.GetArguments());
    }

    public static IReadOnlyDictionary<string, string> Load(string code)
    {
        var map = new Dictionary<string, string>();
        using Stream? file = typeof(Loc).Assembly.GetManifestResourceStream($"lang.{code}.json");
        if (file is null) return map;
        using JsonDocument json = JsonDocument.Parse(file);
        foreach (JsonProperty p in json.RootElement.EnumerateObject()) map[p.Name] = p.Value.GetString()!;
        return map;
    }

    /// <summary>Текстовый файл, вшитый в программу.</summary>
    internal static string Resource(string name)
    {
        using Stream file = typeof(Loc).Assembly.GetManifestResourceStream(name) ?? throw new FileNotFoundException(name);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }
}
