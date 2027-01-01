using System.Text.Json.Serialization;

namespace Nakat.Core.Deploy;

/// <summary>Что нужно знать о плейбуке AME в новой Windows. Сами файлы передаются отдельно, двумя архивами.</summary>
public sealed record PlaybookSetup(string Title, string Id, int Minutes, bool Internet, bool DefenderOff, string[] Options);

/// <summary>Архивы движка и плейбука: где лежат на флешке и в новой Windows.</summary>
public static class PlaybookFiles
{
    public const string Engine = "ame-engine.zip", Playbook = "playbook.apbx", UsbFolder = "nakat";

    /// <summary>Папка внутри Windows: менять файлы в ней могут только администраторы.</summary>
    public const string Folder = @"Windows\Setup\Nakat";

    public static void CopyTo(string from, string windowsRoot)
    {
        string to = Path.Combine(windowsRoot, Folder);
        Directory.CreateDirectory(to);
        foreach (string name in new[] { Engine, Playbook }) File.Copy(Path.Combine(from, name), Path.Combine(to, name), true);
    }
}

[JsonSerializable(typeof(PlaybookSetup))]
sealed partial class SetupJson : JsonSerializerContext;
