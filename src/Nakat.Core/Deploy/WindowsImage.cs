using Nakat.Core.Flash;
using Nakat.Core.IO;
using Nakat.Core.Iso;
using Nakat.Core.Wim;

namespace Nakat.Core.Deploy;

/// <summary>Открытый ISO и всё, что о нём нужно знать окну и движкам.</summary>
public sealed class WindowsImage : IDisposable
{
    WindowsImage(IsoImage iso, WimFile? wim, string installPath)
    {
        Iso = iso;
        Wim = wim;
        InstallPath = installPath;
        Editions = wim?.Images.Where(i => i.IsWindows).ToList() ?? [];
    }

    public IsoImage Iso { get; }
    /// <summary>install.wim или install.esd. null, если это не установщик Windows.</summary>
    public WimFile? Wim { get; }
    public string InstallPath { get; }
    public IReadOnlyList<WimImageInfo> Editions { get; }
    public bool IsWindows => Editions.Count > 0;
    public FlashMode FlashMode => FlashPlanner.DetectMode(Iso);

    public static WindowsImage Open(string path)
    {
        IsoImage iso = IsoImage.Open(path);
        try
        {
            foreach (string prefix in new[] { "", "x64\\", "x86\\" })
                foreach (string name in new[] { "install.wim", "install.esd" })
                {
                    string inside = $"{prefix}sources\\{name}";
                    if (iso.OpenFile(inside) is { } reader) return new WindowsImage(iso, WimFile.Open(reader), inside);
                }
            return new WindowsImage(iso, null, "");
        }
        catch
        {
            iso.Dispose();
            throw;
        }
    }

    /// <summary>Короткое название для окна, например «Windows 11, сборка 26300.9457, x64».</summary>
    public string Title
    {
        get
        {
            if (Editions.Count == 0) return Iso.Label.Length > 0 ? Iso.Label : Path.GetFileNameWithoutExtension(Iso.Path);
            WimImageInfo e = Editions[0];
            string family = e.DisplayName.Contains("Server", StringComparison.OrdinalIgnoreCase) ? "Windows Server" : e.Version.Build >= 22000 ? "Windows 11" : e.Version.Major >= 10 ? "Windows 10" : $"Windows {e.Version.Major}.{e.Version.Minor}";
            return F($"{family}, сборка {e.Build}, {e.Architecture}");
        }
    }

    public bool NeedsRequirementBypass => Editions.Count > 0 && Editions[0].Version.Build >= 22000;

    public void Dispose() => Iso.Dispose();
}

/// <summary>Точка подключения встроенной библиотеки wimlib.</summary>
public static class Engine
{
    public static void UseLibrary(string path) => Native.Wimlib.LibraryPath = path;
    public static string Version => "wimlib " + Native.Wimlib.Version;
}
