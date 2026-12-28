using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Server.Yggdrasil.MapPatch;

// One map's land (map<n>LegacyMUL.uop) for the map patch's land painting. The land is 196-byte blocks in block order (blockX * blockHeight +
// blockY): a 4-byte header, then 64 tiles of art (ushort) and height (sbyte), row by row. In the UOP the blocks are
// cut into uncompressed chunks; each chunk's first int is its place in that order, which is how the server sorts them
// too. Painting changes only a tile's art, in place, so the edited file has exactly the stock file's size and layout:
// the server and the player's updater make the same bytes from the same stock file. A plain map<n>.mul (no UOP
// header) is one chunk. Reads go to the stock file on disk; only the painted tiles are kept in memory.
public sealed class YggdrasilLandFile : IDisposable
{
    internal const int BlockSize = 196;
    internal const int TileSize = 3;
    internal const int MaxLandArt = 0x3FFF;

    private const uint UopMagic = 0x50594D;

    private readonly FileStream _stream;
    private readonly (long Start, long Size)[] _chunks;
    private readonly Dictionary<int, int> _painted = [];

    public int BlockHeight { get; }
    public long BlockCount { get; }
    public int Painted => _painted.Count;

    private YggdrasilLandFile(FileStream stream, (long Start, long Size)[] chunks, int blockHeight)
    {
        _stream = stream;
        _chunks = chunks;
        BlockHeight = blockHeight;
        long total = 0;
        foreach (var (_, size) in chunks)
        {
            total += size;
        }

        BlockCount = total / BlockSize;
        if (blockHeight <= 0 || BlockCount < blockHeight)
        {
            stream.Dispose();
            throw new InvalidDataException("The land file does not match the map size.");
        }
    }

    public static YggdrasilLandFile Open(string path, int blockHeight)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            return new YggdrasilLandFile(stream, ReadChunks(stream), blockHeight);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // The UOP table: blocks of entries (offset, header length, compressed and real size, name hash, adler, flag),
    // chained by the next block's offset. Map files are never compressed.
    private static (long Start, long Size)[] ReadChunks(FileStream stream)
    {
        var reader = new BinaryReader(stream);
        stream.Position = 0;
        if (stream.Length < 28 || reader.ReadUInt32() != UopMagic)
        {
            return [(0, stream.Length)];
        }

        reader.ReadInt32(); // version
        reader.ReadUInt32(); // signature
        var next = reader.ReadInt64();
        var entries = new List<(long Start, long Size, int Order)>();
        var guard = 0;
        while (next != 0 && next < stream.Length && guard++ < 10000)
        {
            stream.Position = next;
            var count = reader.ReadInt32();
            next = reader.ReadInt64();
            for (var i = 0; i < count; i++)
            {
                var offset = reader.ReadInt64();
                var headerLength = reader.ReadInt32();
                var compressedLength = reader.ReadInt32();
                var length = reader.ReadInt32();
                reader.ReadUInt64(); // name hash
                reader.ReadUInt32(); // adler32
                var compressed = reader.ReadInt16() != 0;
                if (offset == 0 || length <= 0)
                {
                    continue;
                }

                if (compressed || compressedLength != length)
                {
                    throw new InvalidDataException("The land file has compressed chunks, which the map patch can't edit.");
                }

                entries.Add((offset + headerLength, length, 0));
            }
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var (start, size, _) = entries[i];
            stream.Position = start;
            entries[i] = (start, size, reader.ReadInt32());
        }

        entries.Sort((a, b) => a.Order.CompareTo(b.Order));
        var chunks = new (long Start, long Size)[entries.Count];
        for (var i = 0; i < chunks.Length; i++)
        {
            chunks[i] = (entries[i].Start, entries[i].Size);
        }

        return chunks;
    }

    public bool InMap(int x, int y) =>
        x >= 0 && y >= 0 && (y >> 3) < BlockHeight && (long)(x >> 3) * BlockHeight + (y >> 3) < BlockCount;

    private int TileIndex(int x, int y)
    {
        if (!InMap(x, y))
        {
            throw new ArgumentOutOfRangeException(nameof(x), $"({x}, {y}) is outside the map.");
        }

        // Fits an int for every map (the largest has 458,752 blocks of 64 tiles).
        return (int)(((long)(x >> 3) * BlockHeight + (y >> 3)) * 64 + ((y & 7) << 3) + (x & 7));
    }

    private long FileOffset(int tileIndex)
    {
        var logical = (long)(tileIndex / 64) * BlockSize + 4 + tileIndex % 64 * TileSize;
        foreach (var (start, size) in _chunks)
        {
            if (logical < size)
            {
                return start + logical;
            }

            logical -= size;
        }

        throw new InvalidDataException("The land file is shorter than the map.");
    }

    // The stock tile: its art and height.
    public (int Art, int Z) Stock(int x, int y)
    {
        Span<byte> tile = stackalloc byte[TileSize];
        _stream.Position = FileOffset(TileIndex(x, y));
        _stream.ReadExactly(tile);
        return (BinaryPrimitives.ReadUInt16LittleEndian(tile), (sbyte)tile[2]);
    }

    public int ArtAt(int x, int y) => _painted.TryGetValue(TileIndex(x, y), out var art) ? art : Stock(x, y).Art;

    // Paints a tile's art; its height stays. Painting the stock art back clears the change.
    public bool Paint(int x, int y, int art)
    {
        if (!InMap(x, y) || art is < 0 or > MaxLandArt)
        {
            return false;
        }

        var index = TileIndex(x, y);
        if (Stock(x, y).Art == art)
        {
            _painted.Remove(index);
        }
        else
        {
            _painted[index] = art;
        }

        return true;
    }

    public void ClearPaint()
    {
        _painted.Clear();
        _heights.Clear();
    }

    private readonly Dictionary<int, sbyte> _heights = new();

    // Sets the height of a tile's north corner. The stock height clears the change.
    public bool SetHeight(int x, int y, int z)
    {
        if (!InMap(x, y) || z is < sbyte.MinValue or > sbyte.MaxValue)
        {
            return false;
        }

        if (Stock(x, y).Z == z)
        {
            _heights.Remove(TileIndex(x, y));
        }
        else
        {
            _heights[TileIndex(x, y)] = (sbyte)z;
        }

        return true;
    }

    // The stock file byte for byte, with the painted tiles' art written over it.
    public void Write(Stream output)
    {
        _stream.Position = 0;
        _stream.CopyTo(output);
        Span<byte> art = stackalloc byte[2];
        foreach (var (index, value) in _painted)
        {
            output.Position = FileOffset(index);
            BinaryPrimitives.WriteUInt16LittleEndian(art, (ushort)value);
            output.Write(art);
        }

        foreach (var (index, z) in _heights)
        {
            output.Position = FileOffset(index) + 2;
            output.WriteByte((byte)z);
        }
    }

    // The stock land itself, whatever order the file keeps it in: the game's own patcher leaves the same map with a
    // different layout on different computers.
    public string ContentDigest()
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        foreach (var (start, size) in _chunks)
        {
            _stream.Position = start;
            for (var left = size; left > 0;)
            {
                var read = _stream.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                if (read == 0)
                {
                    throw new InvalidDataException("The land file is shorter than its table says.");
                }

                hash.AppendData(buffer, 0, read);
                left -= read;
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public void Dispose() => _stream.Dispose();
}
