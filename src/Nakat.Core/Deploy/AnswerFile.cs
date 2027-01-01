using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Nakat.Core.Deploy;

/// <summary>Что настроить заранее, чтобы не отвечать на вопросы при первом запуске.</summary>
public sealed record SetupOptions
{
    /// <summary>Имя локального пользователя. Пусто — Windows спросит сама.</summary>
    public string UserName { get; init; } = "";
    /// <summary>Пропустить лицензию, подключение к сети и вопросы о конфиденциальности.</summary>
    public bool SkipQuestions { get; init; }
    /// <summary>Отключить проверку TPM, Secure Boot и памяти в установщике Windows 11.</summary>
    public bool BypassRequirements { get; init; }
    /// <summary>Перенести раскладки, регион и часовой пояс с этого компьютера.</summary>
    public RegionalSettings? Regional { get; init; }
    /// <summary>Пароль локального пользователя. Пусто — без пароля.</summary>
    public string Password { get; init; } = "";
    /// <summary>Один раз войти самой, чтобы после установки сразу открылся рабочий стол.</summary>
    public bool AutoLogon { get; init; }
    /// <summary>Имя компьютера. Пусто — Windows придумает сама.</summary>
    public string ComputerName { get; init; } = "";
    /// <summary>Убрать лишние приложения, рекламу и виджеты.</summary>
    public bool Light { get; init; }
    /// <summary>После первого входа запустить deGDID. Работает только с локальным пользователем: вход в аккаунт Microsoft он закрывает.</summary>
    public bool Degdid { get; init; }
    /// <summary>Плейбук AME, который применится после первого входа.</summary>
    public PlaybookSetup? Playbook { get; init; }
    /// <summary>Номер редакции в образе для флешки. 0 — установщик спросит.</summary>
    public int PresetImage { get; init; }

    public bool HasUser => UserName.Length > 0;
    public bool IsEmpty => !HasUser && !SkipQuestions && !BypassRequirements && Regional is null && ComputerName.Length == 0 && !Light && PresetImage == 0;
}

public sealed record RegionalSettings(string InputLocale, string UserLocale, string SystemLocale, string TimeZone)
{
    /// <summary>Настройки работающей Windows.</summary>
    public static RegionalSettings Current()
    {
        var layouts = new List<string>();
        using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Keyboard Layout\Preload"))
        using (var substitutes = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Keyboard Layout\Substitutes"))
            if (key is not null)
                foreach (string name in key.GetValueNames().OrderBy(n => int.TryParse(n, out int i) ? i : 99))
                    if (key.GetValue(name) is string id && Regex.IsMatch(id, "^[0-9a-fA-F]{8}$"))
                    {
                        // У языков без постоянного номера младшие 10 бит нулевые. Такой номер действует только на этом компьютере.
                        if ((Convert.ToInt32(id[4..], 16) & 0x3FF) == 0) continue;
                        string layout = substitutes?.GetValue(id) as string ?? id;
                        // Дополнительные раскладки одного языка записаны как d0010419: язык в последних четырёх цифрах.
                        layouts.Add($"{id[4..]}:{(layout.StartsWith('d') || layout.StartsWith('D') ? "0000" + layout[4..] : layout)}");
                    }
        string user = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\International", "LocaleName", null) as string ?? CultureInfo.CurrentCulture.Name;
        string system = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Nls\Locale", "(Default)", null) as string
            ?? Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Nls\Locale", "", null) as string ?? "";
        string systemName = "en-US";
        if (int.TryParse(system, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int lcid))
            try { systemName = Permanent(CultureInfo.GetCultureInfo(lcid).Name, systemName); } catch (CultureNotFoundException) { }
        user = Permanent(user, systemName);
        return new RegionalSettings(layouts.Count > 0 ? string.Join(";", layouts.Distinct()) : user, user, systemName, TimeZoneInfo.Local.Id);
    }

    /// <summary>У сочетаний вроде «английский (Россия)» нет постоянного номера, и установщик Windows их не принимает. Берём ближайшую обычную локаль.</summary>
    internal static string Permanent(string name, string fallback)
    {
        try { return CultureInfo.GetCultureInfo(name).LCID is 0x1000 or 0x0C00 or 0x7F ? fallback : name; }
        catch (CultureNotFoundException) { return fallback; }
    }
}

/// <summary>Файл ответов Windows. Используются только документированные параметры Microsoft.</summary>
public static class AnswerFile
{
    static readonly XNamespace Ns = "urn:schemas-microsoft-com:unattend";
    static readonly XNamespace Wcm = "http://schemas.microsoft.com/WMIConfig/2002/State";

    /// <param name="language">Язык самого образа, например «en-US». Без него Windows пишет в журнал ошибку и может спросить язык при первом запуске.</param>
    /// <param name="forInstaller">true — autounattend.xml для флешки, false — unattend.xml для уже развёрнутой Windows.</param>
    public static string? Build(SetupOptions o, string architecture, string language, bool forInstaller)
    {
        if (!forInstaller) o = o with { BypassRequirements = false, PresetImage = 0 };
        if (o.IsEmpty) return null;
        string arch = architecture switch { "x86" => "x86", "ARM64" => "arm64", _ => "amd64" };
        var root = new XElement(Ns + "unattend", new XAttribute(XNamespace.Xmlns + "wcm", Wcm));

        bool local = o.HasUser, degdid = o.Degdid && local, playbook = o.Playbook is not null && local, known = Regex.IsMatch(language, "^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8})+$");
        // Вопрос о языке и раскладке пропадает, только если ответы на него есть. Без своих берём язык самого образа.
        RegionalSettings? region = o.Regional ?? (o.SkipQuestions && known ? new RegionalSettings(language, language, language, "") : null);

        if (forInstaller)
        {
            var pe = new List<XElement>();
            if (o.SkipQuestions && known && region is not null)
                pe.Add(Component("Microsoft-Windows-International-Core-WinPE", arch,
                    new XElement(Ns + "SetupUILanguage", new XElement(Ns + "UILanguage", language)),
                    new XElement(Ns + "InputLocale", region.InputLocale),
                    new XElement(Ns + "SystemLocale", region.SystemLocale),
                    new XElement(Ns + "UILanguage", language),
                    new XElement(Ns + "UserLocale", region.UserLocale)));
            if (o.BypassRequirements || o.PresetImage > 0 || o.SkipQuestions)
            {
                // Диск в файле ответов не указан намеренно: его всегда выбирает человек, иначе установщик стёр бы не тот.
                var setup = new List<XElement>();
                if (o.PresetImage > 0)
                    setup.Add(new XElement(Ns + "ImageInstall", new XElement(Ns + "OSImage", new XElement(Ns + "InstallFrom",
                        new XElement(Ns + "MetaData", new XAttribute(Wcm + "action", "add"), new XElement(Ns + "Key", "/IMAGE/INDEX"), new XElement(Ns + "Value", o.PresetImage))))));
                setup.Add(new XElement(Ns + "UserData", new XElement(Ns + "ProductKey", new XElement(Ns + "Key")), o.SkipQuestions ? new XElement(Ns + "AcceptEula", "true") : null));
                if (o.BypassRequirements)
                    setup.Add(Commands(new[] { "BypassTPMCheck", "BypassSecureBootCheck", "BypassRAMCheck", "BypassCPUCheck", "BypassStorageCheck" }
                        .Select(n => $@"reg add HKLM\SYSTEM\Setup\LabConfig /v {n} /t REG_DWORD /d 1 /f")));
                pe.Add(Component("Microsoft-Windows-Setup", arch, [.. setup]));
            }
            if (pe.Count > 0) root.Add(Pass("windowsPE", [.. pe]));
        }

        var commands = new List<string>();
        if (local || o.SkipQuestions) commands.Add(@"reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OOBE /v BypassNRO /t REG_DWORD /d 1 /f");
        if (o.AutoLogon && local) commands.Add(@"reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v EnableFirstLogonAnimation /t REG_DWORD /d 0 /f");
        if (o.Light) commands.Add(SetupScripts.Run("Light"));
        if (degdid || playbook) commands.Add(SetupScripts.Run("Unpack"));

        var specialize = new List<XElement>();
        if (commands.Count > 0) specialize.Add(Component("Microsoft-Windows-Deployment", arch, Commands(commands)));
        if (o.ComputerName.Length > 0 || o.Regional is { TimeZone.Length: > 0 })
            specialize.Add(Component("Microsoft-Windows-Shell-Setup", arch,
                o.ComputerName.Length > 0 ? new XElement(Ns + "ComputerName", o.ComputerName) : null!,
                o.Regional is { TimeZone.Length: > 0 } zone ? new XElement(Ns + "TimeZone", zone.TimeZone) : null!));
        if (specialize.Count > 0) root.Add(Pass("specialize", [.. specialize]));

        var oobe = new List<XElement>();
        if (region is { } r)
            oobe.Add(Component("Microsoft-Windows-International-Core", arch,
                new XElement(Ns + "InputLocale", r.InputLocale),
                new XElement(Ns + "SystemLocale", r.SystemLocale),
                known ? new XElement(Ns + "UILanguage", language) : null!,
                new XElement(Ns + "UserLocale", r.UserLocale)));
        var shell = new List<XElement>();
        if (local && o.AutoLogon)
            shell.Add(new XElement(Ns + "AutoLogon", Secret("Password", o.Password), new XElement(Ns + "Enabled", "true"), new XElement(Ns + "LogonCount", 1), new XElement(Ns + "Username", o.UserName)));
        var first = new List<string>();
        // Автоматический вход нужен ровно один раз. Пароль не должен оставаться ни в реестре, ни в файле ответов.
        if (local && o.AutoLogon)
            first.Add(@"cmd /c reg add ""HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"" /v AutoAdminLogon /t REG_SZ /d 0 /f & reg delete ""HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"" /v DefaultPassword /f & reg delete ""HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"" /v AutoLogonCount /f");
        if (o.Password.Length > 0) first.Add(@"cmd /c del /f /q ""%windir%\Panther\unattend.xml"" ""%windir%\Panther\unattend-original.xml""");
        if (playbook) first.Add(SetupScripts.Start("start-playbook"));
        if (degdid) first.Add(SetupScripts.Start("start-degdid"));
        if (local && first.Count > 0)
            shell.Add(new XElement(Ns + "FirstLogonCommands", first.Select((c, i) => new XElement(Ns + "SynchronousCommand", new XAttribute(Wcm + "action", "add"),
                new XElement(Ns + "CommandLine", c), new XElement(Ns + "Order", i + 1)))));
        if (o.SkipQuestions)
            shell.Add(new XElement(Ns + "OOBE",
                new XElement(Ns + "HideEULAPage", "true"),
                new XElement(Ns + "HideOnlineAccountScreens", local ? "true" : "false"),
                new XElement(Ns + "HideWirelessSetupInOOBE", local ? "true" : "false"),
                new XElement(Ns + "ProtectYourPC", "3")));
        if (local)
            shell.Add(new XElement(Ns + "UserAccounts", new XElement(Ns + "LocalAccounts",
                new XElement(Ns + "LocalAccount", new XAttribute(Wcm + "action", "add"),
                    Secret("Password", o.Password),
                    new XElement(Ns + "DisplayName", o.UserName),
                    new XElement(Ns + "Group", "Administrators"),
                    new XElement(Ns + "Name", o.UserName)))));
        if (shell.Count > 0) oobe.Add(Component("Microsoft-Windows-Shell-Setup", arch, [.. shell]));
        if (oobe.Count > 0) root.Add(Pass("oobeSystem", [.. oobe]));
        if (o.Light || degdid || playbook) root.Add(SetupScripts.Extensions(o.Light, degdid, playbook ? o.Playbook : null));

        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" + root;
    }

    /// <summary>Те же ограничения на имя, что и в самой Windows.</summary>
    public static string? ValidateUserName(string name)
    {
        if (name.Length == 0) return null;
        if (name.Length > 20) return T("Имя пользователя не длиннее 20 символов.");
        if (name.IndexOfAny(['"', '/', '\\', '[', ']', ':', ';', '|', '=', ',', '+', '*', '?', '<', '>', '@', '%']) >= 0) return T("В имени есть недопустимые символы.");
        if (name.All(c => c is '.' or ' ') || name != name.Trim() || name.EndsWith('.')) return T("Имя не может начинаться с пробела или заканчиваться пробелом либо точкой.");
        string[] reserved = ["administrator", "администратор", "guest", "гость", "defaultaccount", "system", "система", "none", "user0", "wdagutilityaccount", "defaultuser0", "con", "prn", "aux", "nul"];
        return reserved.Contains(name.ToLowerInvariant()) ? T("Это имя занято самой Windows. Придумайте другое.") : null;
    }

    /// <summary>Сетевое имя компьютера: до 15 латинских букв, цифр и дефисов.</summary>
    public static string? ValidateComputerName(string name) =>
        name.Length == 0 || (Regex.IsMatch(name, "^[A-Za-z0-9]([A-Za-z0-9-]{0,13}[A-Za-z0-9])?$") && !name.All(char.IsAsciiDigit)) ? null
            : T("Имя компьютера: до 15 латинских букв, цифр и дефисов, не одни цифры.");

    public static string? ValidatePassword(string password) =>
        password.Length > 127 ? T("Пароль не длиннее 127 символов.") : password.Any(char.IsControl) ? T("В пароле есть недопустимые символы.") : null;

    /// <summary>Так пароль записывает и сама Microsoft: это не шифрование, а защита от случайного взгляда.</summary>
    static XElement Secret(string element, string value) => value.Length == 0
        ? new XElement(Ns + element, new XElement(Ns + "Value"), new XElement(Ns + "PlainText", "true"))
        : new XElement(Ns + element, new XElement(Ns + "Value", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(value + element))), new XElement(Ns + "PlainText", "false"));

    static XElement Pass(string name, params XElement[] components) => new(Ns + "settings", new XAttribute("pass", name), components);

    static XElement Component(string name, string arch, params XElement[] content) => new(Ns + "component",
        new XAttribute("name", name), new XAttribute("processorArchitecture", arch), new XAttribute("publicKeyToken", "31bf3856ad364e35"),
        new XAttribute("language", "neutral"), new XAttribute("versionScope", "nonSxS"), content);

    static XElement Commands(IEnumerable<string> commands) => new(Ns + "RunSynchronous", commands.Select((c, i) =>
        new XElement(Ns + "RunSynchronousCommand", new XAttribute(Wcm + "action", "add"), new XElement(Ns + "Order", i + 1), new XElement(Ns + "Path", c))));
}
