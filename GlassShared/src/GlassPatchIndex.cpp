#include "SharedPch.h"

#include "GlassPatchIndex.h"

#include <cstring>
#include <fstream>
#include <map>

namespace GlassShared
{
    namespace
    {
        struct Header
        {
            uint32_t magic;
            uint32_t version;
            uint64_t generation;
            uint32_t committed;
            uint32_t entryCount;
            uint32_t stringsOffset;
            uint32_t blobsOffset;
            uint32_t totalSize;
        };

        struct Entry
        {
            uint16_t exeLen;    // в символах UTF-16
            uint16_t reserved;
            uint32_t docCount;
            uint32_t blobOffset; // относительно blobsOffset
            uint32_t blobBytes;
        };

        std::wstring LowerCopy(std::wstring s)
        {
            for (auto& c : s)
                c = static_cast<wchar_t>(towlower(static_cast<wint_t>(c)));
            return s;
        }

        // Прочитать заголовок слота; false — маппинга нет или он невалиден.
        bool ReadHeader(const wchar_t* mappingName, Header& header, HANDLE& mapping, void*& view)
        {
            mapping = OpenFileMappingW(FILE_MAP_READ, FALSE, mappingName);
            if (!mapping)
                return false;
            view = MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, kGlassPatchIndexHeaderBytes);
            if (!view)
            {
                CloseHandle(mapping);
                mapping = nullptr;
                return false;
            }
            std::memcpy(&header, view, sizeof(header));
            const bool ok = header.magic == kGlassPatchIndexMagic &&
                            header.version == kGlassPatchIndexVersion &&
                            header.committed != 0 &&
                            header.totalSize >= kGlassPatchIndexHeaderBytes &&
                            header.stringsOffset >= kGlassPatchIndexHeaderBytes &&
                            header.blobsOffset >= header.stringsOffset &&
                            header.blobsOffset <= header.totalSize;
            if (!ok)
            {
                UnmapViewOfFile(view);
                CloseHandle(mapping);
                mapping = nullptr;
                view = nullptr;
            }
            return ok;
        }

        void CloseSlot(HANDLE mapping, void* view)
        {
            if (view)
                UnmapViewOfFile(view);
            if (mapping)
                CloseHandle(mapping);
        }

        // Собрать индекс в буфере (committed=0), записать в неактивный слот
        // и выставить коммит-флаг последним.
        bool WriteSlot(const wchar_t* mappingName, const std::vector<uint8_t>& buffer, uint64_t generation)
        {
            const SIZE_T size = buffer.size();
            HANDLE mapping = CreateFileMappingW(nullptr, nullptr, PAGE_READWRITE, 0,
                                                static_cast<DWORD>(size), mappingName);
            if (!mapping)
                return false;
            void* view = MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, 0);
            if (!view)
            {
                CloseHandle(mapping);
                return false;
            }
            std::memcpy(view, buffer.data(), size);
            UnmapViewOfFile(view);

            // Коммит последним: читатель не увидит частично записанный индекс.
            view = MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, sizeof(Header));
            if (view)
            {
                auto* header = static_cast<Header*>(view);
                header->generation = generation;
                header->committed = 1;
                UnmapViewOfFile(view);
            }
            else
            {
                CloseHandle(mapping);
                return false;
            }
            CloseHandle(mapping);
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

        // Группировка: ключ — "*" (scope=all) или exe процесса в нижнем регистре.
        std::map<std::wstring, std::vector<std::string>> groups;
        WIN32_FIND_DATAW fd{};
        const std::wstring pattern = enabledDirectory + L"\\*.glasspatch";
        HANDLE find = FindFirstFileW(pattern.c_str(), &fd);
        if (find != INVALID_HANDLE_VALUE)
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
                groups[key].push_back(SerializeGlassPatchJson(doc));
            } while (FindNextFileW(find, &fd));
            FindClose(find);
        }

        // Размер буфера: заголовок + таблица + пул строк + blob-область.
        uint32_t stringsBytes = 0;
        uint32_t blobsBytes = 0;
        for (const auto& [key, docs] : groups)
        {
            stringsBytes += static_cast<uint32_t>(key.size() * sizeof(wchar_t));
            for (const auto& json : docs)
                blobsBytes += static_cast<uint32_t>(sizeof(uint32_t) + json.size());
        }
        const uint32_t stringsOffset = kGlassPatchIndexHeaderBytes +
                                       static_cast<uint32_t>(groups.size()) * kGlassPatchIndexEntryBytes;
        const uint32_t blobsOffset = stringsOffset + stringsBytes;
        const uint32_t totalSize = blobsOffset + blobsBytes;

        std::vector<uint8_t> buffer(totalSize, 0);
        Header header{};
        header.magic = kGlassPatchIndexMagic;
        header.version = kGlassPatchIndexVersion;
        header.committed = 0;
        header.entryCount = static_cast<uint32_t>(groups.size());
        header.stringsOffset = stringsOffset;
        header.blobsOffset = blobsOffset;
        header.totalSize = totalSize;
        std::memcpy(buffer.data(), &header, sizeof(header));

        uint32_t stringsCursor = stringsOffset;
        uint32_t blobsCursor = 0;
        size_t entryIndex = 0;
        for (const auto& [key, docs] : groups)
        {
            Entry entry{};
            entry.exeLen = static_cast<uint16_t>(key.size());
            entry.docCount = static_cast<uint32_t>(docs.size());
            entry.blobOffset = blobsCursor;
            uint32_t bytes = 0;
            for (const auto& json : docs)
            {
                const uint32_t len = static_cast<uint32_t>(json.size());
                std::memcpy(buffer.data() + blobsOffset + blobsCursor, &len, sizeof(len));
                blobsCursor += sizeof(len);
                if (!json.empty())
                    std::memcpy(buffer.data() + blobsOffset + blobsCursor, json.data(), len);
                blobsCursor += len;
                bytes += sizeof(len) + len;
            }
            entry.blobBytes = bytes;
            std::memcpy(buffer.data() + stringsCursor, key.data(), key.size() * sizeof(wchar_t));
            std::memcpy(buffer.data() + kGlassPatchIndexHeaderBytes + entryIndex * kGlassPatchIndexEntryBytes,
                        &entry, sizeof(entry));
            stringsCursor += static_cast<uint32_t>(key.size() * sizeof(wchar_t));
            ++entryIndex;
        }

        // Слот: неактивный относительно текущего максимума генерации.
        uint64_t maxGeneration = 0;
        HANDLE mapping = nullptr;
        void* view = nullptr;
        Header other{};
        if (ReadHeader(kGlassPatchIndexMappingA, other, mapping, view))
        {
            maxGeneration = std::max(maxGeneration, other.generation);
            CloseSlot(mapping, view);
        }
        if (ReadHeader(kGlassPatchIndexMappingB, other, mapping, view))
        {
            maxGeneration = std::max(maxGeneration, other.generation);
            CloseSlot(mapping, view);
        }
        const uint64_t generation = maxGeneration + 1;
        const wchar_t* slot = (generation % 2 == 0) ? kGlassPatchIndexMappingA : kGlassPatchIndexMappingB;
        if (!WriteSlot(slot, buffer, generation))
            return fail(L"cannot write index mapping");
        if (error)
            error->clear();
        return true;
    }

    bool GlassPatchIndexLoadForProcess(
        const std::wstring& exeLower, std::vector<GlassPatchDocument>& outDocs, uint64_t* generationOut)
    {
        outDocs.clear();
        Header best{};
        HANDLE bestMapping = nullptr;
        void* bestView = nullptr;
        uint32_t bestTotal = 0;

        for (const wchar_t* name : {kGlassPatchIndexMappingA, kGlassPatchIndexMappingB})
        {
            Header header{};
            HANDLE mapping = nullptr;
            void* view = nullptr;
            if (!ReadHeader(name, header, mapping, view))
                continue;
            if (!bestView || header.generation > best.generation)
            {
                if (bestView)
                    CloseSlot(bestMapping, bestView);
                best = header;
                bestMapping = mapping;
                bestView = view;
                bestTotal = header.totalSize;
            }
            else
            {
                CloseSlot(mapping, view);
            }
        }
        if (!bestView)
            return false; // нет валидного индекса — без фолбэка на файлы

        // Полный вид: таблица + строки + blob-область.
        UnmapViewOfFile(bestView);
        bestView = MapViewOfFile(bestMapping, FILE_MAP_READ, 0, 0, bestTotal);
        if (!bestView)
        {
            CloseHandle(bestMapping);
            return false;
        }
        const auto* bytes = static_cast<const uint8_t*>(bestView);
        const std::wstring wanted = LowerCopy(exeLower);

        bool any = false;
        for (uint32_t i = 0; i < best.entryCount; ++i)
        {
            const auto* raw = bytes + kGlassPatchIndexHeaderBytes + i * kGlassPatchIndexEntryBytes;
            Entry entry{};
            std::memcpy(&entry, raw, sizeof(entry));
            if (entry.exeLen == 0 || entry.docCount == 0 ||
                entry.blobOffset > bestTotal || entry.blobBytes > bestTotal ||
                entry.blobOffset + entry.blobBytes > bestTotal)
                continue;
            const auto* keyBytes = bytes + best.stringsOffset;
            // Позиция строки: строки идут подряд в порядке таблицы.
            // Пересчитываем смещение по предыдущим записям.
            uint32_t keyOffset = 0;
            for (uint32_t j = 0; j < i; ++j)
            {
                Entry prev{};
                std::memcpy(&prev, bytes + kGlassPatchIndexHeaderBytes + j * kGlassPatchIndexEntryBytes,
                            sizeof(prev));
                keyOffset += prev.exeLen * static_cast<uint32_t>(sizeof(wchar_t));
            }
            const wchar_t* key = reinterpret_cast<const wchar_t*>(keyBytes + keyOffset);
            if (_wcsnicmp(key, wanted.c_str(), entry.exeLen) != 0 && _wcsnicmp(key, L"*", 1) != 0)
                continue;
            any = true;
            uint32_t cursor = entry.blobOffset;
            for (uint32_t d = 0; d < entry.docCount; ++d)
            {
                if (cursor + sizeof(uint32_t) > entry.blobBytes)
                    break;
                uint32_t len = 0;
                std::memcpy(&len, bytes + best.blobsOffset + cursor, sizeof(len));
                cursor += sizeof(len);
                if (len == 0 || cursor + len > entry.blobBytes)
                    break;
                const std::string json(reinterpret_cast<const char*>(bytes + best.blobsOffset + cursor), len);
                cursor += len;
                GlassPatchDocument doc;
                std::wstring parseError;
                if (ParseGlassPatchJson(json, doc, &parseError))
                    outDocs.push_back(std::move(doc));
            }
        }

        UnmapViewOfFile(bestView);
        CloseHandle(bestMapping);
        if (generationOut)
            *generationOut = best.generation;
        // Индекс валиден: успех даже без документов для этого процесса.
        (void)any;
        return true;
    }
}
