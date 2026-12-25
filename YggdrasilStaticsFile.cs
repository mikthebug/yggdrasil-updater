using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Server.Yggdrasil.MapPatch;

// One map's statics (staidx<n>.mul + statics<n>.mul) in memory, for the map patch. The index has a 12-byte entry per 8x8 block, in block order
// (blockX * blockHeight + blockY): offset, length and an unused extra field; an empty block is (-1, -1, -1). The data
// is 7 bytes per static: art (ushort), x and y inside the block (byte), z (sbyte), hue (ushort). Stock files are written
// back to back in block order with no gaps, and Write does exactly the same, so the server and the player's updater
// produce identical files from the same stock files and edits.
public sealed class YggdrasilStaticsFile
{
    internal const int IndexEntrySize = 12;
    internal const int RecordSize = 7;

    // ClassicUO reads no more than this many statics from one block.
    internal const int MaxPerBlock = 1024;

    // X and Y are inside the block (0-7).
    public readonly record struct StaticRecord(int ItemID, int X, int Y, int Z, int Hue);

    private readonly byte[] _index;
    private readonly byte[] _data;
    private readonly Dictionary<int, List<StaticRecord>> _changed = [];

    public int BlockHeight { get; }
    public int BlockCount => _index.Length / IndexEntrySize;
    public int ChangedBlocks => _changed.Count;

    public YggdrasilStaticsFile(byte[] index, byte[] data, int blockHeight)
    {
        if (blockHeight <= 0 || index.Length % IndexEntrySize != 0 || index.Length / IndexEntrySize % blockHeight != 0)
        {
            throw new InvalidDataException("The statics index does not match the map size.");
        }

        _index = index;
        _data = data;
        BlockHeight = blockHeight;
    }

    public static YggdrasilStaticsFile Load(string indexPath, string dataPath, int blockHeight) =>
        new(File.ReadAllBytes(indexPath), File.ReadAllBytes(dataPath), blockHeight);

    public bool InMap(int x, int y) => x >= 0 && y >= 0 && (y >> 3) < BlockHeight && (x >> 3) * BlockHeight < BlockCount;

    private int BlockOf(int x, int y)
    {
        var block = (x >> 3) * BlockHeight + (y >> 3);
        if (!InMap(x, y))
        {
            throw new ArgumentOutOfRangeException(nameof(x), $"({x}, {y}) is outside the map.");
        }

        return block;
    }

    private (int Lookup, int Length, int Extra) Entry(int block)
    {
        var entry = _index.AsSpan(block * IndexEntrySize, IndexEntrySize);
        return (
            BinaryPrimitives.ReadInt32LittleEndian(entry),
            BinaryPrimitives.ReadInt32LittleEndian(entry[4..]),
            BinaryPrimitives.ReadInt32LittleEndian(entry[8..])
        );
    }

    private ReadOnlySpan<byte> OriginalBytes(int block)
    {
        var (lookup, length, _) = Entry(block);
        if (lookup < 0 || length <= 0 || lookup + length > _data.Length)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        return _data.AsSpan(lookup, length - length % RecordSize);
    }

    private List<StaticRecord> ReadBlock(int block)
    {
        var bytes = OriginalBytes(block);
        var list = new List<StaticRecord>(bytes.Length / RecordSize);
        for (var i = 0; i < bytes.Length; i += RecordSize)
        {
            list.Add(
                new StaticRecord(
                    BinaryPrimitives.ReadUInt16LittleEndian(bytes[i..]),
                    bytes[i + 2],
                    bytes[i + 3],
                    (sbyte)bytes[i + 4],
                    BinaryPrimitives.ReadUInt16LittleEndian(bytes[(i + 5)..])
                )
            );
        }

        return list;
    }

    private List<StaticRecord> Editable(int block)
    {
        if (!_changed.TryGetValue(block, out var list))
        {
            _changed[block] = list = ReadBlock(block);
        }

        return list;
    }

    // The statics on one spot, in file order.
    public List<StaticRecord> At(int x, int y)
    {
        var block = BlockOf(x, y);
        var source = _changed.TryGetValue(block, out var changed) ? changed : ReadBlock(block);
        var list = new List<StaticRecord>();
        foreach (var s in source)
        {
            if (s.X == (x & 7) && s.Y == (y & 7))
            {
                list.Add(s);
            }
        }

        return list;
    }

    // Removes the first static with this art, hue and height on the spot.
    public bool Remove(int x, int y, int z, int itemID, int hue)
    {
        var list = Editable(BlockOf(x, y));
        for (var i = 0; i < list.Count; i++)
        {
            var s = list[i];
            if (s.X == (x & 7) && s.Y == (y & 7) && s.Z == z && s.ItemID == itemID && s.Hue == hue)
            {
                list.RemoveAt(i);
                return true;
            }
        }

        return false;
    }

    public bool Add(int x, int y, int z, int itemID, int hue)
    {
        if (!InMap(x, y) || itemID is < 0 or > 0xFFFF || hue is < 0 or > 0xFFFF || z is < sbyte.MinValue or > sbyte.MaxValue)
        {
            return false;
        }

        var list = Editable(BlockOf(x, y));
        if (list.Count >= MaxPerBlock)
        {
            return false;
        }

        list.Add(new StaticRecord(itemID, x & 7, y & 7, z, hue));
        return true;
    }

    // Writes the whole map back to back in block order. Unchanged blocks are copied byte for byte.
    public void Write(Stream index, Stream data)
    {
        Span<byte> entry = stackalloc byte[IndexEntrySize];
        Span<byte> record = stackalloc byte[RecordSize];
        var offset = 0;

        for (var block = 0; block < BlockCount; block++)
        {
            var (_, _, extra) = Entry(block);
            int length;

            if (_changed.TryGetValue(block, out var list))
            {
                foreach (var s in list)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(record, (ushort)s.ItemID);
                    record[2] = (byte)s.X;
                    record[3] = (byte)s.Y;
                    record[4] = (byte)(sbyte)s.Z;
                    BinaryPrimitives.WriteUInt16LittleEndian(record[5..], (ushort)s.Hue);
                    data.Write(record);
                }

                length = list.Count * RecordSize;
                if (length > 0 && OriginalBytes(block).IsEmpty)
                {
                    extra = 0;
                }
            }
            else
            {
                var bytes = OriginalBytes(block);
                data.Write(bytes);
                length = bytes.Length;
            }

            if (length == 0)
            {
                BinaryPrimitives.WriteInt32LittleEndian(entry, -1);
                BinaryPrimitives.WriteInt32LittleEndian(entry[4..], -1);
                BinaryPrimitives.WriteInt32LittleEndian(entry[8..], -1);
            }
            else
            {
                BinaryPrimitives.WriteInt32LittleEndian(entry, offset);
                BinaryPrimitives.WriteInt32LittleEndian(entry[4..], length);
                BinaryPrimitives.WriteInt32LittleEndian(entry[8..], extra);
                offset += length;
            }

            index.Write(entry);
        }
    }
}
