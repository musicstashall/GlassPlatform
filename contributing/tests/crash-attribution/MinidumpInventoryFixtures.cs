using System.Buffers.Binary;
using System.Text;

namespace GlassSettings.Services;

/// <summary>Small, real MDMP fixtures for fail-closed inventory reconciliation.</summary>
internal static class MinidumpInventoryFixtures
{
    private const uint ModuleListStream = 4;
    private const uint UnloadedModuleListStream = 14;
    private const int ModuleEntrySize = 108;
    private const int UnloadedEntrySize = 24;
    private const string SystemModulePath = @"C:\Windows\System32\ntdll.dll";

    private sealed record ModuleSpec(ulong BaseAddress, uint SizeOfImage, string Name);

    private sealed class Options
    {
        public List<ModuleSpec> Modules { get; set; } = [];
        public List<ModuleSpec> Unloaded { get; set; } = [];
        public bool IncludeModules { get; set; } = true;
        public bool IncludeUnloaded { get; set; }
        public uint? ModuleCount { get; set; }
        public uint? UnloadCount { get; set; }
        public int ModuleSizeDelta { get; set; }
        public int UnloadSizeDelta { get; set; }
        public uint UnloadHeaderSize { get; set; } = 12;
        public uint UnloadEntrySize { get; set; } = UnloadedEntrySize;
    }

    private sealed class StreamLayout
    {
        public uint Type { get; init; }
        public uint Rva { get; set; }
        public byte[] Data { get; init; } = [];
    }

    private static ModuleSpec Module(ulong baseAddress, uint size = 0x1000, string name = SystemModulePath) =>
        new(baseAddress, size, name);

    private static void Check(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException(scenario);
    }

    public static void Run()
    {
        var valid = Read(new Options
        {
            Modules = [Module(0x10000000), Module(0x20000000)],
        });
        Check(valid.InventoryStatus == "Complete" && valid.Modules.Count == 2, "valid module inventory");

        var empty = Read(new Options());
        Check(empty.InventoryStatus == "Empty" && empty.Modules.Count == 0, "empty module inventory");

        var truncated = Read(new Options
        {
            Modules = [Module(0x10000000)],
            ModuleCount = 2,
        });
        Check(truncated.InventoryStatus == "Partial", "truncated module count");

        var trailing = Read(new Options
        {
            Modules = [Module(0x10000000)],
            ModuleSizeDelta = 4,
        });
        Check(trailing.InventoryStatus == "Partial", "trailing module bytes");

        var emptyTrailing = Read(new Options { ModuleSizeDelta = 4 });
        Check(emptyTrailing.InventoryStatus == "Partial", "trailing bytes in empty module inventory");

        var badName = Read(new Options
        {
            Modules = [Module(0x10000000, name: string.Empty)],
        });
        Check(badName.InventoryStatus == "Partial", "missing module name");

        var whitespaceName = Read(new Options
        {
            Modules = [Module(0x10000000, name: @"C:\Windows\   ")],
        });
        Check(whitespaceName.InventoryStatus == "Partial", "whitespace-only module name");

        var unicodeWhitespaceName = Read(new Options
        {
            Modules = [Module(0x10000000, name: "C:\\Windows\\\u00A0")],
        });
        Check(unicodeWhitespaceName.InventoryStatus == "Partial", "Unicode whitespace-only module name");

        var zeroRange = Read(new Options
        {
            Modules = [Module(0x10000000, size: 0)],
        });
        Check(zeroRange.InventoryStatus == "Partial", "zero module range");

        var overlapping = Read(new Options
        {
            Modules = [Module(0x10000000, 0x2000), Module(0x10001000)],
        });
        Check(overlapping.InventoryStatus == "Partial", "overlapping module ranges");

        var validUnload = Read(new Options
        {
            IncludeUnloaded = true,
            Unloaded = [Module(0x10000000), Module(0x20000000)],
        });
        Check(validUnload.InventoryStatus == "Empty" && validUnload.UnloadStatus == "Complete" &&
              validUnload.UnloadedModules.Count == 2, "valid unload inventory");

        var emptyUnload = Read(new Options { IncludeUnloaded = true });
        Check(emptyUnload.UnloadStatus == "Empty", "empty unload inventory");

        var trailingUnload = Read(new Options
        {
            IncludeUnloaded = true,
            Unloaded = [Module(0x10000000)],
            UnloadSizeDelta = 4,
        });
        Check(trailingUnload.UnloadStatus == "Partial", "trailing unload bytes");

        var malformedUnload = Read(new Options
        {
            IncludeUnloaded = true,
            Unloaded = [Module(0x10000000)],
            UnloadHeaderSize = 8,
        });
        Check(malformedUnload.UnloadStatus == "Partial", "malformed unload header");

        var overlappingUnload = Read(new Options
        {
            IncludeUnloaded = true,
            Unloaded = [Module(0x10000000, 0x2000), Module(0x10001000)],
        });
        Check(overlappingUnload.UnloadStatus == "Partial", "overlapping unload ranges");

        Console.WriteLine("PASS: real minidump inventory fixtures");
    }

    private static MinidumpMetadata Read(Options options)
    {
        var moduleLength = 4 + options.Modules.Count * ModuleEntrySize + options.ModuleSizeDelta;
        var unloadLength = 12 + options.Unloaded.Count * UnloadedEntrySize + options.UnloadSizeDelta;
        if (moduleLength < 4 || unloadLength < 12)
            throw new ArgumentOutOfRangeException(nameof(options), "fixture stream is too short");

        StreamLayout? moduleLayout = null;
        StreamLayout? unloadLayout = null;
        var layouts = new List<StreamLayout>();
        if (options.IncludeModules)
        {
            moduleLayout = new StreamLayout { Type = ModuleListStream, Data = new byte[moduleLength] };
            layouts.Add(moduleLayout);
        }
        if (options.IncludeUnloaded)
        {
            unloadLayout = new StreamLayout { Type = UnloadedModuleListStream, Data = new byte[unloadLength] };
            layouts.Add(unloadLayout);
        }

        // Keep the directory and stream data away from the 32-byte MDMP header.
        uint cursor = 128;
        foreach (var layout in layouts)
        {
            layout.Rva = cursor;
            cursor += Align16((uint)layout.Data.Length);
        }

        var moduleNameRvas = new uint[options.Modules.Count];
        var unloadNameRvas = new uint[options.Unloaded.Count];
        for (var i = 0; i < options.Modules.Count; ++i)
        {
            var name = options.Modules[i].Name;
            if (name.Length == 0)
                continue;
            moduleNameRvas[i] = cursor;
            cursor += (uint)(4 + Encoding.Unicode.GetByteCount(name));
        }
        for (var i = 0; i < options.Unloaded.Count; ++i)
        {
            var name = options.Unloaded[i].Name;
            if (name.Length == 0)
                continue;
            unloadNameRvas[i] = cursor;
            cursor += (uint)(4 + Encoding.Unicode.GetByteCount(name));
        }

        if (moduleLayout is not null)
        {
            Put32(moduleLayout.Data, 0, options.ModuleCount ?? (uint)options.Modules.Count);
            for (var i = 0; i < options.Modules.Count; ++i)
            {
                var offset = 4 + i * ModuleEntrySize;
                if (offset + ModuleEntrySize > moduleLayout.Data.Length)
                    continue;
                var module = options.Modules[i];
                Put64(moduleLayout.Data, offset, module.BaseAddress);
                Put32(moduleLayout.Data, offset + 8, module.SizeOfImage);
                Put32(moduleLayout.Data, offset + 20, moduleNameRvas[i]);
            }
        }
        if (unloadLayout is not null)
        {
            Put32(unloadLayout.Data, 0, options.UnloadHeaderSize);
            Put32(unloadLayout.Data, 4, options.UnloadEntrySize);
            Put32(unloadLayout.Data, 8, options.UnloadCount ?? (uint)options.Unloaded.Count);
            for (var i = 0; i < options.Unloaded.Count; ++i)
            {
                var offset = 12 + i * UnloadedEntrySize;
                if (offset + UnloadedEntrySize > unloadLayout.Data.Length)
                    continue;
                var module = options.Unloaded[i];
                Put64(unloadLayout.Data, offset, module.BaseAddress);
                Put32(unloadLayout.Data, offset + 8, module.SizeOfImage);
                Put32(unloadLayout.Data, offset + 20, unloadNameRvas[i]);
            }
        }

        var file = new byte[checked((int)cursor)];
        Put32(file, 0, 0x504D444Du);
        Put32(file, 8, (uint)layouts.Count);
        Put32(file, 12, 32);
        for (var i = 0; i < layouts.Count; ++i)
        {
            var layout = layouts[i];
            var directory = 32 + i * 12;
            Put32(file, directory, layout.Type);
            Put32(file, directory + 4, (uint)layout.Data.Length);
            Put32(file, directory + 8, layout.Rva);
            layout.Data.CopyTo(file, checked((int)layout.Rva));
        }
        for (var i = 0; i < options.Modules.Count; ++i)
            WriteName(file, moduleNameRvas[i], options.Modules[i].Name);
        for (var i = 0; i < options.Unloaded.Count; ++i)
            WriteName(file, unloadNameRvas[i], options.Unloaded[i].Name);

        var path = Path.Combine(Path.GetTempPath(), $"glass-inventory-{Guid.NewGuid():N}.dmp");
        try
        {
            File.WriteAllBytes(path, file);
            return MinidumpReader.Read(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static uint Align16(uint value) => (value + 15) & ~15u;

    private static void Put32(byte[] data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset, 4), value);

    private static void Put64(byte[] data, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset, 8), value);

    private static void WriteName(byte[] file, uint rva, string name)
    {
        if (rva == 0)
            return;
        var bytes = Encoding.Unicode.GetBytes(name);
        Put32(file, checked((int)rva), (uint)bytes.Length);
        bytes.CopyTo(file, checked((int)rva) + 4);
    }
}
