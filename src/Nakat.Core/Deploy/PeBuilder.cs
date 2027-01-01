using Nakat.Core.IO;
using Nakat.Core.Native;
using Nakat.Core.Wim;

namespace Nakat.Core.Deploy;

/// <summary>
/// Собирает загрузочную среду WinPE из boot.wim того же ISO и кладёт в неё программу переустановки.
/// Сам boot.wim в ISO не меняется, данные Windows не пережимаются.
/// </summary>
public static unsafe class PeBuilder
{
    const int AddNoAcls = 0x20;

    public static void Build(string sourceWim, string targetWim, IReadOnlyList<(string File, string Inside)> files)
    {
        int index;
        using (var reader = new FileReader(sourceWim))
        {
            WimFile info = WimFile.Open(reader);
            index = info.BootIndex > 0 ? info.BootIndex : info.ImageCount;
        }

        // Сначала отдельный файл с одним нужным образом. Пока он связан с исходным, wimlib не даёт его менять.
        nint source = 0, target = 0;
        try
        {
            Wimlib.Check(Wimlib.OpenWim(sourceWim, 0, out source), T("Не удалось открыть boot.wim"));
            Wimlib.Check(Wimlib.CreateNewWim((int)WimCompression.Lzx, out target), T("Не удалось создать образ WinPE"));
            Wimlib.Check(Wimlib.ExportImage(source, index, target, null, null, Wimlib.EXPORT_BOOT), T("Не удалось скопировать WinPE"));
            Wimlib.Check(Wimlib.Write(target, targetWim, Wimlib.ALL_IMAGES, 0, 0), T("Не удалось записать образ WinPE"));
        }
        finally
        {
            if (target != 0) Wimlib.Free(target);
            if (source != 0) Wimlib.Free(source);
        }

        // Затем дописываем в него программу и задание.
        nint image = 0;
        var pinned = new List<nint>();
        try
        {
            Wimlib.Check(Wimlib.OpenWim(targetWim, Wimlib.OPEN_WRITE_ACCESS, out image), T("Не удалось открыть образ WinPE"));

            char* Pin(string s)
            {
                nint p = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(s);
                pinned.Add(p);
                return (char*)p;
            }
            var commands = new Wimlib.UpdateCommand[files.Count];
            for (int i = 0; i < files.Count; i++)
                commands[i] = new Wimlib.UpdateCommand { Op = Wimlib.UPDATE_OP_ADD, SourceOrPath = Pin(files[i].File), WimTarget = Pin(files[i].Inside), Config = null, AddFlags = AddNoAcls };
            fixed (Wimlib.UpdateCommand* p = commands)
                Wimlib.Check(Wimlib.UpdateImage(image, 1, p, (nuint)commands.Length, 0), T("Не удалось добавить программу в WinPE"));
            Wimlib.Check(Wimlib.Overwrite(image, 0, 0), T("Не удалось сохранить образ WinPE"));
        }
        finally
        {
            if (image != 0) Wimlib.Free(image);
            foreach (nint p in pinned) System.Runtime.InteropServices.Marshal.FreeHGlobal(p);
        }
    }
}
