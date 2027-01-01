using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Nakat.Core.Native;

namespace Nakat.Core.Deploy;

/// <summary>Подходит ли этот компьютер под требования Windows 11, которые проверяет установщик Microsoft.</summary>
public sealed partial record Compatibility(int TpmVersion, bool Uefi, long Memory, int Cores, bool Instructions)
{
    [StructLayout(LayoutKind.Sequential)]
    struct TpmInfo { public uint StructVersion, TpmVersion, Interface, Revision; }

    [LibraryImport("tbs.dll")]
    private static partial uint Tbsi_GetDeviceInfo(uint size, out TpmInfo info);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPhysicallyInstalledSystemMemory(out ulong kilobytes);

    public static Compatibility Current()
    {
        int tpm = 0;
        try { if (Tbsi_GetDeviceInfo(16, out TpmInfo info) == 0) tpm = (int)info.TpmVersion; }
        catch (DllNotFoundException) { }
        Kernel32.GetFirmwareType(out int firmware);
        long memory = GetPhysicallyInstalledSystemMemory(out ulong kb) ? (long)kb * 1024 : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return new Compatibility(tpm, firmware == 2, memory, Environment.ProcessorCount, Sse42.IsSupported && Popcnt.IsSupported);
    }

    /// <summary>Чего не хватает. Модель процессора не сверяем: её список Microsoft меняет, и проверить его без сети нельзя.</summary>
    public IReadOnlyList<string> Missing()
    {
        var list = new List<string>();
        if (TpmVersion < 2) list.Add("TPM 2.0");
        if (!Uefi) list.Add("UEFI");
        if (Memory < 3_900_000_000) list.Add(T("4 ГБ памяти"));
        if (Cores < 2) list.Add(T("два ядра процессора"));
        return list;
    }

    /// <summary>Без SSE4.2 и POPCNT Windows 11 начиная с 24H2 не запускается, и никакой обход не поможет.</summary>
    public bool CannotRun(int build) => build >= 26100 && !Instructions;
}
