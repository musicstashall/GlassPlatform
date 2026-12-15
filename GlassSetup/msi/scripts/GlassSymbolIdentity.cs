// Native PE CodeView RSDS and MSF 7 PDB identity reader. No DIA/SDK dependency.
using System;
using System.IO;
using System.Text;

public static class GlassSymbolIdentity
{
    public sealed class Identity
    {
        public Guid Guid;
        public uint Age;
        public string Name;
        public string PdbId { get { return Guid.ToString("N").ToUpperInvariant() + Age.ToString("X"); } }
        public override string ToString() { return Guid.ToString("N") + ":" + Age; }
    }

    static void Range(byte[] b, long p, long n)
    {
        if (p < 0 || n < 0 || p > b.LongLength || n > b.LongLength - p)
            throw new InvalidDataException("Truncated symbol/debug data");
    }

    static uint U32(byte[] b, long p) { Range(b, p, 4); return BitConverter.ToUInt32(b, checked((int)p)); }
    static ushort U16(byte[] b, long p) { Range(b, p, 2); return BitConverter.ToUInt16(b, checked((int)p)); }

    static byte[] Slice(byte[] b, long p, int n)
    {
        Range(b, p, n);
        var result = new byte[n];
        Buffer.BlockCopy(b, checked((int)p), result, 0, n);
        return result;
    }

    static long Rva(byte[] b, long sections, int count, uint rva, uint size)
    {
        for (int i = 0; i < count; i++)
        {
            long s = sections + i * 40;
            uint address = U32(b, s + 12), rawSize = U32(b, s + 16), raw = U32(b, s + 20);
            if (rva >= address && (long)rva - address + size <= rawSize)
            {
                long p = raw + (long)rva - address;
                Range(b, p, size);
                return p;
            }
        }
        throw new InvalidDataException("Unmapped debug RVA");
    }

    public static Identity ReadPe(string path, string arch)
    {
        var b = File.ReadAllBytes(path);
        if (U16(b, 0) != 0x5a4d) throw new InvalidDataException("Not a PE image");
        long pe = U32(b, 0x3c);
        if (U32(b, pe) != 0x4550) throw new InvalidDataException("Missing PE signature");
        ushort expected = arch == "x64" ? (ushort)0x8664 : arch == "x86" ? (ushort)0x14c : (ushort)0;
        if (expected == 0 || U16(b, pe + 4) != expected) throw new InvalidDataException("Wrong PE architecture");
        int count = U16(b, pe + 6), optSize = U16(b, pe + 20);
        long opt = pe + 24; Range(b, opt, optSize);
        ushort magic = U16(b, opt);
        int numberOffset = magic == 0x20b ? 108 : magic == 0x10b ? 92 : -1;
        if (numberOffset < 0 || optSize < numberOffset + 4 + 7 * 8 || U32(b, opt + numberOffset) < 7)
            throw new InvalidDataException("No PE debug directory");
        long data = opt + numberOffset + 4 + 6 * 8;
        uint size = U32(b, data + 4);
        if (size == 0 || size % 28 != 0 || size > 1024 * 1024) throw new InvalidDataException("Invalid debug directory size");
        long directory = Rva(b, opt + optSize, count, U32(b, data), size);
        Identity found = null;
        for (long p = directory; p < directory + size; p += 28)
        {
            if (U32(b, p + 12) != 2) continue;
            uint bytes = U32(b, p + 16), raw = U32(b, p + 24);
            Range(b, raw, bytes);
            if (bytes < 25 || U32(b, raw) != 0x53445352) continue; // RSDS
            if (found != null) throw new InvalidDataException("Multiple RSDS records");
            int end = checked((int)raw + 24), limit = checked((int)((long)raw + bytes));
            while (end < limit && b[end] != 0) end++;
            if (end == limit) throw new InvalidDataException("Unterminated PDB name");
            // Build machine paths must not control the source or destination.
            string name = Encoding.UTF8.GetString(b, checked((int)raw + 24), end - checked((int)raw + 24));
            name = name.Replace('\\', '/');
            name = name.Substring(name.LastIndexOf('/') + 1);
            found = new Identity { Guid = new Guid(Slice(b, (long)raw + 4, 16)), Age = U32(b, (long)raw + 20), Name = name };
        }
        if (found == null) throw new InvalidDataException("Missing RSDS PDB identity");
        return found;
    }

    public static Identity ReadPdb(string path)
    {
        var b = File.ReadAllBytes(path);
        var magic = Encoding.ASCII.GetBytes("Microsoft C/C++ MSF 7.00\r\n\x1a" + "DS\0\0\0");
        Range(b, 0, 56);
        for (int i = 0; i < magic.Length; i++) if (b[i] != magic[i]) throw new InvalidDataException("Not an MSF 7 PDB");
        uint block = U32(b, 32), blocks = U32(b, 40), dirBytes = U32(b, 44), map = U32(b, 52);
        if (block < 512 || block > 65536 || (block & (block - 1)) != 0 || (long)blocks * block > b.LongLength || dirBytes > 64 * 1024 * 1024)
            throw new InvalidDataException("Invalid PDB superblock");
        long dirBlocks = ((long)dirBytes + block - 1) / block;
        if (dirBlocks * 4 > block || map >= blocks) throw new InvalidDataException("Unsupported PDB directory map");
        var directory = new byte[checked((int)dirBytes)];
        for (int i = 0; i < dirBlocks; i++)
        {
            uint id = U32(b, (long)map * block + i * 4);
            if (id >= blocks) throw new InvalidDataException("Invalid PDB directory block");
            int n = (int)Math.Min(block, (long)dirBytes - (long)i * block);
            Buffer.BlockCopy(Slice(b, (long)id * block, n), 0, directory, checked((int)((long)i * block)), n);
        }
        uint streams = U32(directory, 0);
        if (streams < 2 || streams > (directory.LongLength - 4) / 4) throw new InvalidDataException("Invalid PDB stream directory");
        long list = 4 + (long)streams * 4;
        uint firstSize = U32(directory, 4);
        if (firstSize != uint.MaxValue) list += (((long)firstSize + block - 1) / block) * 4;
        uint infoSize = U32(directory, 8);
        if (infoSize < 28 || infoSize == uint.MaxValue) throw new InvalidDataException("Missing PDB info stream");
        uint info = U32(directory, list);
        if (info >= blocks) throw new InvalidDataException("Invalid PDB info block");
        long start = (long)info * block;
        return new Identity { Guid = new Guid(Slice(b, start + 12, 16)), Age = U32(b, start + 8), Name = Path.GetFileName(path) };
    }

    public static Identity VerifyIdentity(string binary, string pdb, string arch)
    {
        var pe = ReadPe(binary, arch);
        var symbols = ReadPdb(pdb);
        if (!String.Equals(pe.Name, Path.GetFileName(pdb), StringComparison.OrdinalIgnoreCase) || pe.Guid != symbols.Guid || pe.Age != symbols.Age)
            throw new InvalidDataException("PDB does not match binary: " + binary);
        return pe;
    }

    public static string Verify(string binary, string pdb, string arch)
    {
        return VerifyIdentity(binary, pdb, arch).ToString();
    }
}
