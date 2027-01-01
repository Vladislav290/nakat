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

    /// <summary>Папка внутри Windows: менять файлы в ней могут только администраторы.</summary>
    const string Unpack = """
        $folder = "$env:windir\Setup\Nakat"
        New-Item -ItemType Directory -Force $folder | Out-Null
        $e = $x.unattend.Extensions
        Set-Content -LiteralPath "$folder\degdid.ps1" -Value $e.Degdid -Encoding UTF8
        Set-Content -LiteralPath "$folder\start-degdid.ps1" -Value $e.StartDegdid -Encoding UTF8
        Set-Content -LiteralPath "$folder\LICENSE-deGDID.txt" -Value $e.DegdidLicense -Encoding UTF8
        """;

    public const string Start = @"cmd /c powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""%windir%\Setup\Nakat\start-degdid.ps1"" -Register";

    public static XElement Extensions(bool light, bool degdid)
    {
        var root = new XElement(Ns + "Extensions");
        if (light) root.Add(Text("Light", "light.ps1"));
        if (degdid) root.Add(new XElement(Ns + "Unpack", Unpack), Text("Degdid", "degdid.ps1"), Text("StartDegdid", "start-degdid.ps1"), Text("DegdidLicense", "degdid-license.txt"));
        return root;
    }

    static XElement Text(string name, string resource) => new(Ns + name, Loc.Resource(resource));
}
