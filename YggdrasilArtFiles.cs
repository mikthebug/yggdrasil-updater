using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Server.Yggdrasil.MapPatch;

// Own art. Shared by the server, which builds the patch, and
// the player's updater, which applies it, so both make identical files from the same stock files:
// - UOP archives (artLegacyMUL.uop, gumpartLegacyMUL.uop): our entries are appended to a copy of the stock file as
//   one extra block linked from the last stock block. The stock bytes never change, so the patch only carries ours.
// - Item art and gump art encoders (UO's run-length formats, 15-bit colour, 0 = transparent).
// - tiledata.mul: one 41-byte item entry per new item, written in place.
// - animdata.mul: one 68-byte entry per animation (spell effects), written in place.
// - anim.mul, anim.idx and mobtypes.txt: creatures of our own, all added at the end.
// - Pictures put together from the player's own: the patch carries only the number of the game's picture and
//   what we add to it, never the game's picture itself.
// - Equipconv.def: our lines added at the end.
// - ClassicUO's buff table (Data/Client/buff.txt): the client's own 189 icons, then ours.
public static class YggdrasilArtFiles
{
    public const int UopEntrySize = 34;
    public const int TileLandBlocks = 512;
    public const int TileLandEntrySize = 30;
    public const int TileItemEntrySize = 41;

    public static string ArtName(int itemId) => $"build/artlegacymul/{0x4000 + itemId:D8}.tga";

    public static string GumpName(int gumpId) => $"build/gumpartlegacymul/{gumpId:D8}.tga";

    // The client's file-name hash (Bob Jenkins' hashlittle2, as Mythic uses it).
    public static ulong Hash(string name)
    {
        var s = Encoding.ASCII.GetBytes(name.ToLowerInvariant());
        var n = s.Length;
        uint eax = 0, ecx, edx, ebx, esi, edi;
        ebx = edi = esi = (uint)n + 0xDEADBEEF;
        var i = 0;
        for (; i + 12 < n; i += 12)
        {
            edi += (uint)(s[i + 7] << 24 | s[i + 6] << 16 | s[i + 5] << 8 | s[i + 4]);
            esi += (uint)(s[i + 11] << 24 | s[i + 10] << 16 | s[i + 9] << 8 | s[i + 8]);
            edx = (uint)(s[i + 3] << 24 | s[i + 2] << 16 | s[i + 1] << 8 | s[i]) - esi;
            edx = (edx + ebx) ^ (esi >> 28) ^ (esi << 4);
            esi += edi;
            edi = (edi - edx) ^ (edx >> 26) ^ (edx << 6);
            edx += esi;
            esi = (esi - edi) ^ (edi >> 24) ^ (edi << 8);
            edi += edx;
            ebx = (edx - esi) ^ (esi >> 16) ^ (esi << 16);
            esi += edi;
            edi = (edi - ebx) ^ (ebx >> 13) ^ (ebx << 19);
            ebx += esi;
            esi = (esi - edi) ^ (edi >> 28) ^ (edi << 4);
            edi += ebx;
        }

        var r = n - i;
        if (r <= 0)
        {
            return ((ulong)esi << 32) | eax;
        }

        if (r >= 12) { esi += (uint)s[i + 11] << 24; }
        if (r >= 11) { esi += (uint)s[i + 10] << 16; }
        if (r >= 10) { esi += (uint)s[i + 9] << 8; }
        if (r >= 9) { esi += s[i + 8]; }
        if (r >= 8) { edi += (uint)s[i + 7] << 24; }
        if (r >= 7) { edi += (uint)s[i + 6] << 16; }
        if (r >= 6) { edi += (uint)s[i + 5] << 8; }
        if (r >= 5) { edi += s[i + 4]; }
        if (r >= 4) { ebx += (uint)s[i + 3] << 24; }
        if (r >= 3) { ebx += (uint)s[i + 2] << 16; }
        if (r >= 2) { ebx += (uint)s[i + 1] << 8; }
        ebx += s[i];

        esi = (esi ^ edi) - ((edi >> 18) ^ (edi << 14));
        ecx = (esi ^ ebx) - ((esi >> 21) ^ (esi << 11));
        edi = (edi ^ ecx) - ((ecx >> 7) ^ (ecx << 25));
        esi = (esi ^ edi) - ((edi >> 16) ^ (edi << 16));
        edx = (esi ^ ecx) - ((esi >> 28) ^ (esi << 4));
        edi = (edi ^ edx) - ((edx >> 18) ^ (edx << 14));
        eax = (esi ^ edi) - ((edi >> 8) ^ (edi << 24));
        return ((ulong)edi << 32) | eax;
    }

    // ---- UOP ----

    // Every entry hash in a UOP file, for checking a name is free.
    public static HashSet<ulong> UopHashes(Stream stream)
    {
        var hashes = new HashSet<ulong>();
        Span<byte> head = stackalloc byte[28];
        stream.Position = 0;
        stream.ReadExactly(head);
        var next = BinaryPrimitives.ReadInt64LittleEndian(head[12..]);
        var entry = new byte[UopEntrySize];
        Span<byte> blockHead = stackalloc byte[12];
        while (next != 0)
        {
            stream.Position = next;
            stream.ReadExactly(blockHead);
            var files = BinaryPrimitives.ReadInt32LittleEndian(blockHead);
            next = BinaryPrimitives.ReadInt64LittleEndian(blockHead[4..]);
            for (var i = 0; i < files; i++)
            {
                stream.ReadExactly(entry);
                if (BinaryPrimitives.ReadInt64LittleEndian(entry) != 0)
                {
                    hashes.Add(BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(20)));
                }
            }
        }

        return hashes;
    }

    // Copies the stock archive to outPath and appends the entries (uncompressed) as one more block. Names already in
    // the archive are refused, so a stock image is never shadowed.
    // lengths: the entries' sizes unpacked, when they come zlib-packed.
    public static void AppendUop(
        string stockPath, string outPath, IReadOnlyList<(string Name, byte[] Data)> entries, IReadOnlyList<int> lengths = null
    )
    {
        var temp = outPath + ".tmp";
        File.Copy(stockPath, temp, true);
        using (var stream = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite))
        {
            var taken = UopHashes(stream);

            // Find the last block.
            Span<byte> head = stackalloc byte[28];
            stream.Position = 0;
            stream.ReadExactly(head);
            var count = BinaryPrimitives.ReadInt32LittleEndian(head[24..]);
            long last = BinaryPrimitives.ReadInt64LittleEndian(head[12..]);
            Span<byte> blockHead = stackalloc byte[12];
            while (true)
            {
                stream.Position = last;
                stream.ReadExactly(blockHead);
                var next = BinaryPrimitives.ReadInt64LittleEndian(blockHead[4..]);
                if (next == 0)
                {
                    break;
                }

                last = next;
            }

            // Our data, then our block.
            stream.Position = stream.Length;
            var offsets = new long[entries.Count];
            for (var i = 0; i < entries.Count; i++)
            {
                if (!taken.Add(Hash(entries[i].Name)))
                {
                    throw new InvalidDataException($"{entries[i].Name} is already in {Path.GetFileName(stockPath)}.");
                }

                offsets[i] = stream.Position;
                stream.Write(entries[i].Data);
            }

            var block = stream.Position;
            var buffer = new byte[12 + entries.Count * UopEntrySize];
            BinaryPrimitives.WriteInt32LittleEndian(buffer, entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                var e = buffer.AsSpan(12 + i * UopEntrySize, UopEntrySize);
                var length = entries[i].Data.Length;
                BinaryPrimitives.WriteInt64LittleEndian(e, offsets[i]);
                BinaryPrimitives.WriteInt32LittleEndian(e[8..], 0);       // header length
                BinaryPrimitives.WriteInt32LittleEndian(e[12..], length); // compressed
                BinaryPrimitives.WriteInt32LittleEndian(e[16..], lengths?[i] ?? length); // decompressed
                BinaryPrimitives.WriteUInt64LittleEndian(e[20..], Hash(entries[i].Name));
                BinaryPrimitives.WriteUInt32LittleEndian(e[28..], Adler32(entries[i].Data));
                BinaryPrimitives.WriteInt16LittleEndian(e[32..], (short)(lengths == null ? 0 : 1)); // 1: zlib
            }

            stream.Write(buffer);

            // Link it and count it.
            Span<byte> link = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(link, block);
            stream.Position = last + 4;
            stream.Write(link);
            Span<byte> total = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(total, count + entries.Count);
            stream.Position = 24;
            stream.Write(total);
        }

        File.Move(temp, outPath, true);
    }

    // One entry of the archive, unpacked as the client does it: 0 plain, 1 zlib, 3 zlib over Mythic's own packing.
    public static byte[] ReadUop(Stream stream, string name)
    {
        var wanted = Hash(name);
        Span<byte> head = stackalloc byte[28];
        stream.Position = 0;
        stream.ReadExactly(head);
        var next = BinaryPrimitives.ReadInt64LittleEndian(head[12..]);
        Span<byte> blockHead = stackalloc byte[12];
        while (next != 0)
        {
            stream.Position = next;
            stream.ReadExactly(blockHead);
            next = BinaryPrimitives.ReadInt64LittleEndian(blockHead[4..]);
            var block = new byte[BinaryPrimitives.ReadInt32LittleEndian(blockHead) * UopEntrySize];
            stream.ReadExactly(block);
            for (var at = 0; at < block.Length; at += UopEntrySize)
            {
                var e = block.AsSpan(at, UopEntrySize);
                var offset = BinaryPrimitives.ReadInt64LittleEndian(e);
                if (offset == 0 || BinaryPrimitives.ReadUInt64LittleEndian(e[20..]) != wanted)
                {
                    continue;
                }

                var data = new byte[BinaryPrimitives.ReadInt32LittleEndian(e[12..])];
                stream.Position = offset + BinaryPrimitives.ReadInt32LittleEndian(e[8..]);
                stream.ReadExactly(data);
                var packing = BinaryPrimitives.ReadInt16LittleEndian(e[32..]);
                if (packing == 0)
                {
                    return data;
                }

                if (packing is not (1 or 3))
                {
                    throw new InvalidDataException($"{name} is packed in a way this program doesn't know.");
                }

                using var zlib = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress);
                using var plain = new MemoryStream();
                zlib.CopyTo(plain);
                return packing == 1 ? plain.ToArray() : UnpackMythic(plain.ToArray());
            }
        }

        throw new InvalidDataException($"{name} is not in the archive.");
    }

    // Move-to-front, then the block sort the client uses.
    private static byte[] UnpackMythic(byte[] packed)
    {
        const int Tables = 1024;
        if (packed.Length < Tables + 5)
        {
            throw new InvalidDataException("A packed picture is too short.");
        }

        var recent = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            recent[i] = (byte)i;
        }

        var data = new byte[packed.Length - 4];
        for (var i = 0; i < data.Length; i++)
        {
            var index = packed[i + 4];
            var value = recent[index];
            Array.Copy(recent, 0, recent, 1, index);
            recent[0] = value;
            data[i] = value;
        }

        var counts = new int[256];
        var length = 0L;
        var used = 0;
        for (var i = 0; i < 256; i++)
        {
            counts[i] = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i * 4));
            if (counts[i] < 0)
            {
                throw new InvalidDataException("A packed picture is damaged.");
            }

            length += counts[i];
            used += counts[i] > 0 ? 1 : 0;
        }

        if (length > 64 * 1024 * 1024)
        {
            throw new InvalidDataException("A packed picture is damaged.");
        }

        // The most frequent value first; of two as frequent, the lower one.
        var order = new int[256];
        for (var i = 0; i < 256; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (a, b) => counts[a] != counts[b] ? counts[b].CompareTo(counts[a]) : a.CompareTo(b));

        var symbols = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            symbols[i] = (byte)i;
        }

        var from = new int[256];
        var to = new int[256];
        var start = 0;
        for (var i = 0; i < used; i++)
        {
            var symbol = order[i];
            symbols[data[Tables + start]] = (byte)symbol;
            from[symbol] = start + 1;
            start += counts[symbol];
            to[symbol] = start;
        }

        var result = new byte[length];
        var left = used;
        var current = symbols[0];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = current;
            if (from[current] >= to[current])
            {
                if (left > 0)
                {
                    left--;
                    Array.Copy(symbols, 1, symbols, 0, left);
                    current = symbols[0];
                }

                continue;
            }

            var index = data[Tables + from[current]++];
            if (index != 0)
            {
                Array.Copy(symbols, 1, symbols, 0, index);
                symbols[index] = current;
                current = symbols[0];
            }
        }

        return result;
    }

    // MultiCollection.uop: house foundations.
    public const string MultiFile = "MultiCollection.uop";

    public static string MultiName(int id) => $"build/multicollection/{id:D6}.bin";

    private static uint Adler32(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        foreach (var x in data)
        {
            a = (a + x) % 65521;
            b = (b + a) % 65521;
        }

        return (b << 16) | a;
    }

    // ---- images ----

    // 8-bit RGBA (as a PNG decodes) to UO's 15-bit colour; fully transparent pixels are 0. Pure black becomes the
    // darkest non-zero colour, since 0 means transparent.
    public static ushort Colour(byte r, byte g, byte b, byte a)
    {
        if (a < 128)
        {
            return 0;
        }

        var c = (ushort)((r >> 3) << 10 | (g >> 3) << 5 | (b >> 3));
        return c == 0 ? (ushort)1 : c;
    }

    // Item art: a 4-byte header, width and height, a line table (word offsets), then per line runs of
    // (skip, length, pixels) ended by (0, 0).
    public static byte[] EncodeItemArt(int width, int height, ReadOnlySpan<byte> rgba)
    {
        var lines = new List<ushort>[height];
        for (var y = 0; y < height; y++)
        {
            var line = lines[y] = [];
            var x = 0;
            var last = 0;
            while (x < width)
            {
                if (Pixel(rgba, width, x, y) == 0)
                {
                    x++;
                    continue;
                }

                var start = x;
                while (x < width && Pixel(rgba, width, x, y) != 0)
                {
                    x++;
                }

                line.Add((ushort)(start - last));
                line.Add((ushort)(x - start));
                for (var k = start; k < x; k++)
                {
                    line.Add(Pixel(rgba, width, k, y));
                }

                last = x;
            }

            line.Add(0);
            line.Add(0);
        }

        var words = new List<ushort>();
        var table = new ushort[height];
        foreach (var (line, y) in Indexed(lines))
        {
            table[y] = (ushort)words.Count;
            words.AddRange(line);
        }

        var bytes = new byte[8 + height * 2 + words.Count * 2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6), (ushort)height);
        for (var y = 0; y < height; y++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8 + y * 2), table[y]);
        }

        for (var i = 0; i < words.Count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8 + height * 2 + i * 2), words[i]);
        }

        return bytes;
    }

    // Gump art for a UOP entry: width and height (the entry's extra header), a line table (dword offsets), then per
    // line (colour, count) runs covering the whole width.
    public static byte[] EncodeGump(int width, int height, ReadOnlySpan<byte> rgba)
    {
        var pixels = new ushort[width * height];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = Pixel(rgba, width, i % width, i / width);
        }

        return EncodeGump(width, height, pixels);
    }

    private static byte[] EncodeGump(int width, int height, ushort[] pixels)
    {
        var runs = new List<(ushort Colour, ushort Count)>[height];
        for (var y = 0; y < height; y++)
        {
            var line = runs[y] = [];
            var x = 0;
            while (x < width)
            {
                var c = pixels[y * width + x];
                var start = x;
                while (x < width && pixels[y * width + x] == c)
                {
                    x++;
                }

                line.Add((c, (ushort)(x - start)));
            }
        }

        var dwords = 0;
        var table = new int[height];
        for (var y = 0; y < height; y++)
        {
            table[y] = height + dwords;
            dwords += runs[y].Count;
        }

        var bytes = new byte[8 + (height + dwords) * 4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), height);
        var p = 8;
        for (var y = 0; y < height; y++, p += 4)
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(p), table[y]);
        }

        foreach (var line in runs)
        {
            foreach (var (c, n) in line)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(p), c);
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(p + 2), n);
                p += 4;
            }
        }

        return bytes;
    }

    // A gump of the game's with a smaller picture of ours laid on it.
    public static byte[] OverlayGump(byte[] under, byte[] over, int left, int top)
    {
        var (width, height, pixels) = DecodeGump(under);
        var (w, h, ours) = DecodeGump(over);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (ours[y * w + x] != 0 && x + left >= 0 && x + left < width && y + top >= 0 && y + top < height)
                {
                    pixels[(y + top) * width + x + left] = ours[y * w + x];
                }
            }
        }

        return EncodeGump(width, height, pixels);
    }

    public static (int Width, int Height, ushort[] Pixels) DecodeGump(byte[] gump)
    {
        var width = BinaryPrimitives.ReadInt32LittleEndian(gump);
        var height = BinaryPrimitives.ReadInt32LittleEndian(gump.AsSpan(4));
        if (width is <= 0 or > 4096 || height is <= 0 or > 4096)
        {
            throw new InvalidDataException("A gump has no size.");
        }

        var pixels = new ushort[width * height];
        for (var y = 0; y < height; y++)
        {
            var p = 8 + BinaryPrimitives.ReadInt32LittleEndian(gump.AsSpan(8 + y * 4)) * 4;
            for (var x = 0; x < width && p + 4 <= gump.Length; p += 4)
            {
                var run = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(gump.AsSpan(p + 2)), width - x);
                if (run == 0)
                {
                    break;
                }

                pixels.AsSpan(y * width + x, run).Fill(BinaryPrimitives.ReadUInt16LittleEndian(gump.AsSpan(p)));
                x += run;
            }
        }

        return (width, height, pixels);
    }

    // Our lines at the end of the game's own Equipconv.def.
    public static void PatchEquipment(string stockPath, string outPath, IReadOnlyList<string> lines)
    {
        using var stream = new MemoryStream();
        stream.Write(File.ReadAllBytes(stockPath));
        foreach (var line in lines)
        {
            stream.Write("\r\n"u8);
            stream.Write(Encoding.ASCII.GetBytes(line));
        }

        stream.Write("\r\n"u8);
        File.WriteAllBytes(outPath + ".tmp", stream.ToArray());
        File.Move(outPath + ".tmp", outPath, true);
    }

    public const string EquipmentFile = "Equipconv.def";

    public static List<(string Name, byte[] Data)> ComposeItems(string stockPath, IReadOnlyList<(int Id, int From)> copies)
    {
        var entries = new List<(string, byte[])>(copies.Count);
        if (copies.Count > 0)
        {
            using var stream = File.OpenRead(stockPath);
            foreach (var (id, from) in copies)
            {
                entries.Add((ArtName(id), ReadUop(stream, ArtName(from))));
            }
        }

        return entries;
    }

    public static List<(string Name, byte[] Data)> ComposeGumps(
        string stockPath, IReadOnlyList<(int Id, int Under, int X, int Y, byte[] Data)> overlays
    )
    {
        var entries = new List<(string, byte[])>(overlays.Count);
        if (overlays.Count > 0)
        {
            using var stream = File.OpenRead(stockPath);
            var under = new Dictionary<int, byte[]>();
            foreach (var (id, number, x, y, data) in overlays)
            {
                if (!under.TryGetValue(number, out var gump))
                {
                    under[number] = gump = ReadUop(stream, GumpName(number));
                }

                entries.Add((GumpName(id), OverlayGump(gump, data, x, y)));
            }
        }

        return entries;
    }

    private static ushort Pixel(ReadOnlySpan<byte> rgba, int width, int x, int y)
    {
        var i = (y * width + x) * 4;
        return Colour(rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]);
    }

    private static IEnumerable<(T Item, int Index)> Indexed<T>(IEnumerable<T> items)
    {
        var i = 0;
        foreach (var item in items)
        {
            yield return (item, i++);
        }
    }

    // ---- tiledata ----

    public static long TileItemOffset(int itemId) =>
        (long)TileLandBlocks * (4 + 32 * TileLandEntrySize) + itemId / 32 * (4 + 32 * TileItemEntrySize) + 4 +
        itemId % 32 * TileItemEntrySize;

    // Copies the stock tiledata and writes our item entries in place.
    public static void PatchTileData(string stockPath, string outPath, IReadOnlyList<(int ItemId, byte[] Entry)> entries)
    {
        var temp = outPath + ".tmp";
        File.Copy(stockPath, temp, true);
        using (var stream = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite))
        {
            foreach (var (itemId, entry) in entries)
            {
                if (entry.Length != TileItemEntrySize || TileItemOffset(itemId) + TileItemEntrySize > stream.Length)
                {
                    throw new InvalidDataException($"tiledata entry 0x{itemId:X4} doesn't fit.");
                }

                stream.Position = TileItemOffset(itemId);
                stream.Write(entry);
            }
        }

        File.Move(temp, outPath, true);
    }

    // ---- animdata ----

    public const int AnimEntrySize = 68;
    public const int MaxAnimFrames = 64;

    // Blocks of eight entries behind a 4-byte header: 64 signed frame offsets, an unused byte, the frame count, the time
    // per frame (in 50 ms) and the start delay.
    public static long AnimOffset(int itemId) => (long)itemId * AnimEntrySize + 4 * (itemId / 8 + 1);

    // An animation that plays itemId, itemId + 1, ... in order.
    public static byte[] EncodeAnim(int frames, int interval)
    {
        if (frames is < 1 or > MaxAnimFrames || interval is < 1 or > 255)
        {
            throw new InvalidDataException($"An animation needs 1 to {MaxAnimFrames} frames and an interval of 1 to 255.");
        }

        var entry = new byte[AnimEntrySize];
        for (var i = 0; i < frames; i++)
        {
            entry[i] = (byte)i;
        }

        entry[65] = (byte)frames;
        entry[66] = (byte)interval;
        return entry;
    }

    // Copies the stock animdata and writes our entries in place; an entry the client already uses is refused.
    public static void PatchAnimData(string stockPath, string outPath, IReadOnlyList<(int ItemId, byte[] Entry)> entries)
    {
        var bytes = File.ReadAllBytes(stockPath);
        foreach (var (itemId, entry) in entries)
        {
            var offset = AnimOffset(itemId);
            if (entry.Length != AnimEntrySize || offset + AnimEntrySize > bytes.Length)
            {
                throw new InvalidDataException($"animdata entry 0x{itemId:X4} doesn't fit.");
            }

            if (bytes[offset + 65] != 0)
            {
                throw new InvalidDataException($"animdata entry 0x{itemId:X4} is already used.");
            }

            entry.CopyTo(bytes, offset);
        }

        var temp = outPath + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, outPath, true);
    }

    // ---- creatures ----

    public const string CreatureDataName = "anim.mul";
    public const string CreatureIndexName = "anim.idx";
    public const string CreatureTypesName = "mobtypes.txt";

    public const int CreatureIndexSize = 12;
    public const int CreatureBlocks = 110; // a monster's 22 actions in 5 directions

    // Worn and held things are kept in the same files, but as people move: 35 actions in 5 directions, in
    // the part of anim.idx that starts at number 400.
    public const int EquipmentBlocks = 175;
    private const int FirstEquipment = 400;
    private const int EquipmentStart = 35000;

    public static bool IsEquipment(int body) => body is >= FirstEquipment and < 1000;

    public static int BlocksOf(int body) => IsEquipment(body) ? EquipmentBlocks : CreatureBlocks;

    public static int FirstBlock(int body) =>
        IsEquipment(body) ? EquipmentStart + (body - FirstEquipment) * EquipmentBlocks : body * CreatureBlocks;

    // A creature's pictures as kept in git: a count, then (block, length, bytes). A block is action * 5 + direction, its
    // bytes as they stand in anim.mul.
    public static List<(int Block, byte[] Data)> ReadCreature(byte[] file, int maxBlocks = CreatureBlocks)
    {
        var blocks = new List<(int, byte[])>();
        var count = BinaryPrimitives.ReadInt32LittleEndian(file);
        var p = 4;
        for (var i = 0; i < count; i++)
        {
            var block = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(p));
            var length = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(p + 4));
            p += 8;
            if (block < 0 || block >= maxBlocks || length <= 0 || length > file.Length - p)
            {
                throw new InvalidDataException("The creature file is damaged.");
            }

            blocks.Add((block, file.AsSpan(p, length).ToArray()));
            p += length;
        }

        return blocks;
    }

    // Copies the three stock files and adds our creatures: pictures at the end of anim.mul, their places in anim.idx (made
    // longer as needed) and a MONSTER line each in mobtypes.txt. A number the client already uses is refused.
    public static void PatchCreatures(
        string stockData, string stockIndex, string stockTypes, string outFolder,
        IReadOnlyList<(int Body, List<(int Block, byte[] Data)> Blocks)> creatures
    )
    {
        var types = File.ReadAllBytes(stockTypes);
        var listed = new HashSet<string>();
        foreach (var line in Encoding.Latin1.GetString(types).Split('\n'))
        {
            var parts = line.Split((char[])null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
            {
                listed.Add(parts[0]);
            }
        }

        var index = File.ReadAllBytes(stockIndex);
        var stockLength = index.Length;
        foreach (var (body, _) in creatures)
        {
            var start = FirstBlock(body) * CreatureIndexSize;
            var size = BlocksOf(body) * CreatureIndexSize;
            var used = listed.Contains($"{body}");
            for (var p = start; !used && p < start + size && p + 8 <= stockLength; p += CreatureIndexSize)
            {
                used = BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(p)) != -1 &&
                       BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(p + 4)) > 0;
            }

            if (used)
            {
                throw new InvalidDataException($"number {body} is already used.");
            }

            var end = start + size;
            if (index.Length < end)
            {
                var old = index.Length;
                Array.Resize(ref index, end);
                index.AsSpan(old).Fill(0xFF); // -1: nothing here
            }
        }

        var dataOut = Path.Combine(outFolder, CreatureDataName);
        var indexOut = Path.Combine(outFolder, CreatureIndexName);
        var typesOut = Path.Combine(outFolder, CreatureTypesName);
        File.Copy(stockData, dataOut + ".tmp", true);
        using (var stream = new FileStream(dataOut + ".tmp", FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = stream.Length;
            foreach (var (body, blocks) in creatures)
            {
                foreach (var (block, data) in blocks)
                {
                    var entry = index.AsSpan((FirstBlock(body) + block) * CreatureIndexSize, CreatureIndexSize);
                    BinaryPrimitives.WriteInt32LittleEndian(entry, checked((int)stream.Position));
                    BinaryPrimitives.WriteInt32LittleEndian(entry[4..], data.Length);
                    BinaryPrimitives.WriteInt32LittleEndian(entry[8..], 0);
                    stream.Write(data);
                }
            }
        }

        File.WriteAllBytes(indexOut + ".tmp", index);
        using (var stream = File.Create(typesOut + ".tmp"))
        {
            stream.Write(types);
            foreach (var (body, _) in creatures)
            {
                stream.Write(Encoding.ASCII.GetBytes($"\r\n{body}\t{(IsEquipment(body) ? "EQUIPMENT" : "MONSTER")}\t0\r\n"));
            }
        }

        File.Move(dataOut + ".tmp", dataOut, true);
        File.Move(indexOut + ".tmp", indexOut, true);
        File.Move(typesOut + ".tmp", typesOut, true);
    }

    // ---- ClassicUO's buff table ----

    // ClassicUO's own table (BuffTable._defaultTable, checked against the shipped client 2026-12-18): icon 1001 + i
    // shows gump DefaultBuffTable[i]. A buff.txt replaces the whole table, so it repeats these first.
    public static readonly ushort[] DefaultBuffTable =
    [
        0x754C, 0x754A, 0x0000, 0x0000, 0x755E, 0x7549, 0x7551, 0x7556, 0x753A, 0x754D, 0x754E, 0x7565, 0x753B, 0x7543,
        0x7544, 0x7546, 0x755C, 0x755F, 0x7566, 0x7554, 0x7540, 0x7568, 0x754F, 0x7550, 0x7553, 0x753E, 0x755D, 0x7563,
        0x7562, 0x753F, 0x7559, 0x7557, 0x754B, 0x753D, 0x7561, 0x7558, 0x755B, 0x7560, 0x7541, 0x7545, 0x7552, 0x7569,
        0x7548, 0x755A, 0x753C, 0x7547, 0x7567, 0x7542, 0x758A, 0x758B, 0x758C, 0x758D, 0x0000, 0x758E, 0x094B, 0x094C,
        0x094D, 0x094E, 0x094F, 0x0950, 0x753E, 0x5011, 0x7590, 0x7591, 0x7592, 0x7593, 0x7594, 0x7595, 0x7596, 0x7598,
        0x7599, 0x759B, 0x759C, 0x759E, 0x759F, 0x75A0, 0x75A1, 0x75A3, 0x75A4, 0x75A5, 0x75A6, 0x75A7, 0x75C0, 0x75C1,
        0x75C2, 0x75C3, 0x75C4, 0x75F2, 0x75F3, 0x75F4, 0x75F5, 0x75F6, 0x75F7, 0x75F8, 0x75F9, 0x75FA, 0x75FB, 0x75FC,
        0x75FD, 0x75FE, 0x75FF, 0x7600, 0x7601, 0x7602, 0x7603, 0x7604, 0x7605, 0x7606, 0x7607, 0x7608, 0x7609, 0x760A,
        0x760B, 0x760C, 0x760D, 0x760E, 0x760F, 0x7610, 0x7611, 0x7612, 0x7613, 0x7614, 0x7615, 0x75C5, 0x75F6, 0x761B,
        0x9BC9, 0x9BB5, 0x9BDD, 0x9BC6, 0x9BCC, 0x9BBE, 0x9BBD, 0x9BCB, 0x9BC8, 0x9BBF, 0x9BCD, 0x9BC0, 0x9BCE, 0x9BC1,
        0x9BC7, 0x9BC2, 0x9BB7, 0x9BCA, 0x9BB6, 0x9BB8, 0x9BB9, 0x9BBA, 0x9BBB, 0x9BBC, 0x9BC3, 0x9BC4, 0x9BC5, 0x9BD2,
        0x9BD3, 0x9BD4, 0x9BD5, 0x9BD1, 0x9BD6, 0x9BD7, 0x9BCF, 0x9BD8, 0x9BD9, 0x9BDB, 0x9BDC, 0x9BDA, 0x9BD0, 0x9BDE,
        0x9BDF, 0xC349, 0xC34D, 0xC34E, 0xC34C, 0xC34B, 0xC34A, 0xC343, 0xC345, 0xC346, 0xC347, 0xC348, 0x9CDE, 0x5DE1,
        0x5DDF, 0x5DE3, 0x5DE5, 0x5DE4, 0x5DE6, 0x5D51, 0x0951
    ];

    public const int FirstBuffIcon = 1001;

    // buff.txt: one decimal gump number per line (the client skips comment lines without using up an icon number).
    public static string BuffText(IReadOnlyDictionary<int, int> extraIcons)
    {
        var table = new List<int>(DefaultBuffTable.Length);
        foreach (var gump in DefaultBuffTable)
        {
            table.Add(gump);
        }

        foreach (var (icon, gump) in extraIcons)
        {
            var index = icon - FirstBuffIcon;
            while (table.Count <= index)
            {
                table.Add(0);
            }

            table[index] = gump;
        }

        var lines = new List<string>(table.Count + 1)
        {
            "# Yggdrasil buff icons, written by the Yggdrasil updater. ClassicUO's own icons first."
        };
        foreach (var gump in table)
        {
            lines.Add(gump.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return string.Join('\n', lines) + "\n";
    }
}
