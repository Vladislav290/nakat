using System.Text.Json.Serialization;
using Nakat.Core.Disks;

namespace Nakat.Core.Deploy;

/// <summary>Адрес раздела, который не зависит от букв: в WinPE буквы дисков другие.</summary>
public sealed record VolumeAddress(Guid PartitionId, uint DiskSignature, long Offset, long Length)
{
    public static VolumeAddress Of(DiskInfo disk, PartitionInfo partition) => new(partition.GptId, disk.Signature, partition.Offset, partition.Length);

    public (DiskInfo Disk, VolumeInfo Volume)? Find(IReadOnlyList<DiskInfo> disks)
    {
        foreach (DiskInfo d in disks)
            foreach (PartitionInfo p in d.Partitions)
            {
                bool match = PartitionId != Guid.Empty
                    ? p.GptId == PartitionId
                    : DiskSignature != 0 && d.Signature == DiskSignature && p.Offset == Offset && p.Length == Length;
                if (match && d.Volumes.FirstOrDefault(v => v.Offset == p.Offset) is { } volume) return (d, volume);
            }
        return null;
    }
}

/// <summary>Задание для среды WinPE. Лежит внутри неё самой, поэтому не зависит от состояния диска.</summary>
public sealed record ReinstallPlan
{
    public int Version { get; init; } = 1;
    public required VolumeAddress Os { get; init; }
    public required VolumeAddress System { get; init; }
    public required string Firmware { get; init; }
    public required string ImageFile { get; init; }
    public required int ImageIndex { get; init; }
    public required string EditionName { get; init; }
    public required string Architecture { get; init; }
    public string Language { get; init; } = "";
    /// <summary>Язык экрана установки.</summary>
    public string Interface { get; init; } = "ru";
    public required bool KeepOldFiles { get; init; }
    public required string OriginalIsoName { get; init; }
    public required SetupOptions Setup { get; init; }
    public required string PeEntry { get; init; }
    public required string PeOptions { get; init; }
    public string PreviousDefault { get; init; } = "";

    /// <summary>Рабочая папка в корне переустанавливаемого диска.</summary>
    public const string Folder = "$Nakat";
    /// <summary>Движок и файлы плейбука внутри рабочей папки.</summary>
    public const string Payload = "payload";
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ReinstallPlan))]
public sealed partial class PlanJson : JsonSerializerContext;
