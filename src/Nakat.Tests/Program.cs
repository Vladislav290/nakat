using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Nakat.Core.IO;
using Nakat.Core.Iso;
using Nakat.Core.Wim;

namespace Nakat.Tests;

/// <summary>Проверочный стенд. Работает с файлами и виртуальными дисками, реальные диски не трогает.</summary>
internal static partial class Program
{
    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0) { Console.WriteLine("iso | wim | split"); return 1; }
        var sw = Stopwatch.StartNew();
        try
        {
            int code = args[0] switch
            {
                "iso" => IsoInfo(args[1]),
                "wim" => WimInfo(args[1], args.Length > 2 ? args[2] : "sources\\install.wim"),
                "rights" => args.Length > 4 ? RightsOnDisk(args[1], args[2], int.Parse(args[3]), args[4]) : Rights(args[1], args[2], int.Parse(args[3])),
                "split" => Split(args[1], args[2], args[3], long.Parse(args[4]) << 20),
                "apply" => Apply(args[1], args[2], int.Parse(args[3]), args[4], args.Length > 5 ? int.Parse(args[5]) : Environment.ProcessorCount),
                "cpu" => CpuBench(args[1], args[2], int.Parse(args[3])),
                "mkvhd" => MakeVhd(args[1], long.Parse(args[2]) << 30),
                "links" => LinkBench(args[1]),
                "contention" => ContentionBench(args[1]),
                "disks" => Disks(),
                "flash" => Flash(args[1], int.Parse(args[2]), args[3], args.Length <= 4 || args[4] != "noverify"),
                "flashcheck" => FlashCheck(args[1], args[2]),
                "rawcheck" => RawCheck(args[1], int.Parse(args[2])),
                "findsetup" => FindSetup(args[1]),
                // Из папки проекта заодно проверяются переводы.
                "answers" => Math.Max(Answers(), Directory.Exists(Path.Combine("src", "Nakat.Core")) ? Strings("src") : 0),
                "strings" => Strings(args[1]),
                "playbook" => PlaybookInfo(args[1]),
                "install" => Install(args[1], int.Parse(args[2]), int.Parse(args[3]), args[4] == "uefi", args.Length > 5 && args[5] == "drivers"),
                "stage" => Stage(args[1], int.Parse(args[2]), int.Parse(args[3]), args[4] == "keep", args[5]),
                "reinstall" => Reinstall(args[1], int.Parse(args[2]), args[3], args[4]),
                "ntfs" => NtfsBench(args[1]),
                "diskspeed" => DiskSpeed(args[1]),
                "compare" => Compare(args[1], args[2], args.Length <= 3 || args[3] != "nohash"),
                _ => throw new ArgumentException("Неизвестная команда " + args[0]),
            };
            Console.WriteLine($"[{args[0]}] код {code}, {sw.Elapsed.TotalSeconds:F2} с");
            return code;
        }
        catch (Exception e)
        {
            Console.WriteLine($"ОШИБКА [{args[0]}]: {e}");
            return 2;
        }
    }

    static int IsoInfo(string path)
    {
        using IsoImage iso = IsoImage.Open(path);
        var all = iso.Root.Walk().ToList();
        Console.WriteLine($"{iso.Format} «{iso.Label}», гибридный: {iso.IsHybrid}");
        Console.WriteLine($"файлов {all.Count(e => !e.Entry.IsDirectory)}, папок {all.Count(e => e.Entry.IsDirectory)}, байт {all.Sum(e => e.Entry.Length)}");
        foreach (var (p, e) in all.Where(e => !e.Entry.IsDirectory).OrderByDescending(e => e.Entry.Length).Take(4))
            Console.WriteLine($"  {e.Length,14:N0}  {p}  фрагментов: {((ExtentReader)iso.OpenFile(e)).Extents.Count}");
        return 0;
    }

    static WimFile OpenWim(string path, string inside, out IDisposable owner)
    {
        if (path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
        {
            IsoImage iso = IsoImage.Open(path);
            owner = iso;
            return WimFile.Open(iso.OpenFile(inside) ?? throw new FileNotFoundException(inside));
        }
        var file = new FileReader(path);
        owner = file;
        return WimFile.Open(file);
    }

    static int WimInfo(string path, string inside)
    {
        var sw = Stopwatch.StartNew();
        WimFile wim = OpenWim(path, inside, out IDisposable owner);
        using var _ = owner;
        Console.WriteLine($"сжатие {wim.Compression}, кусок {wim.ChunkSize}, флаги 0x{wim.Flags:X}, solid {wim.HasSolid}, boot {wim.BootIndex}, данных {wim.Blobs.Count}, каталогов {wim.Metadata.Count}; открыт за {sw.ElapsedMilliseconds} мс");
        foreach (WimImageInfo i in wim.Images)
            Console.WriteLine($"  {i.Index,2}. {i.DisplayName} | {i.Edition} | {i.Architecture} | {i.Version} | {i.Language} | {i.TotalBytes / 1e9:F1} ГБ | файлов {i.FileCount} папок {i.DirectoryCount}");

        int index = wim.Images.FirstOrDefault(i => i.Edition is "Professional" or "Core")?.Index ?? 1;
        sw.Restart();
        WimMetadata m = wim.LoadMetadata(index);
        Console.WriteLine($"каталог №{index}: записей {m.DentryCount}, объектов {m.Inodes.Count}, дескрипторов {m.DescriptorCount}, разбор {sw.ElapsedMilliseconds} мс");
        var files = m.Inodes.Where(i => !i.IsDirectory).ToList();
        Console.WriteLine($"  папок {m.Inodes.Count(i => i.IsDirectory)}, файлов {files.Count}, жёстких ссылок сверх первой {files.Sum(f => f.Links.Count - 1)}, пустых {files.Count(f => f.Streams.Length == 0)}");
        Console.WriteLine($"  коротких имён {m.Inodes.Sum(i => i.Links.Count(l => l.ShortName.Length > 0))}, с EA {m.Inodes.Count(i => i.ExtendedAttributes is not null)}, с ADS {m.Inodes.Count(i => i.Streams.Any(s => s.Name.Length > 0))}, ObjectId {m.Inodes.Count(i => i.ObjectId is not null)}");
        Console.WriteLine($"  точек повторной обработки {m.Inodes.Count(i => i.IsReparse)}: " + string.Join("; ", m.Inodes.Where(i => i.IsReparse).GroupBy(i => (i.ReparseTag, i.ReparseFlags, i.IsDirectory)).Select(g => $"tag {g.Key.ReparseTag:X} flags {g.Key.ReparseFlags} dir {g.Key.IsDirectory} ×{g.Count()} напр. {g.First().Links[0].FullPath}")));
        uint attrs = 0;
        foreach (WimInode i in m.Inodes) attrs |= i.Attributes;
        Console.WriteLine($"  встречаются атрибуты 0x{attrs:X}; сжатых {m.Inodes.Count(i => (i.Attributes & 0x800) != 0)}, разреженных {m.Inodes.Count(i => (i.Attributes & 0x200) != 0)}, EFS {m.Inodes.Count(i => (i.Attributes & 0x4000) != 0)}");

        var byHash = wim.Blobs.ToDictionary(b => b.Hash);
        var used = m.Inodes.SelectMany(i => i.Streams).Select(s => s.Hash).Where(h => !h.IsZero).Distinct().ToList();
        long size = used.Sum(h => byHash[h].Size), packed = used.Sum(h => byHash[h].SizeInWim);
        Console.WriteLine($"  уникальных данных {used.Count}: {size / 1e9:F2} ГБ, в сжатом виде {packed / 1e9:F2} ГБ; больше 4 МБ: {used.Count(h => byHash[h].Size > 4 << 20)} на {used.Where(h => byHash[h].Size > 4 << 20).Sum(h => byHash[h].Size) / 1e9:F2} ГБ");
        foreach (WimInode i in m.Inodes.Where(i => i.ExtendedAttributes is not null).Take(2))
            Console.WriteLine($"  EA {i.Links[0].FullPath}: {Convert.ToHexString(i.ExtendedAttributes!.AsSpan(0, Math.Min(96, i.ExtendedAttributes!.Length)))}");
        foreach (WimDentry d in m.Inodes.SelectMany(i => i.Links).Where(l => l.ShortName.Length > 0).Take(5))
            Console.WriteLine($"  8.3 {d.FullPath} -> {d.ShortName}");
        return 0;
    }

    /// <summary>Файлы ответов для всех сочетаний настроек: должны быть правильным XML без повторов компонентов в одном проходе.</summary>
    static int Answers()
    {
        foreach (string name in new[] { "ru-RU", "en-US", "en-RU", "uk-UA", "нет-такой" }) Console.WriteLine($"  {name} -> {Nakat.Core.Deploy.RegionalSettings.Permanent(name, "en-US")}");
        var regional = Nakat.Core.Deploy.RegionalSettings.Current();
        Console.WriteLine("  " + regional);
        int bad = 0;
        for (int mask = 0; mask < 1024; mask++)
        {
            var o = new Nakat.Core.Deploy.SetupOptions { UserName = (mask & 1) != 0 ? "Вася & Ко" : "", SkipQuestions = (mask & 2) != 0, BypassRequirements = (mask & 4) != 0, Regional = (mask & 8) != 0 ? regional : null,
                Password = (mask & 32) != 0 ? "п<а>&р'\"" : "", AutoLogon = (mask & 64) != 0, ComputerName = (mask & 128) != 0 ? "HOME-PC" : "", Light = (mask & 256) != 0, Degdid = (mask & 512) != 0, Playbook = (mask & 4) != 0 ? new Nakat.Core.Deploy.PlaybookSetup("Тест <1>", Guid.NewGuid().ToString(), 5, true, true, ["a b", "c"]) : null, PresetImage = (mask & 2) != 0 ? 3 : 0 };
            if (Nakat.Core.Deploy.AnswerFile.Build(o, "x64", mask % 3 == 0 ? "" : "ru-RU", (mask & 16) != 0) is not { } xml) continue;
            var doc = System.Xml.Linq.XDocument.Parse(xml);
            foreach (var pass in doc.Root!.Elements().Where(x => x.Name.LocalName == "settings"))
                if (pass.Elements().GroupBy(c => (string)c.Attribute("name")!).Any(g => g.Count() > 1) || !pass.Elements().Any()) bad++;
            if (doc.Root.Elements().Where(x => x.Name.LocalName == "settings").GroupBy(p => (string)p.Attribute("pass")!).Any(g => g.Count() > 1)) bad++;
            // Windows не принимает команды длиннее: 259 знаков при подготовке, 1024 при первом входе.
            foreach (var c in doc.Descendants())
                if ((c.Name.LocalName == "Path" && c.Value.Length > 259) || (c.Name.LocalName == "CommandLine" && c.Value.Length > 1024)) { bad++; Console.WriteLine($"длинная команда {c.Value.Length}: {c.Value}"); }
            if (o.Password.Length > 0 && xml.Contains("п&lt;а")) { bad++; Console.WriteLine("пароль открытым текстом"); }
            if (o.Degdid && o.UserName.Length == 0 && xml.Contains("start-degdid")) { bad++; Console.WriteLine("deGDID без пользователя"); }
            if (mask == 1023 && Environment.GetEnvironmentVariable("NAKAT_XML") is { } file) File.WriteAllText(file, xml);
        }
        Console.WriteLine($"сочетаний с ошибками: {bad}");
        return bad == 0 ? 0 : 3;
    }

    /// <summary>У каждой строки программы есть английский перевод с теми же подстановками, а в сценариях не осталось русского.</summary>
    static int Strings(string source)
    {
        var map = Nakat.Core.Common.Loc.Load("en");
        int bad = 0, seen = 0;
        void Need(string key, string where) { seen++; if (!map.ContainsKey(key)) { bad++; Console.WriteLine($"нет перевода [{where}]: {key}"); } }
        foreach (string file in Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories).Where(f => Path.GetExtension(f) is ".cs" or ".xaml" or ".ps1" && !f.Contains("Nakat.Tests") && !f.EndsWith("Loc.cs")))
        {
            string text = File.ReadAllText(file), name = Path.GetFileName(file);
            foreach (Match m in Regex.Matches(text, @"\bT\(""((?:[^""\\]|\\.)*)""\)")) Need(Regex.Unescape(m.Groups[1].Value), name);
            foreach (Match m in Regex.Matches(text, @"\{l:T '((?:[^'\\]|\\.)*)'\}")) Need(m.Groups[1].Value.Replace("\\'", "'"), name);
            if (name.EndsWith(".ps1")) foreach (Match m in Regex.Matches(text, "@@(.+?)@@")) Need(m.Groups[1].Value, name);
        }
        static string Holes(string s) => string.Join(" ", Regex.Matches(s, @"\{\d[^}]*\}").Select(m => m.Value).Order());
        foreach (var (k, v) in map)
            if (Holes(k) != Holes(v) || Regex.IsMatch(v, "[а-яА-ЯёЁ]")) { bad++; Console.WriteLine($"плохой перевод: {k} -> {v}"); }
        if (Environment.GetEnvironmentVariable("NAKAT_XML") is { } target) File.WriteAllText(target, Nakat.Core.Deploy.SetupScripts.Localized("start-playbook.ps1"), new UTF8Encoding(true));
        Nakat.Core.Common.Loc.Use("en");
        string script = Nakat.Core.Deploy.SetupScripts.Localized("start-playbook.ps1");
        if (script.Contains("@@") || Regex.IsMatch(script, "[а-яА-ЯёЁ]")) { bad++; Console.WriteLine("в сценарии остался русский текст"); }
        Nakat.Core.Common.Loc.Use("ru");
        Console.WriteLine($"строк {seen}, переводов {map.Count}, ошибок {bad}");
        return bad == 0 ? 0 : 3;
    }

    /// <summary>Что программа видит в плейбуке. Сам плейбук не выполняется.</summary>
    static int PlaybookInfo(string path)
    {
        var p = Nakat.App.Playbook.Open(path);
        Console.WriteLine($"{p.Name} {p.Version} | {p.Author} | {p.Website} | {p.Id} | {p.Minutes} мин | сборки {string.Join(", ", p.Builds)} | защита выключается {p.NeedsDefenderOff}, интернет {p.NeedsInternet}; подходит 26300: {p.Supports(26300)}, 26200: {p.Supports(26200)}");
        foreach (var page in p.Pages)
        {
            Console.WriteLine($"  [{(page.Radio ? "один" : "несколько")}{(page.DependsOn.Length > 0 ? ", если " + page.DependsOn : "")}] {page.Description}");
            foreach (var o in page.Options) Console.WriteLine($"     {(o.Checked ? "x" : " ")} {o.Name} — {o.Text}{(Nakat.App.Playbook.IsAgainstDefender(o.Name) ? "  (против Защитника)" : "")}");
        }
        return 0;
    }

    /// <summary>Какие сочетания служебных флагов прав и какие атрибуты встречаются в образе.</summary>
    static int Rights(string path, string inside, int index)
    {
        WimFile wim = OpenWim(path, inside, out IDisposable owner);
        using var _ = owner;
        WimMetadata m = wim.LoadMetadata(index);
        foreach (var g in m.Inodes.GroupBy(i =>
        {
            ReadOnlySpan<byte> sd = m.Descriptor(i.SecurityId);
            return sd.Length < 20 ? "нет" : $"флаги {BitConverter.ToUInt16(sd[2..]):X4}, SACL {(BitConverter.ToUInt32(sd[12..]) != 0 ? "есть" : "нет")}, DACL {(BitConverter.ToUInt32(sd[16..]) != 0 ? "есть" : "нет")}";
        }).OrderByDescending(g => g.Count())) Console.WriteLine($"  {g.Count(),7}  {g.Key}   напр. {g.First().Links[0].FullPath}");
        foreach (var g in m.Inodes.Where(i => !i.IsDirectory).GroupBy(i => (i.Attributes, Empty: i.Streams.Length == 0 || i.Streams.All(s => s.Hash.IsZero))).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  {g.Count(),7}  файлы с атрибутами {g.Key.Attributes:X}{(g.Key.Empty ? ", пустые" : "")}   напр. {g.First().Links[0].FullPath}");
        return 0;
    }

    /// <summary>Во что превращаются флаги прав из образа на установленном томе.</summary>
    static unsafe int RightsOnDisk(string path, string inside, int index, string root)
    {
        Nakat.Core.Native.Privileges.EnableAll();
        WimFile wim = OpenWim(path, inside, out IDisposable owner);
        using var _ = owner;
        WimMetadata m = wim.LoadMetadata(index);
        var rows = new System.Collections.Concurrent.ConcurrentBag<(string Kind, string Path)>();
        Parallel.ForEach(m.Inodes, i =>
        {
            ReadOnlySpan<byte> sd = m.Descriptor(i.SecurityId);
            if (sd.Length < 20 || i.Links[0].FullPath.Length == 0) return;
            using var h = Nakat.Core.Native.Kernel32.CreateFile(Path.Combine(root, i.Links[0].FullPath), Nakat.Core.Native.Kernel32.GENERIC_READ | Nakat.Core.Native.NtDll.ACCESS_SYSTEM_SECURITY, 7, 0, 3, 0x02200000, 0);
            byte* b = stackalloc byte[8192];
            string got = h.IsInvalid ? "не открыт" : NtQuerySecurityObject(h, 0xF, b, 8192, out uint _) == 0 ? $"{*(ushort*)(b + 2):X4}{(*(uint*)(b + 12) != 0 ? " SACL" : "")}" : "ошибка";
            rows.Add(($"{(i.IsDirectory ? "папка" : "файл ")} в образе {BitConverter.ToUInt16(sd[2..]):X4}{(BitConverter.ToUInt32(sd[12..]) != 0 ? " SACL" : "     ")} -> на диске {got}", i.Links[0].FullPath));
        });
        foreach (var g in rows.GroupBy(r => r.Kind).OrderBy(g => g.Key)) Console.WriteLine($"  {g.Count(),7}  {g.Key}   напр. {g.Min(r => r.Path)}");
        return 0;
    }

    /// <summary>Записать части .swm в папку, чтобы их проверили DISM и wimlib.</summary>
    static int Split(string path, string inside, string outDir, long partSize)
    {
        WimFile wim = OpenWim(path, inside, out IDisposable owner);
        using var _ = owner;
        Directory.CreateDirectory(outDir);
        foreach (WimSplitPlan.Part part in WimSplitPlan.Create(wim, "install", partSize))
        {
            using var f = File.OpenHandle(Path.Combine(outDir, part.Name), FileMode.Create, FileAccess.Write);
            var buffer = new byte[4 << 20];
            for (long pos = 0; pos < part.Content.Length;)
            {
                int n = (int)Math.Min(buffer.Length, part.Content.Length - pos);
                part.Content.Read(pos, buffer.AsSpan(0, n));
                RandomAccess.Write(f, buffer.AsSpan(0, n), pos);
                pos += n;
            }
            Console.WriteLine($"  {part.Name}: {part.Content.Length:N0}");
        }
        return 0;
    }
}
