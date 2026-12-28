#include "SharedPch.h"

#include "GlassPatchIndex.h"

#include <algorithm>
#include <cstddef>
#include <cstring>
#include <cwctype>
#include <limits>
#include <map>
#include <string>
#include <utility>
#include <vector>

namespace GlassShared
{
    namespace
    {
        // This is a wire structure, not just an in-memory convenience type.
        // Keep the explicit trailing reserved field: uint64_t generation needs
        // eight-byte alignment, so the header occupies 40 bytes on Windows.
        struct Header
        {
            uint32_t magic = 0;
            uint32_t version = 0;
            uint64_t generation = 0;
            uint32_t committed = 0;
            uint32_t entryCount = 0;
            uint32_t stringsOffset = 0;
            uint32_t blobsOffset = 0;
            uint32_t totalSize = 0;
            uint32_t reserved = 0;
        };

        static_assert(sizeof(Header) == kGlassPatchIndexHeaderBytes, "GlassPatchIndex header ABI");
        static_assert(offsetof(Header, generation) == 8, "GlassPatchIndex generation offset");
        static_assert(offsetof(Header, committed) == 16, "GlassPatchIndex commit offset");
        static_assert(offsetof(Header, totalSize) == 32, "GlassPatchIndex size offset");
        static_assert(offsetof(Header, reserved) == 36, "GlassPatchIndex reserved offset");
        static_assert(sizeof(wchar_t) == 2, "GlassPatchIndex wire keys are UTF-16");

        struct Entry
        {
            uint16_t exeLen = 0;    // в символах UTF-16
            uint16_t reserved = 0;
            uint32_t docCount = 0;
            uint32_t blobOffset = 0; // относительно blobsOffset
            uint32_t blobBytes = 0;
        };

        static_assert(sizeof(Entry) == kGlassPatchIndexEntryBytes, "GlassPatchIndex entry ABI");

        constexpr wchar_t kIndexBuildMutex[] = L"Local\\GlassPatchIndex.Build";
        constexpr uint64_t kMaxIndexBytes = (std::numeric_limits<uint32_t>::max)();

        struct Slot
        {
            HANDLE mapping = nullptr;
            void* view = nullptr;

            Slot() = default;
            Slot(const Slot&) = delete;
            Slot& operator=(const Slot&) = delete;
            ~Slot() { Reset(); }

            void Reset() noexcept
            {
                if (view)
                    UnmapViewOfFile(view);
                if (mapping)
                    CloseHandle(mapping);
                view = nullptr;
                mapping = nullptr;
            }
        };

        struct FindHandleGuard
        {
            HANDLE value = INVALID_HANDLE_VALUE;
            ~FindHandleGuard()
            {
                if (value != INVALID_HANDLE_VALUE)
                    FindClose(value);
            }
        };

        class IndexBuildLock
        {
        public:
            IndexBuildLock()
                : handle_(CreateMutexW(nullptr, FALSE, kIndexBuildMutex))
            {
                if (!handle_)
                    return;
                const DWORD wait = WaitForSingleObject(handle_, 5000);
                acquired_ = wait == WAIT_OBJECT_0 || wait == WAIT_ABANDONED;
            }

            ~IndexBuildLock()
            {
                if (!handle_)
                    return;
                if (acquired_)
                    ReleaseMutex(handle_);
                CloseHandle(handle_);
            }

            bool acquired() const noexcept { return acquired_; }

        private:
            HANDLE handle_ = nullptr;
            bool acquired_ = false;
        };

        std::wstring LowerCopy(std::wstring s)
        {
            for (auto& c : s)
                c = static_cast<wchar_t>(towlower(static_cast<wint_t>(c)));
            return s;
        }

        bool AddIndexBytes(uint64_t& total, uint64_t amount) noexcept
        {
            if (total > kMaxIndexBytes || amount > kMaxIndexBytes - total)
                return false;
            total += amount;
            return true;
        }

        bool IsHeaderValid(const Header& header) noexcept
        {
            if (header.magic != kGlassPatchIndexMagic ||
                header.version != kGlassPatchIndexVersion ||
                header.committed != 1 || header.reserved != 0 ||
                header.totalSize < kGlassPatchIndexHeaderBytes)
                return false;

            const uint64_t tableEnd = static_cast<uint64_t>(kGlassPatchIndexHeaderBytes) +
                                      static_cast<uint64_t>(header.entryCount) * kGlassPatchIndexEntryBytes;
            // The version-1 writer emits no padding between the table, key
            // pool, and blob pool. Requiring exact offsets makes a truncated
            // or overlapping stream fail closed instead of reading garbage.
            return tableEnd == header.stringsOffset &&
                   header.stringsOffset <= header.blobsOffset &&
                   header.blobsOffset <= header.totalSize &&
                   (header.stringsOffset & 1u) == 0 &&
                   (header.blobsOffset & 1u) == 0;
        }

        bool SameHeader(const Header& left, const Header& right) noexcept
        {
            return left.magic == right.magic &&
                   left.version == right.version &&
                   left.generation == right.generation &&
                   left.committed == right.committed &&
                   left.entryCount == right.entryCount &&
                   left.stringsOffset == right.stringsOffset &&
                   left.blobsOffset == right.blobsOffset &&
                   left.totalSize == right.totalSize &&
                   left.reserved == right.reserved;
        }

        // Return true when slot A is the write target. The older slot is
        // always preferred; a missing/damaged slot is preferred over the one
        // that readers are currently using.
        bool SelectWriteSlotA(
            bool validA, uint64_t generationA,
            bool validB, uint64_t generationB,
            uint64_t nextGeneration) noexcept
        {
            if (validA && validB)
            {
                if (generationA < generationB)
                    return true;
                if (generationB < generationA)
                    return false;
            }
            else if (validA)
            {
                return false;
            }
            else if (validB)
            {
                return true;
            }
            return (nextGeneration % 2 == 0);
        }

        bool MapSlotView(Slot& slot, DWORD access, SIZE_T size) noexcept
        {
            if (!slot.mapping || size == 0)
                return false;
            slot.view = MapViewOfFile(slot.mapping, access, 0, 0, size);
            if (!slot.view)
                return false;

            // CreateFileMapping returns an existing named object with its
            // original size, not the newly requested size. Check the actual
            // mapped region before copying so a larger index cannot run past
            // a smaller existing mapping.
            MEMORY_BASIC_INFORMATION info{};
            const auto viewAddress = reinterpret_cast<uintptr_t>(slot.view);
            bool valid = VirtualQuery(slot.view, &info, sizeof(info)) != 0 &&
                               info.BaseAddress && info.RegionSize != 0 &&
                               viewAddress >= reinterpret_cast<uintptr_t>(info.BaseAddress);
            if (valid)
            {
                const uint64_t offset = viewAddress - reinterpret_cast<uintptr_t>(info.BaseAddress);
                valid = offset <= info.RegionSize && size <= info.RegionSize - offset;
            }
            if (!valid)
            {
                UnmapViewOfFile(slot.view);
                slot.view = nullptr;
                return false;
            }
            return true;
        }

        // Прочитать заголовок слота; false — маппинга нет или он невалиден.
        bool ReadHeader(const wchar_t* mappingName, Header& header, Slot& slot) noexcept
        {
            slot.Reset();
            slot.mapping = OpenFileMappingW(FILE_MAP_READ, FALSE, mappingName);
            if (!slot.mapping)
                return false;
            if (!MapSlotView(slot, FILE_MAP_READ, kGlassPatchIndexHeaderBytes))
            {
                slot.Reset();
                return false;
            }
            std::memcpy(&header, slot.view, sizeof(header));
            if (!IsHeaderValid(header))
            {
                slot.Reset();
                return false;
            }
            return true;
        }

        // Собрать индекс в буфере (committed=0), записать в неактивный слот
        // и выставить коммит-флаг последним. Old committed state is cleared
        // before any bytes are replaced; a concurrent reader therefore either
        // sees the old complete slot or observes a changed header and retries/
        // rejects the read.
        bool WriteSlot(const wchar_t* mappingName, const std::vector<uint8_t>& buffer, uint64_t generation) noexcept
        {
            if (buffer.size() < kGlassPatchIndexHeaderBytes || buffer.size() > kMaxIndexBytes)
                return false;

            const uint64_t mappingSize = buffer.size();
            Slot slot;
            slot.mapping = CreateFileMappingW(
                INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE,
                static_cast<DWORD>(mappingSize >> 32),
                static_cast<DWORD>(mappingSize & 0xFFFFFFFFu), mappingName);
            if (!slot.mapping)
                return false;
            if (!MapSlotView(slot, FILE_MAP_WRITE, buffer.size()))
                return false;

            auto* header = static_cast<Header*>(slot.view);
            InterlockedExchange(reinterpret_cast<volatile LONG*>(&header->committed), 0);
            MemoryBarrier();
            std::memcpy(slot.view, buffer.data(), buffer.size());
            header->generation = generation;
            header->committed = 0;
            header->reserved = 0;
            MemoryBarrier();

            // This is a pagefile-backed shared mapping, not a disk file, so
            // FlushViewOfFile is neither required nor a useful success gate.
            // Publication is the final operation; InterlockedExchange also
            // provides the required ordering with the preceding data writes.
            InterlockedExchange(reinterpret_cast<volatile LONG*>(&header->committed), 1);
            MemoryBarrier();
            return true;
        }

        bool ParseIndexView(
            const uint8_t* bytes,
            const Header& header,
            const std::wstring& exeLower,
            std::vector<GlassPatchDocument>& outDocs)
        {
            if (!bytes || !IsHeaderValid(header))
                return false;

            const uint64_t tableEnd = static_cast<uint64_t>(kGlassPatchIndexHeaderBytes) +
                                      static_cast<uint64_t>(header.entryCount) * kGlassPatchIndexEntryBytes;
            if (tableEnd != header.stringsOffset)
                return false;

            const uint32_t stringsBytes = header.blobsOffset - header.stringsOffset;
            const uint32_t blobsBytes = header.totalSize - header.blobsOffset;
            const std::wstring wanted = LowerCopy(exeLower);
            std::vector<GlassPatchDocument> parsed;
            uint64_t keyCursor = 0;
            uint64_t blobCursor = 0;

            for (uint32_t i = 0; i < header.entryCount; ++i)
            {
                const uint64_t entryOffset = static_cast<uint64_t>(kGlassPatchIndexHeaderBytes) +
                                             static_cast<uint64_t>(i) * kGlassPatchIndexEntryBytes;
                if (entryOffset > header.totalSize ||
                    sizeof(Entry) > header.totalSize - entryOffset)
                    return false;

                Entry entry{};
                std::memcpy(&entry, bytes + entryOffset, sizeof(entry));
                if (entry.exeLen == 0 || entry.reserved != 0 || entry.docCount == 0 ||
                    entry.blobOffset != blobCursor)
                    return false;

                const uint64_t keyBytes = static_cast<uint64_t>(entry.exeLen) * sizeof(wchar_t);
                if (keyCursor > stringsBytes || keyBytes > stringsBytes - keyCursor)
                    return false;
                const uint64_t keyOffset = static_cast<uint64_t>(header.stringsOffset) + keyCursor;
                if (keyOffset > header.totalSize || keyBytes > header.totalSize - keyOffset)
                    return false;

                std::wstring key(entry.exeLen, L'\0');
                std::memcpy(key.data(), bytes + keyOffset, static_cast<size_t>(keyBytes));
                if (key.find(L'\0') != std::wstring::npos)
                    return false;
                key = LowerCopy(key);

                if (entry.blobOffset > blobsBytes || entry.blobBytes > blobsBytes - entry.blobOffset)
                    return false;
                const uint64_t blobStart = static_cast<uint64_t>(header.blobsOffset) + entry.blobOffset;
                if (blobStart > header.totalSize || entry.blobBytes > header.totalSize - blobStart)
                    return false;

                const bool matches = key == L"*" || key == wanted;
                uint32_t cursor = 0;
                for (uint32_t d = 0; d < entry.docCount; ++d)
                {
                    if (cursor > entry.blobBytes || entry.blobBytes - cursor < sizeof(uint32_t))
                        return false;
                    uint32_t len = 0;
                    std::memcpy(&len, bytes + blobStart + cursor, sizeof(len));
                    cursor += sizeof(uint32_t);
                    if (len == 0 || len > entry.blobBytes - cursor)
                        return false;

                    const std::string json(
                        reinterpret_cast<const char*>(bytes + blobStart + cursor), len);
                    GlassPatchDocument doc;
                    std::wstring parseError;
                    // Validate every document, including documents belonging
                    // to another process. A damaged index must not silently
                    // become a partial patch set.
                    if (!ParseGlassPatchJson(json, doc, &parseError))
                        return false;
                    if (matches)
                        parsed.push_back(std::move(doc));
                    cursor += len;
                }
                if (cursor != entry.blobBytes)
                    return false;

                keyCursor += keyBytes;
                blobCursor += entry.blobBytes;
            }

            // The builder concatenates keys and blobs without gaps. Exact
            // coverage catches missing entries, trailing junk, and overlaps.
            if (keyCursor != stringsBytes || blobCursor != blobsBytes)
                return false;

            outDocs = std::move(parsed);
            return true;
        }
    } // namespace

    bool GlassPatchIndexBuild(const std::wstring& enabledDirectory, std::wstring* error)
    {
        auto fail = [&](const wchar_t* msg) {
            if (error)
                *error = msg;
            return false;
        };
        if (enabledDirectory.empty())
            return fail(L"empty enabled directory");

        try
        {
            IndexBuildLock buildLock;
            if (!buildLock.acquired())
                return fail(L"cannot lock patch index");

            // Группировка: ключ — "*" (scope=all) или exe процесса в нижнем регистре.
            std::map<std::wstring, std::vector<std::string>> groups;
            FindHandleGuard find;
            WIN32_FIND_DATAW fd{};
            find.value = FindFirstFileW((enabledDirectory + L"\\*.glasspatch").c_str(), &fd);
            if (find.value != INVALID_HANDLE_VALUE)
            {
                do
                {
                    if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)
                        continue;
                    GlassPatchDocument doc;
                    std::wstring loadError;
                    if (!LoadGlassPatchFile((enabledDirectory + L"\\" + fd.cFileName).c_str(), doc, &loadError))
                        continue; // битый файл пропускаем: индекс строит хост, процесс не разбирает
                    const std::wstring key =
                        doc.scope == GlassPatchScope::All ? L"*" : LowerCopy(doc.process.exe);
                    if (key.empty())
                        continue;
                    if (key.size() > (std::numeric_limits<uint16_t>::max)())
                        return fail(L"process name is too long for patch index");
                    std::string json = SerializeGlassPatchJson(doc);
                    if (json.empty())
                        return fail(L"empty serialized patch document");
                    groups[key].push_back(std::move(json));
                } while (FindNextFileW(find.value, &fd));
            }

            // Все размеры вычисляются в 64 бита и проверяются до выделения
            // буфера. Индекс не должен переполнять 32-битные wire-офсеты.
            uint64_t stringsBytes = 0;
            uint64_t blobsBytes = 0;
            for (const auto& [key, docs] : groups)
            {
                if (!AddIndexBytes(stringsBytes, static_cast<uint64_t>(key.size()) * sizeof(wchar_t)))
                    return fail(L"patch index strings are too large");
                for (const auto& json : docs)
                {
                    if (!AddIndexBytes(blobsBytes, sizeof(uint32_t)) ||
                        !AddIndexBytes(blobsBytes, json.size()))
                        return fail(L"patch index blobs are too large");
                }
            }
            if (groups.size() > (kMaxIndexBytes - kGlassPatchIndexHeaderBytes) / kGlassPatchIndexEntryBytes)
                return fail(L"too many patch index entries");

            uint64_t stringsOffset = kGlassPatchIndexHeaderBytes;
            if (!AddIndexBytes(stringsOffset, static_cast<uint64_t>(groups.size()) * kGlassPatchIndexEntryBytes))
                return fail(L"patch index table is too large");
            uint64_t blobsOffset = stringsOffset;
            if (!AddIndexBytes(blobsOffset, stringsBytes))
                return fail(L"patch index string pool is too large");
            uint64_t totalSize = blobsOffset;
            if (!AddIndexBytes(totalSize, blobsBytes))
                return fail(L"patch index is too large");

            std::vector<uint8_t> buffer(static_cast<size_t>(totalSize), 0);
            Header header{};
            header.magic = kGlassPatchIndexMagic;
            header.version = kGlassPatchIndexVersion;
            header.committed = 0;
            header.entryCount = static_cast<uint32_t>(groups.size());
            header.stringsOffset = static_cast<uint32_t>(stringsOffset);
            header.blobsOffset = static_cast<uint32_t>(blobsOffset);
            header.totalSize = static_cast<uint32_t>(totalSize);
            std::memcpy(buffer.data(), &header, sizeof(header));

            uint64_t stringsCursor = stringsOffset;
            uint64_t blobsCursor = 0;
            size_t entryIndex = 0;
            for (const auto& [key, docs] : groups)
            {
                Entry entry{};
                entry.exeLen = static_cast<uint16_t>(key.size());
                entry.docCount = static_cast<uint32_t>(docs.size());
                entry.blobOffset = static_cast<uint32_t>(blobsCursor);
                const uint64_t entryBlobStart = blobsCursor;
                for (const auto& json : docs)
                {
                    const uint32_t len = static_cast<uint32_t>(json.size());
                    std::memcpy(buffer.data() + blobsOffset + blobsCursor, &len, sizeof(len));
                    blobsCursor += sizeof(len);
                    if (!json.empty())
                        std::memcpy(buffer.data() + blobsOffset + blobsCursor, json.data(), len);
                    blobsCursor += len;
                }
                entry.blobBytes = static_cast<uint32_t>(blobsCursor - entryBlobStart);
                const uint64_t keyBytes = static_cast<uint64_t>(key.size()) * sizeof(wchar_t);
                std::memcpy(buffer.data() + stringsCursor, key.data(), static_cast<size_t>(keyBytes));
                stringsCursor += keyBytes;
                std::memcpy(buffer.data() + kGlassPatchIndexHeaderBytes + entryIndex * kGlassPatchIndexEntryBytes,
                            &entry, sizeof(entry));
                ++entryIndex;
            }
            if (stringsCursor != blobsOffset || blobsCursor != blobsBytes)
                return fail(L"internal patch index layout error");

            // Choose the older/invalid slot, not merely a parity slot. If one
            // mapping is missing or damaged, the valid mapping must remain the
            // active reader snapshot throughout the build.
            uint64_t maxGeneration = 0;
            uint64_t generationA = 0;
            uint64_t generationB = 0;
            bool validA = false;
            bool validB = false;
            {
                Slot slot;
                Header other{};
                if (ReadHeader(kGlassPatchIndexMappingA, other, slot))
                {
                    validA = true;
                    generationA = other.generation;
                    maxGeneration = std::max(maxGeneration, other.generation);
                }
            }
            {
                Slot slot;
                Header other{};
                if (ReadHeader(kGlassPatchIndexMappingB, other, slot))
                {
                    validB = true;
                    generationB = other.generation;
                    maxGeneration = std::max(maxGeneration, other.generation);
                }
            }
            if (maxGeneration == (std::numeric_limits<uint64_t>::max)())
                return fail(L"patch index generation is exhausted");
            const uint64_t generation = maxGeneration + 1;
            const wchar_t* slot = SelectWriteSlotA(validA, generationA, validB, generationB, generation)
                ? kGlassPatchIndexMappingA : kGlassPatchIndexMappingB;
            if (!WriteSlot(slot, buffer, generation))
                return fail(L"cannot write index mapping");
            if (error)
                error->clear();
            return true;
        }
        catch (...)
        {
            return fail(L"cannot build patch index");
        }
    }

    bool GlassPatchIndexLoadForProcess(
        const std::wstring& exeLower, std::vector<GlassPatchDocument>& outDocs, uint64_t* generationOut)
    {
        outDocs.clear();
        if (generationOut)
            *generationOut = 0;

        try
        {
            Slot bestSlot;
            Header best{};
            for (const wchar_t* name : {kGlassPatchIndexMappingA, kGlassPatchIndexMappingB})
            {
                Slot candidate;
                Header header{};
                if (!ReadHeader(name, header, candidate))
                    continue;
                if (!bestSlot.view || header.generation > best.generation)
                {
                    best = header;
                    bestSlot.Reset();
                    bestSlot.mapping = candidate.mapping;
                    bestSlot.view = candidate.view;
                    candidate.mapping = nullptr;
                    candidate.view = nullptr;
                }
            }
            if (!bestSlot.view)
                return false; // нет валидного индекса — без фолбэка на файлы

            // Полный вид: таблица + строки + blob-область. MapViewOfFile with
            // the declared size also rejects a mapping smaller than totalSize.
            UnmapViewOfFile(bestSlot.view);
            bestSlot.view = nullptr;
            if (!MapSlotView(bestSlot, FILE_MAP_READ, best.totalSize))
                return false;

            const auto* bytes = static_cast<const uint8_t*>(bestSlot.view);
            Header mappedHeader{};
            std::memcpy(&mappedHeader, bytes, sizeof(mappedHeader));
            if (!IsHeaderValid(mappedHeader) || !SameHeader(mappedHeader, best))
                return false;

            std::vector<GlassPatchDocument> parsed;
            if (!ParseIndexView(bytes, best, exeLower, parsed))
                return false;

            // A writer clears committed before replacing an inactive slot and
            // publishes a new generation last. If it ran during the parse, do
            // not return a mixture of old and new documents.
            Header currentHeader{};
            std::memcpy(&currentHeader, bytes, sizeof(currentHeader));
            if (!IsHeaderValid(currentHeader) || !SameHeader(currentHeader, best))
                return false;

            outDocs = std::move(parsed);
            if (generationOut)
                *generationOut = best.generation;
            return true;
        }
        catch (...)
        {
            outDocs.clear();
            if (generationOut)
                *generationOut = 0;
            return false;
        }
    }
}
