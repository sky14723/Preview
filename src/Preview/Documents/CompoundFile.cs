using System.Buffers.Binary;
using System.Text;

namespace Preview.Documents;

/// <summary>Minimal read-only reader for OLE Compound File Binary (the container used by .hwp, .doc, .xls, .ppt).</summary>
internal sealed class CompoundFile
{
    private const uint EndOfChain = 0xFFFFFFFE;
    private const uint FreeSector = 0xFFFFFFFF;

    private readonly byte[] _data;
    private readonly int _sectorSize;
    private readonly int _miniSectorSize;
    private readonly uint _miniCutoff;
    private readonly uint[] _fat;
    private readonly uint[] _miniFat;
    private readonly byte[] _miniStream;
    private readonly List<Entry> _entries = [];
    private readonly Dictionary<string, Entry> _byPath = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Entry(string Name, byte Type, uint Left, uint Right, uint Child, uint Start, ulong Size);

    public CompoundFile(byte[] data)
    {
        _data = data;
        ReadOnlySpan<byte> header = data.AsSpan(0, 512);
        if (!header[..8].SequenceEqual((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
        {
            throw new InvalidDataException("복합 문서(OLE) 형식이 아니에요.");
        }

        _sectorSize = 1 << BinaryPrimitives.ReadUInt16LittleEndian(header[0x1E..]);
        _miniSectorSize = 1 << BinaryPrimitives.ReadUInt16LittleEndian(header[0x20..]);
        uint firstDir = BinaryPrimitives.ReadUInt32LittleEndian(header[0x30..]);
        _miniCutoff = BinaryPrimitives.ReadUInt32LittleEndian(header[0x38..]);
        uint firstMiniFat = BinaryPrimitives.ReadUInt32LittleEndian(header[0x3C..]);
        uint firstDifat = BinaryPrimitives.ReadUInt32LittleEndian(header[0x44..]);

        // FAT sector list: 109 entries in the header, the rest in the DIFAT chain.
        var fatSectors = new List<uint>();
        for (int i = 0; i < 109; i++)
        {
            uint s = BinaryPrimitives.ReadUInt32LittleEndian(header[(0x4C + (i * 4))..]);
            if (s < 0xFFFFFFFA) fatSectors.Add(s);
        }

        uint difat = firstDifat;
        int perDifat = (_sectorSize / 4) - 1;
        for (int guard = 0; difat < 0xFFFFFFFA && guard < 100_000; guard++)
        {
            var sector = Sector(difat);
            for (int i = 0; i < perDifat; i++)
            {
                uint s = BinaryPrimitives.ReadUInt32LittleEndian(sector[(i * 4)..]);
                if (s < 0xFFFFFFFA) fatSectors.Add(s);
            }

            difat = BinaryPrimitives.ReadUInt32LittleEndian(sector[(perDifat * 4)..]);
        }

        int perSector = _sectorSize / 4;
        _fat = new uint[fatSectors.Count * perSector];
        for (int i = 0; i < fatSectors.Count; i++)
        {
            var sector = Sector(fatSectors[i]);
            for (int j = 0; j < perSector; j++) _fat[(i * perSector) + j] = BinaryPrimitives.ReadUInt32LittleEndian(sector[(j * 4)..]);
        }

        byte[] dir = ReadChain(firstDir, _fat, ulong.MaxValue);
        for (int off = 0; off + 128 <= dir.Length; off += 128)
        {
            var e = dir.AsSpan(off, 128);
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(e[0x40..]);
            string name = nameLen >= 2 ? Encoding.Unicode.GetString(e[..Math.Min(nameLen - 2, 62)]) : string.Empty;
            _entries.Add(new Entry(
                name,
                e[0x42],
                BinaryPrimitives.ReadUInt32LittleEndian(e[0x44..]),
                BinaryPrimitives.ReadUInt32LittleEndian(e[0x48..]),
                BinaryPrimitives.ReadUInt32LittleEndian(e[0x4C..]),
                BinaryPrimitives.ReadUInt32LittleEndian(e[0x74..]),
                BinaryPrimitives.ReadUInt64LittleEndian(e[0x78..]) & 0xFFFFFFFF));
        }

        if (_entries.Count == 0) throw new InvalidDataException("디렉터리가 비어 있어요.");
        var root = _entries[0];
        _miniStream = root.Start < 0xFFFFFFFA ? ReadChain(root.Start, _fat, root.Size) : [];
        byte[] miniFatBytes = firstMiniFat < 0xFFFFFFFA ? ReadChain(firstMiniFat, _fat, ulong.MaxValue) : [];
        _miniFat = new uint[miniFatBytes.Length / 4];
        for (int i = 0; i < _miniFat.Length; i++) _miniFat[i] = BinaryPrimitives.ReadUInt32LittleEndian(miniFatBytes.AsSpan(i * 4));

        Index(root.Child, string.Empty, 0);
    }

    public IEnumerable<string> StreamNames => _byPath.Where(kv => kv.Value.Type == 2).Select(kv => kv.Key);

    public byte[]? ReadStream(string path)
    {
        if (!_byPath.TryGetValue(path, out var entry) || entry.Type != 2) return null;
        if (entry.Size < _miniCutoff) return ReadMiniChain(entry.Start, entry.Size);
        return ReadChain(entry.Start, _fat, entry.Size);
    }

    private void Index(uint id, string prefix, int depth)
    {
        if (depth > 64) return;
        var stack = new Stack<uint>();
        var seen = new HashSet<uint>();
        stack.Push(id);
        while (stack.Count > 0)
        {
            uint cur = stack.Pop();
            if (cur >= _entries.Count || !seen.Add(cur)) continue;
            var e = _entries[(int)cur];
            stack.Push(e.Left);
            stack.Push(e.Right);
            string path = prefix + e.Name;
            _byPath[path] = e;
            if (e.Type == 1) Index(e.Child, path + "/", depth + 1);
        }
    }

    private ReadOnlySpan<byte> Sector(uint id)
    {
        long offset = ((long)id + 1) * _sectorSize;
        if (offset < 0 || offset + _sectorSize > _data.Length)
        {
            // Truncated last sector: return what exists.
            if (offset >= _data.Length) throw new InvalidDataException("손상된 파일이에요.");
            return _data.AsSpan((int)offset);
        }

        return _data.AsSpan((int)offset, _sectorSize);
    }

    private byte[] ReadChain(uint start, uint[] fat, ulong size)
    {
        using var ms = new MemoryStream();
        uint s = start;
        for (int guard = 0; s != EndOfChain && s != FreeSector && s < fat.Length && guard < 10_000_000; guard++)
        {
            ms.Write(Sector(s));
            if ((ulong)ms.Length >= size) break;
            s = fat[s];
        }

        var bytes = ms.ToArray();
        return size != ulong.MaxValue && (ulong)bytes.Length > size ? bytes[..(int)size] : bytes;
    }

    private byte[] ReadMiniChain(uint start, ulong size)
    {
        var result = new byte[size];
        int written = 0;
        uint s = start;
        for (int guard = 0; written < (int)size && s < _miniFat.Length && guard < 10_000_000; guard++)
        {
            int offset = (int)s * _miniSectorSize;
            int n = Math.Min(_miniSectorSize, (int)size - written);
            if (offset + n > _miniStream.Length) break;
            _miniStream.AsSpan(offset, n).CopyTo(result.AsSpan(written));
            written += n;
            s = _miniFat[s];
        }

        return result;
    }
}
