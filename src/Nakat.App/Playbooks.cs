using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Nakat.Core.Deploy;
using SharpCompress.Archives;

namespace Nakat.App;

public sealed record PlaybookOption(string Name, string Text, bool Checked, string DependsOn);

public sealed record PlaybookPage(string Description, string TopLine, string BottomLine, bool Radio, string DependsOn, IReadOnlyList<PlaybookOption> Options);

/// <summary>
/// Плейбук AME: архив 7z с общеизвестным паролем, внутри playbook.conf и папка Configuration.
/// Здесь он только читается. Выполняет его движок AME, и только в новой Windows.
/// </summary>
public sealed class Playbook : IDisposable
{
    const string Password = "malte";
    const long MaxSize = 2L << 30;

    readonly string _path;
    /// <summary>Пока плейбук выбран, другая программа не может подменить файл.</summary>
    readonly FileStream _hold;
    public void Dispose() => _hold.Dispose();

    public void CopyTo(string path)
    {
        using var source = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using FileStream target = File.Create(path);
        source.CopyTo(target);
    }

    Playbook(string path, FileStream hold, XElement conf)
    {
        _path = path;
        _hold = hold;
        Name = Text(conf, "Name");
        Version = Text(conf, "Version");
        Author = Text(conf, "Username");
        Website = Link(Text(conf, "Website"));
        Id = Guid.TryParse(Text(conf, "UniqueId"), out Guid id) ? id : Guid.Empty;
        Minutes = int.TryParse(Text(conf, "EstimatedMinutes"), out int m) && m is > 0 and < 600 ? m : 25;
        Builds = [.. conf.Element("SupportedBuilds")?.Elements().Select(e => e.Value.Trim()) ?? []];
        Requirements = [.. conf.Element("Requirements")?.Elements().Select(e => e.Value.Trim()) ?? []];
        Pages = [.. conf.Element("FeaturePages")?.Elements().Select(ReadPage).Where(p => p.Options.Count > 0) ?? []];
    }

    public string Name { get; }
    public string Version { get; }
    public string Author { get; }
    public string Website { get; }
    public Guid Id { get; }
    public int Minutes { get; }
    public IReadOnlyList<string> Builds { get; }
    public IReadOnlyList<string> Requirements { get; }
    public IReadOnlyList<PlaybookPage> Pages { get; }

    /// <summary>Движок попросит человека выключить защиту в «Безопасности Windows». За него это сделать нельзя и не нужно.</summary>
    public bool NeedsDefenderOff => Requirements.Any(r => r is "DefenderDisabled" or "DefenderToggled");
    public bool NeedsInternet => Requirements.Contains("Internet");

    public bool Supports(int build) => Builds.Count == 0 || Builds.Contains(build.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static Playbook Open(string path)
    {
        // Каждый файл архива зашифрован отдельно, поэтому сейчас читаем только описание. Остальное — когда начнётся работа.
        var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try { return Open(path, hold); }
        catch { hold.Dispose(); throw; }
    }

    static Playbook Open(string path, FileStream hold)
    {
        byte[] conf = ReadDescription(path);
        try
        {
            using XmlReader xml = XmlReader.Create(new MemoryStream(conf), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            XElement root = XDocument.Load(xml).Root!;
            var playbook = new Playbook(path, hold, root);
            return playbook.Name.Length > 0 && playbook.Version.Length > 0 ? playbook : throw new InvalidDataException(T("Это не плейбук AME или файл повреждён."));
        }
        catch (XmlException e) { throw new InvalidDataException(T("Это не плейбук AME или файл повреждён."), e); }
    }

    /// <summary>
    /// Плейбуки бывают в 7z и в zip, пароль у всех один и тот же. Здесь читается только описание:
    /// целиком архив распаковывает уже новая Windows, библиотекой 7-Zip из состава движка.
    /// </summary>
    static byte[] ReadDescription(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            using IArchive archive = ArchiveFactory.Open(stream, new SharpCompress.Readers.ReaderOptions { Password = Password });
            long total = 0;
            IArchiveEntry? description = null;
            bool configuration = false;
            foreach (IArchiveEntry entry in archive.Entries)
            {
                if (entry.IsDirectory) continue;
                string name = SafeName(entry.Key ?? "");
                if ((total += entry.Size) > MaxSize) throw new InvalidDataException(T("Плейбук слишком большой."));
                if (name.Equals("playbook.conf", StringComparison.OrdinalIgnoreCase)) description = entry;
                configuration |= name.StartsWith("Configuration/", StringComparison.OrdinalIgnoreCase);
            }
            if (description is null || !configuration) throw new InvalidDataException(T("Это не плейбук AME или файл повреждён."));
            using var content = new MemoryStream();
            using (Stream s = description.OpenEntryStream()) s.CopyTo(content);
            return content.ToArray();
        }
        catch (Exception e) when (e is EndOfStreamException or not (IOException or UnauthorizedAccessException or InvalidDataException))
        {
            throw new InvalidDataException(T("Это не плейбук AME или файл повреждён."), e);
        }
    }

    /// <summary>Имя внутри архива не должно выводить за пределы папки.</summary>
    static string SafeName(string key)
    {
        string name = key.Replace('\\', '/').TrimStart('/');
        if (name.Length == 0 || name.Contains(':') || name.Split('/').Any(p => p is ".." or "." or "")) throw new InvalidDataException(T("В плейбуке недопустимые имена файлов."));
        return name;
    }

    static string Text(XElement e, string name) => e.Element(name)?.Value.Trim() ?? "";
    static string Link(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttps ? u.AbsoluteUri : "";

    static PlaybookPage ReadPage(XElement page)
    {
        bool radio = page.Name.LocalName != "CheckboxPage";
        string preferred = (string?)page.Attribute("DefaultOption") ?? "";
        var options = (page.Element("Options")?.Elements() ?? []).Select(o => (Name: Text(o, "Name"), Title: Text(o, "Text"), Node: o)).ToList();
        // Плейбук может по умолчанию отключать Защитник. Решать это должен человек, поэтому начинаем с безопасного варианта.
        if (radio && IsAgainstDefender(preferred) && options.FirstOrDefault(o => o.Name.Equals("enable-defender", StringComparison.OrdinalIgnoreCase)) is { Name.Length: > 0 } safe) preferred = safe.Name;
        return new PlaybookPage((string?)page.Attribute("Description") ?? "", (string?)page.Element("TopLine")?.Attribute("Text") ?? "", (string?)page.Element("BottomLine")?.Attribute("Text") ?? "",
            radio, (string?)page.Attribute("DependsOn") ?? "",
            [.. options.Select(o => new PlaybookOption(o.Name, o.Title.Length > 0 ? o.Title : o.Name.Length > 0 ? o.Name : T("Ничего"),
                radio ? o.Name == preferred : (string?)o.Node.Attribute("IsChecked") is not { } c || !c.Equals("false", StringComparison.OrdinalIgnoreCase),
                (string?)o.Node.Attribute("DependsOn") ?? ""))]);
    }

    /// <summary>FSOS-X отключает обновления всегда и галочки для этого не даёт. Человек должен узнать об этом заранее.</summary>
    public bool StopsUpdates => Id == new Guid("3f044b14-9e17-4e3e-9f1f-5fdc1bdebd2e");

    public static bool IsAgainstDefender(string option) => Regex.IsMatch(option, "(disable|remove|strip|no)-?(windows-?)?defender|defender-?(disable|remove|off)|disable-?(security-?)?mitigations", RegexOptions.IgnoreCase);
}

/// <summary>
/// Чужой файл с закреплённой версией и контрольной суммой. Скачивается только по просьбе человека и прямо у автора:
/// в «Накат» ни движок, ни плейбуки не вшиты.
/// </summary>
public sealed record PinnedFile(string Name, string FileName, string Url, long Size, string Sha256)
{
    /// <summary>Движок умеет удалять Защитник, и антивирусы ругались бы на весь «Накат», будь он внутри.</summary>
    public static readonly PinnedFile Engine = new("AME 0.8.4", "ame-0.8.4.zip", "https://github.com/Ameliorated-LLC/trusted-uninstaller-cli/releases/download/0.8.4/CLI-Standalone.zip",
        9548697, "70e4946b52c9384ca88730c0dd25646defc63affdef7acadd69cb6317f21825a");

    /// <summary>FSOS-X, FrameSync Labs, лицензия PolyForm Noncommercial. Сумма та же, что на странице автора.</summary>
    public static readonly PinnedFile Fsos = new("FSOS-X R13", "FSOS-XR13.apbx", "https://fsosx.com/FSOS-XR13.apbx",
        244555600, "71f7e0f6706cc58e730807cd9f30888abfedef89407c4ea8437afa1d0bee89b9");

    public string LocalPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nakat", FileName);

    /// <summary>Проверяется каждый раз: папка доступна обычным программам, и файл могли подменить.</summary>
    public FileStream? OpenVerified()
    {
        FileStream? file = null;
        try
        {
            if (!File.Exists(LocalPath)) return null;
            // Пока поток открыт, заменить файл нельзя.
            file = new FileStream(LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length == Size && Convert.ToHexStringLower(SHA256.HashData(file)) == Sha256) { file.Position = 0; return file; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        file?.Dispose();
        return null;
    }

    public bool IsReady
    {
        get { using FileStream? f = OpenVerified(); return f is not null; }
    }

    public async Task Download(IProgress<double> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LocalPath)!);
        string part = LocalPath + ".part";
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Nakat");
            using HttpResponseMessage response = await http.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using (Stream source = await response.Content.ReadAsStreamAsync(ct))
            await using (FileStream target = File.Create(part))
            {
                var buffer = new byte[256 << 10];
                long done = 0;
                double shown = 0;
                while (true)
                {
                    // Сеть может замолчать насовсем. Минуты тишины достаточно, чтобы это признать.
                    using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    silence.CancelAfter(TimeSpan.FromMinutes(1));
                    int n = await source.ReadAsync(buffer, silence.Token);
                    if (n == 0 || (done += n) > Size) break;
                    await target.WriteAsync(buffer.AsMemory(0, n), ct);
                    if ((double)done / Size - shown >= 0.01) progress.Report(shown = (double)done / Size);
                }
            }
            File.Move(part, LocalPath, true);
            if (!await Task.Run(() => IsReady, ct)) { File.Delete(LocalPath); throw new InvalidDataException(F($"Файл «{Name}» не совпал с контрольной суммой автора. Попробуйте ещё раз.")); }
        }
        finally { if (File.Exists(part)) File.Delete(part); }
    }
}

/// <summary>Папка с движком и плейбуком для новой Windows. Писать в неё могут только администраторы.</summary>
internal static class PlaybookPayload
{
    public static AgentFiles Create(Playbook playbook)
    {
        using FileStream engine = PinnedFile.Engine.OpenVerified() ?? throw new IOException(T("Движок AME не скачан."));
        AgentFiles files = AgentFiles.CreateEmpty("NakatPb");
        try
        {
            using (FileStream copy = File.Create(Path.Combine(files.Folder, PlaybookFiles.Engine))) engine.CopyTo(copy);
            playbook.CopyTo(Path.Combine(files.Folder, PlaybookFiles.Playbook));
            return files;
        }
        catch { files.Dispose(); throw; }
    }
}
