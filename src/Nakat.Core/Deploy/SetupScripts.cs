using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Nakat.Core.Common;

namespace Nakat.Core.Deploy;

/// <summary>
/// Сценарии, которые Windows выполняет сама при установке. Лежат внутри файла ответов: Windows кладёт его в Panther,
/// поэтому один и тот же способ работает и для флешки, и для установки на диск.
/// </summary>
static class SetupScripts
{
    static readonly XNamespace Ns = "https://schemas.nakat/setup-scripts";

    /// <summary>Команда прохода specialize. Должна быть короче 259 знаков, поэтому вся работа — в самих сценариях.</summary>
    public static string Run(string name) =>
        $"powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"$x=New-Object xml;$x.Load($env:windir+'\\Panther\\unattend.xml');&([scriptblock]::Create($x.unattend.Extensions.{name}));exit 0\"";

    /// <summary>
    /// Папка внутри Windows: менять файлы в ней могут только администраторы.
    /// Архивы плейбука при установке с флешки берём с неё самой: в это время она ещё вставлена.
    /// </summary>
    const string Unpack = """
        $folder = "$env:windir\Setup\Nakat"
        New-Item -ItemType Directory -Force $folder | Out-Null
        $files = @($x.unattend.Extensions.ChildNodes | Where-Object { $_.LocalName -eq 'File' })
        foreach ($f in $files) { Set-Content -LiteralPath (Join-Path $folder $f.GetAttribute('name')) -Value $f.InnerText -Encoding UTF8 }
        if ($files | Where-Object { $_.GetAttribute('name') -eq 'playbook.json' }) {
            foreach ($name in 'ame-engine.zip', 'playbook.apbx') {
                if (Test-Path -LiteralPath "$folder\$name") { continue }
                foreach ($drive in [IO.DriveInfo]::GetDrives()) {
                    $from = Join-Path $drive.Name "nakat\$name"
                    if ($drive.IsReady -and (Test-Path -LiteralPath $from)) { Copy-Item -LiteralPath $from -Destination $folder; break }
                }
            }
        }
        """;

    public static string Start(string script) => $@"cmd /c powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""%windir%\Setup\Nakat\{script}.ps1"" -Register";

    public static XElement Extensions(bool light, bool degdid, PlaybookSetup? playbook)
    {
        var root = new XElement(Ns + "Extensions");
        if (light) root.Add(new XElement(Ns + "Light", Loc.Resource("light.ps1")));
        if (degdid || playbook is not null) root.Add(new XElement(Ns + "Unpack", Unpack));
        if (degdid) root.Add(Packed("degdid.ps1", Loc.Resource("degdid.ps1")), Packed("start-degdid.ps1", Loc.Resource("start-degdid.ps1")), Packed("LICENSE-deGDID.txt", Loc.Resource("degdid-license.txt")));
        if (playbook is not null) root.Add(Packed("start-playbook.ps1", Localized("start-playbook.ps1")), Packed("playbook.json", JsonSerializer.Serialize(playbook, SetupJson.Default.PlaybookSetup)));
        return root;
    }

    /// <summary>Текст для человека отмечен в сценарии как @@русский текст@@ внутри одинарных кавычек.</summary>
    internal static string Localized(string resource) => Regex.Replace(Loc.Resource(resource), "@@(.+?)@@", m => T(m.Groups[1].Value).Replace("'", "''"));

    static XElement Packed(string name, string text) => new(Ns + "File", new XAttribute("name", name), text);
}
