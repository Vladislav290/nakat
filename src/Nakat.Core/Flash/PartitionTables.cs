using System.IO.Hashing;
using System.Text;
using Nakat.Core.IO;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Nakat.Core.Flash;

/// <summary>Раздел в таблице флешки.</summary>
public readonly record struct FlashPartition(long Offset, long Length, byte MbrType, string Name);

public static class PartitionTables
{
    static readonly Guid BasicData = new("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");

    /// <summary>MBR: загружается и в UEFI, и в старом BIOS. Первый раздел активный.</summary>
    public static IEnumerable<DiskSegment> Mbr(IReadOnlyList<FlashPartition> partitions, int sectorSize)
    {
        var mbr = new byte[sectorSize];
        mbr[0] = 0xCD; mbr[1] = 0x18; mbr[2] = 0xF4; mbr[3] = 0xEB; mbr[4] = 0xFD;
        WriteUInt32LittleEndian(mbr.AsSpan(440), (uint)Random.Shared.Next(1, int.MaxValue));
        for (int i = 0; i < partitions.Count; i++)
        {
            FlashPartition p = partitions[i];
            Span<byte> e = mbr.AsSpan(446 + i * 16, 16);
            e[0] = (byte)(i == 0 ? 0x80 : 0);
            e[1] = 0xFE; e[2] = 0xFF; e[3] = 0xFF;
            e[4] = p.MbrType;
            e[5] = 0xFE; e[6] = 0xFF; e[7] = 0xFF;
            WriteUInt32LittleEndian(e[8..], checked((uint)(p.Offset / sectorSize)));
            WriteUInt32LittleEndian(e[12..], checked((uint)(p.Length / sectorSize)));
        }
        mbr[510] = 0x55; mbr[511] = 0xAA;
        yield return new DiskSegment(0, new MemoryReader(mbr), 0, mbr.Length);
    }

    /// <summary>GPT: только UEFI. Нужен для дисков больше 2 ТБ.</summary>
    public static IEnumerable<DiskSegment> Gpt(IReadOnlyList<FlashPartition> partitions, long diskSize, int sectorSize)
    {
        long last = diskSize / sectorSize - 1;
        int tableSectors = 128 * 128 / sectorSize;
        var table = new byte[tableSectors * sectorSize];
        for (int i = 0; i < partitions.Count; i++)
        {
            FlashPartition p = partitions[i];
            Span<byte> e = table.AsSpan(i * 128, 128);
            BasicData.TryWriteBytes(e);
            Guid.NewGuid().TryWriteBytes(e[16..]);
            WriteInt64LittleEndian(e[32..], p.Offset / sectorSize);
            WriteInt64LittleEndian(e[40..], (p.Offset + p.Length) / sectorSize - 1);
            Encoding.Unicode.GetBytes(p.Name).CopyTo(e[56..]);
        }
        uint tableCrc = Crc32.HashToUInt32(table);
        Guid disk = Guid.NewGuid();

        byte[] Header(long self, long other, long tableStart)
        {
            var h = new byte[sectorSize];
            "EFI PART"u8.CopyTo(h);
            WriteUInt32LittleEndian(h.AsSpan(8), 0x00010000);
            WriteUInt32LittleEndian(h.AsSpan(12), 92);
            WriteInt64LittleEndian(h.AsSpan(24), self);
            WriteInt64LittleEndian(h.AsSpan(32), other);
            WriteInt64LittleEndian(h.AsSpan(40), 2 + tableSectors);
            WriteInt64LittleEndian(h.AsSpan(48), last - 1 - tableSectors);
            disk.TryWriteBytes(h.AsSpan(56));
            WriteInt64LittleEndian(h.AsSpan(72), tableStart);
            WriteUInt32LittleEndian(h.AsSpan(80), 128);
            WriteUInt32LittleEndian(h.AsSpan(84), 128);
            WriteUInt32LittleEndian(h.AsSpan(88), tableCrc);
            WriteUInt32LittleEndian(h.AsSpan(16), Crc32.HashToUInt32(h.AsSpan(0, 92)));
            return h;
        }

        var mbr = new byte[sectorSize];
        mbr[447] = 0; mbr[448] = 2; mbr[449] = 0; mbr[450] = 0xEE; mbr[451] = 0xFF; mbr[452] = 0xFF; mbr[453] = 0xFF;
        WriteUInt32LittleEndian(mbr.AsSpan(454), 1);
        WriteUInt32LittleEndian(mbr.AsSpan(458), (uint)Math.Min(last, uint.MaxValue));
        mbr[510] = 0x55; mbr[511] = 0xAA;

        yield return new DiskSegment(0, new MemoryReader(mbr), 0, mbr.Length);
        yield return new DiskSegment(sectorSize, new MemoryReader(Header(1, last, 2)), 0, sectorSize);
        yield return new DiskSegment(2L * sectorSize, new MemoryReader(table), 0, table.Length);
        yield return new DiskSegment((last - tableSectors) * sectorSize, new MemoryReader(table), 0, table.Length);
        yield return new DiskSegment(last * sectorSize, new MemoryReader(Header(last, 1, last - tableSectors)), 0, sectorSize);
    }
}
