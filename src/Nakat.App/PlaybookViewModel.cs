using System.ComponentModel;
using System.IO;
using Nakat.Core.Deploy;

namespace Nakat.App;

/// <summary>Русские названия настроек FSOS-X. Тексты чужого плейбука без перевода остаются как есть.</summary>
static class PlaybookTexts
{
    static readonly Dictionary<string, string> Russian = Load();

    static Dictionary<string, string> Load()
    {
        using Stream file = typeof(PlaybookTexts).Assembly.GetManifestResourceStream("playbook.ru.json")!;
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(file)!;
    }

    public static string Show(string text) => Code == "ru" && Russian.TryGetValue(text, out string? found) ? found : text;
}

public sealed class PlaybookOptionItem(PlaybookViewModel owner, PlaybookOption option, string group) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    bool _checked = option.Checked;

    public string Name => option.Name;
    public string Text => PlaybookTexts.Show(option.Text);
    public string Group => group;
    public string DependsOn => option.DependsOn;
    public bool Visible { get; set; } = true;

    public bool IsChecked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            owner.OptionChanged();
        }
    }

    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
    /// <summary>Так пункт называет экранный диктор.</summary>
    public override string ToString() => Text;
}

public sealed class PlaybookPageItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public PlaybookPageItem(PlaybookViewModel owner, PlaybookPage page, int number)
    {
        Page = page;
        Options = [.. page.Options.Select(o => new PlaybookOptionItem(owner, o, "PlaybookPage" + number))];
    }

    public PlaybookPage Page { get; }
    public string Description => PlaybookTexts.Show(Page.Description);
    public string Note => string.Join(" ", new[] { Page.TopLine, Page.BottomLine }.Select(PlaybookTexts.Show).Where(s => s.Length > 0));
    public bool HasNote => Note.Length > 0;
    public bool IsRadio => Page.Radio;
    public bool IsCheck => !Page.Radio;
    public bool Visible { get; set; } = true;
    public IReadOnlyList<PlaybookOptionItem> Options { get; }

    public void Refresh()
    {
        foreach (PlaybookOptionItem o in Options) o.Refresh();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
    }
}

/// <summary>Выбранный плейбук, его настройки и движок AME.</summary>
public sealed class PlaybookViewModel(Action changed) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    bool _loading, _downloading, _engineReady = PinnedFile.Engine.IsReady;
    double _progress;
    string _error = "", _engineError = "", _stage = "";

    public Playbook? File { get; private set; }
    public IReadOnlyList<PlaybookPageItem> Pages { get; private set; } = [];

    public bool HasFile => File is not null;
    public string Title => _loading ? T("Читаю плейбук…") : File is null ? T("Плейбук не выбран") : $"{File.Name} {File.Version}";
    public string Info => _loading ? "" : File is null ? T("Файл .apbx с сайта автора. Можно перетащить его в окно.")
        : F($"{(File.Author.Length > 0 ? File.Author : File.Name)} · применяется около {File.Minutes} мин");
    public string PickText => HasFile ? T("Другой файл") : T("Выбрать файл");
    public string Error => _error;
    public bool HasError => _error.Length > 0;

    /// <summary>О чём человек должен знать до того, как согласится.</summary>
    public string Warning
    {
        get
        {
            if (File is null) return "";
            var lines = new List<string> { T("Плейбук получит полный доступ к новой Windows, и отменить его нельзя. Берите файл только у автора.") };
            if (File.NeedsDefenderOff) lines.Add(T("Этот плейбук попросит вас самих выключить защиту Windows после первого входа, без этого он не применится."));
            if (File.StopsUpdates) lines.Add(F($"{File.Name} отключает обновления Windows, в том числе исправления безопасности. Отказаться от этого в нём нельзя."));
            if (SelectedOptions.Any(Playbook.IsAgainstDefender)) lines.Add(T("Вы выбрали отключить часть защиты Windows: компьютер станет уязвимее, а некоторые игры с античитом могут не запуститься."));
            if (File.NeedsInternet) lines.Add(T("Понадобится интернет."));
            return string.Join(" ", lines);
        }
    }

    public bool EngineReady => _engineReady;
    public bool EngineMissing => !_engineReady;
    public bool CanDownload => !_downloading;
    public string EngineText => _engineReady ? F($"Движок {PinnedFile.Engine.Name} готов.")
        : _downloading ? F($"Скачиваю {_stage}: {_progress * 100:0} %")
        : _engineError.Length > 0 ? _engineError
        : F($"Плейбук выполняет движок {PinnedFile.Engine.Name}. Он скачается с GitHub, {PinnedFile.Engine.Size / 1e6:0} МБ, с проверкой контрольной суммы.");
    public string FsosText => F($"Скачать {PinnedFile.Fsos.Name}, {PinnedFile.Fsos.Size / 1e6:0} МБ");
    public bool ShowDownload => EngineMissing && HasFile;

    public IReadOnlyList<string> SelectedOptions { get; private set; } = [];

    public async Task Load(string path)
    {
        _loading = true;
        _error = "";
        File?.Dispose();
        File = null;
        Pages = [];
        Raise();
        try { File = await Task.Run(() => Playbook.Open(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { _error = e.Message; }
        _loading = false;
        if (File is not null) Pages = [.. File.Pages.Select((p, i) => new PlaybookPageItem(this, p, i))];
        OptionChanged();
    }

    /// <summary>Страница или пункт могут зависеть от уже выбранного выше, как и в самом AME.</summary>
    public void OptionChanged()
    {
        var chosen = new List<string>();
        foreach (PlaybookPageItem page in Pages)
        {
            page.Visible = page.Page.DependsOn.Length == 0 || chosen.Contains(page.Page.DependsOn, StringComparer.OrdinalIgnoreCase);
            foreach (PlaybookOptionItem o in page.Options)
            {
                o.Visible = page.Visible && (o.DependsOn.Length == 0 || chosen.Contains(o.DependsOn, StringComparer.OrdinalIgnoreCase));
                if (o.Visible && o.IsChecked && o.Name.Length > 0) chosen.Add(o.Name);
            }
        }
        SelectedOptions = chosen;
        foreach (PlaybookPageItem page in Pages) page.Refresh();
        Raise();
    }

    public Task DownloadEngine() => Download(PinnedFile.Engine);

    /// <summary>Одно нажатие: плейбук со страницы автора и движок к нему.</summary>
    public async Task DownloadFsos()
    {
        if (await Download(PinnedFile.Fsos) && (_engineReady || await Download(PinnedFile.Engine))) await Load(PinnedFile.Fsos.LocalPath);
    }

    async Task<bool> Download(PinnedFile file)
    {
        if (_downloading) return false;
        bool done = false;
        _downloading = true;
        _progress = 0;
        _stage = file.Name;
        _engineError = "";
        Raise();
        try
        {
            if (!await Task.Run(() => file.IsReady)) await file.Download(new Progress<double>(p => { _progress = p; Raise(); }), default);
            if (file == PinnedFile.Engine) _engineReady = true;
            done = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            AppLog.Write("download: " + e);
            _engineError = e is InvalidDataException ? e.Message : F($"Не удалось скачать {file.Name}. Проверьте интернет и попробуйте ещё раз.");
        }
        _downloading = false;
        Raise();
        return done;
    }

    /// <summary>Почему с этим плейбуком нельзя начать. null — всё готово.</summary>
    public string? Problem(int build, string architecture, bool hasUser)
    {
        if (File is null) return T("Выберите файл плейбука.");
        if (architecture != "x64") return T("Плейбуки работают только в 64-битной Windows.");
        if (!File.Supports(build)) return F($"{File.Name} {File.Version} не поддерживает сборку {build}. Ему подходят: {string.Join(", ", File.Builds)}.");
        if (!hasUser) return T("Плейбуку нужен локальный пользователь: впишите имя.");
        return _engineReady ? null : T("Скачайте движок AME.");
    }

    public PlaybookSetup ToSetup() => new($"{File!.Name} {File.Version}", File.Id == Guid.Empty ? "" : File.Id.ToString(), File.Minutes, File.NeedsInternet, File.NeedsDefenderOff,
        // Без единого параметра движок падает, поэтому для «ничего не выбрано» передаём заведомо пустое имя.
        SelectedOptions.Count > 0 ? [.. SelectedOptions] : ["nakat-none"]);

    public void Raise()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
        changed();
    }
}
