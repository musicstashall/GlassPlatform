#include "PatchCatalog.h"

#include <GlassPatch.h>

#include <windows.h>
#include <bcrypt.h>
#include <winhttp.h>

#include "../../GlassSetup/third_party/nlohmann/json.hpp"

#include <algorithm>
#include <cctype>
#include <fstream>
#include <iterator>
#include <stdexcept>
#include <string_view>
#include <unordered_set>
#include <utility>

#pragma comment(lib, "winhttp.lib")
#pragma comment(lib, "bcrypt.lib")

namespace GlassPatchCatalog
{
    namespace
    {
        constexpr const wchar_t* kRepoRoot =
            L"https://raw.githubusercontent.com/musicstashall/GlassPlatform/master/";
        constexpr const wchar_t* kCatalogUrl =
            L"https://raw.githubusercontent.com/musicstashall/GlassPlatform/master/Resources/Patches/catalog.json";
        constexpr size_t kMaxCatalogBytes = 512 * 1024;
        constexpr size_t kMaxPatchBytes = 256 * 1024;

        [[nodiscard]] bool EqualsI(std::wstring_view a, std::wstring_view b) noexcept
        {
            return a.size() == b.size() &&
                   (a.empty() || _wcsnicmp(a.data(), b.data(), a.size()) == 0);
        }

        [[nodiscard]] std::wstring Utf8ToWide(std::string_view s)
        {
            if (s.empty())
                return {};
            const int needed = MultiByteToWideChar(
                CP_UTF8, MB_ERR_INVALID_CHARS, s.data(), static_cast<int>(s.size()), nullptr, 0);
            if (needed <= 0)
                return {};
            std::wstring out(static_cast<size_t>(needed), L'\0');
            MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s.data(),
                                static_cast<int>(s.size()), out.data(), needed);
            return out;
        }

        [[nodiscard]] std::string ReadFile(const std::wstring& path, size_t maxBytes,
                                           size_t& actualSize)
        {
            actualSize = 0;
            std::ifstream f(path, std::ios::binary | std::ios::ate);
            if (!f)
                return {};
            const std::streamoff size = f.tellg();
            if (size <= 0 || static_cast<unsigned long long>(size) > maxBytes)
                return {};
            actualSize = static_cast<size_t>(size);
            f.seekg(0, std::ios::beg);
            std::string data(actualSize, '\0');
            f.read(data.data(), static_cast<std::streamsize>(actualSize));
            if (!f)
                return {};
            return data;
        }

        [[nodiscard]] bool WriteBytesAtomic(const std::wstring& path, std::string_view data)
        {
            wchar_t temp[MAX_PATH * 4]{};
            swprintf_s(temp, L"%s.tmp.%lu.%llu", path.c_str(), GetCurrentProcessId(),
                       static_cast<unsigned long long>(GetTickCount64()));
            {
                std::ofstream f(temp, std::ios::binary | std::ios::trunc);
                if (!f)
                    return false;
                f.write(data.data(), static_cast<std::streamsize>(data.size()));
                f.flush();
                if (!f)
                {
                    f.close();
                    DeleteFileW(temp);
                    return false;
                }
            }
            if (!MoveFileExW(temp, path.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
            {
                DeleteFileW(temp);
                return false;
            }
            return true;
        }

        [[nodiscard]] std::wstring Sha256Hex(std::string_view data)
        {
            BCRYPT_ALG_HANDLE alg = nullptr;
            BCRYPT_HASH_HANDLE hash = nullptr;
            std::wstring result;
            if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0)
                return result;
            DWORD objectLen = 0;
            DWORD hashLen = 0;
            DWORD cb = 0;
            bool ok =
                BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH,
                                  reinterpret_cast<PUCHAR>(&objectLen), sizeof(objectLen), &cb, 0) >= 0 &&
                BCryptGetProperty(alg, BCRYPT_HASH_LENGTH,
                                  reinterpret_cast<PUCHAR>(&hashLen), sizeof(hashLen), &cb, 0) >= 0 &&
                objectLen > 0 && hashLen == 32;
            std::vector<BYTE> object(objectLen);
            if (ok)
                ok = BCryptCreateHash(alg, &hash, object.data(), objectLen, nullptr, 0, 0) >= 0;
            if (ok && !data.empty())
                ok = BCryptHashData(
                         hash, reinterpret_cast<PUCHAR>(const_cast<char*>(data.data())),
                         static_cast<ULONG>(data.size()), 0) >= 0;
            BYTE digest[32]{};
            if (ok)
                ok = BCryptFinishHash(hash, digest, sizeof(digest), 0) >= 0;
            if (hash)
                BCryptDestroyHash(hash);
            BCryptCloseAlgorithmProvider(alg, 0);
            if (!ok)
                return {};
            static constexpr wchar_t kHex[] = L"0123456789abcdef";
            result.reserve(64);
            for (const BYTE b : digest)
            {
                result.push_back(kHex[b >> 4]);
                result.push_back(kHex[b & 0x0F]);
            }
            return result;
        }

        [[nodiscard]] bool IsHex64(std::wstring_view s) noexcept
        {
            if (s.size() != 64)
                return false;
            for (const wchar_t c : s)
            {
                if (!((c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'f') ||
                      (c >= L'A' && c <= L'F')))
                    return false;
            }
            return true;
        }

        [[nodiscard]] bool IsSafeFileField(std::wstring_view file) noexcept
        {
            if (file.size() < 20 || file.size() > 256)
                return false;
            static constexpr std::wstring_view kPrefix = L"Resources/Patches/";
            if (file.substr(0, kPrefix.size()) != kPrefix)
                return false;
            if (file.find(L"..") != std::wstring_view::npos ||
                file.find(L'\\') != std::wstring_view::npos ||
                file.find(L':') != std::wstring_view::npos)
                return false;
            for (const wchar_t c : file)
            {
                if (c < 0x20 || c == L' ')
                    return false;
            }
            return true;
        }

        [[nodiscard]] bool IsSafeId(std::wstring_view id) noexcept
        {
            if (id.empty() || id.size() > 80)
                return false;
            auto alnum = [](wchar_t c) noexcept
            {
                return (c >= L'a' && c <= L'z') || (c >= L'A' && c <= L'Z') ||
                       (c >= L'0' && c <= L'9');
            };
            if (!alnum(id.front()))
                return false;
            for (const wchar_t c : id)
            {
                if (!alnum(c) && c != L'.' && c != L'_' && c != L'-')
                    return false;
            }
            return true;
        }

        [[nodiscard]] bool HttpGet(
            const std::wstring& url, size_t maxBytes, std::string& out, std::wstring& error)
        {
            out.clear();
            URL_COMPONENTS uc{};
            uc.dwStructSize = sizeof(uc);
            wchar_t host[256]{};
            wchar_t path[2048]{};
            uc.lpszHostName = host;
            uc.dwHostNameLength = static_cast<DWORD>(std::size(host));
            uc.lpszUrlPath = path;
            uc.dwUrlPathLength = static_cast<DWORD>(std::size(path));
            if (!WinHttpCrackUrl(url.c_str(), 0, 0, &uc) ||
                uc.nScheme != INTERNET_SCHEME_HTTPS ||
                _wcsicmp(host, L"raw.githubusercontent.com") != 0)
            {
                error = L"catalog URL must be HTTPS raw.githubusercontent.com";
                return false;
            }

            HINTERNET session = WinHttpOpen(
                L"GlassUIStudio/1.0", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
                WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
            if (!session)
            {
                error = L"WinHttpOpen failed";
                return false;
            }
            WinHttpSetTimeouts(session, 10000, 10000, 15000, 15000);

            auto closeHandles = [&](HINTERNET request, HINTERNET connect) noexcept
            {
                if (request)
                    WinHttpCloseHandle(request);
                if (connect)
                    WinHttpCloseHandle(connect);
                WinHttpCloseHandle(session);
            };

            HINTERNET connect = WinHttpConnect(session, host, uc.nPort ? uc.nPort : INTERNET_DEFAULT_HTTPS_PORT, 0);
            if (!connect)
            {
                closeHandles(nullptr, nullptr);
                error = L"WinHttpConnect failed";
                return false;
            }
            HINTERNET request = WinHttpOpenRequest(
                connect, L"GET", path, nullptr, WINHTTP_NO_REFERER,
                WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE);
            if (!request)
            {
                closeHandles(nullptr, connect);
                error = L"WinHttpOpenRequest failed";
                return false;
            }

            bool ok = WinHttpSendRequest(
                          request, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                          WINHTTP_NO_REQUEST_DATA, 0, 0, 0) != FALSE &&
                      WinHttpReceiveResponse(request, nullptr) != FALSE;
            DWORD status = 0;
            DWORD statusSize = sizeof(status);
            if (!ok || !WinHttpQueryHeaders(
                           request, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                           WINHTTP_HEADER_NAME_BY_INDEX, &status, &statusSize,
                           WINHTTP_NO_HEADER_INDEX) ||
                status != 200)
            {
                closeHandles(request, connect);
                error = L"HTTP request failed (status " + std::to_wstring(status) + L")";
                return false;
            }

            for (;;)
            {
                DWORD available = 0;
                if (!WinHttpQueryDataAvailable(request, &available))
                {
                    ok = false;
                    break;
                }
                if (available == 0)
                    break;
                if (out.size() + available > maxBytes)
                {
                    error = L"server response is too large";
                    ok = false;
                    break;
                }
                const size_t oldSize = out.size();
                out.resize(oldSize + available);
                DWORD read = 0;
                if (!WinHttpReadData(request, out.data() + oldSize, available, &read) || read == 0)
                {
                    out.resize(oldSize);
                    ok = false;
                    break;
                }
                out.resize(oldSize + read);
            }
            closeHandles(request, connect);
            if (!ok)
            {
                if (error.empty())
                    error = L"HTTP read failed";
                out.clear();
                return false;
            }
            return true;
        }

        [[nodiscard]] bool ParseCatalog(
            std::string_view text, std::vector<Entry>& out, std::wstring& error)
        {
            out.clear();
            try
            {
                const auto root = nlohmann::json::parse(text.begin(), text.end());
                if (!root.is_object() || root.value("schema", "") != "glasspatch-catalog/1" ||
                    !root.contains("items") || !root["items"].is_array())
                {
                    error = L"unsupported catalog format";
                    return false;
                }
                std::unordered_set<std::wstring> ids;
                for (const auto& item : root["items"])
                {
                    if (!item.is_object())
                    {
                        error = L"catalog item must be an object";
                        return false;
                    }
                    auto getString = [&](const char* key, bool required) -> std::wstring
                    {
                        if (!item.contains(key) || item[key].is_null())
                            return {};
                        if (!item[key].is_string())
                            throw std::runtime_error("string field expected");
                        (void)required;
                        return Utf8ToWide(item[key].get<std::string>());
                    };
                    Entry e;
                    try
                    {
                        e.id = getString("id", true);
                        e.title = getString("title", true);
                        e.author = getString("author", false);
                        e.description = getString("description", false);
                        e.scope = getString("scope", true);
                        e.application = getString("application", false);
                        e.minPlatformVersion = getString("minPlatformVersion", false);
                        e.file = getString("file", true);
                        e.sha256 = getString("sha256", true);
                        e.changelog = getString("changelog", false);
                    }
                    catch (const std::exception&)
                    {
                        error = L"catalog string field has a wrong type";
                        return false;
                    }
                    if (!item.contains("size") || !item["size"].is_number_integer())
                    {
                        error = L"catalog item requires numeric size";
                        return false;
                    }
                    const long long signedSize = item["size"].get<long long>();
                    if (signedSize < 0)
                    {
                        error = L"catalog item size must be non-negative";
                        return false;
                    }
                    e.size = static_cast<unsigned long long>(signedSize);

                    if (!IsSafeId(e.id) || e.title.empty() || e.title.size() > 160 ||
                        !IsSafeFileField(e.file) || !IsHex64(e.sha256) ||
                        e.size == 0 || e.size > kMaxPatchBytes ||
                        !(EqualsI(e.scope, L"all") || EqualsI(e.scope, L"process")))
                    {
                        error = L"catalog item has invalid fields: " + e.id;
                        return false;
                    }
                    if (!ids.insert(e.id).second)
                    {
                        error = L"duplicate catalog id: " + e.id;
                        return false;
                    }
                    out.push_back(std::move(e));
                }
            }
            catch (const std::exception&)
            {
                error = L"catalog is not valid JSON";
                return false;
            }
            return true;
        }

        [[nodiscard]] bool ValidateCachedPatch(
            const Entry& entry, const std::string& bytes, GlassShared::GlassPatchDocument& doc,
            std::wstring& error)
        {
            if (entry.sha256.size() != 64)
            {
                error = L"catalog entry has no valid SHA-256";
                return false;
            }
            const std::wstring hash = Sha256Hex(bytes);
            if (!EqualsI(hash, entry.sha256))
            {
                error = L"SHA-256 mismatch";
                return false;
            }

            const std::wstring tempDir = GlassShared::GlassPatchCacheDirectory();
            if (tempDir.empty())
            {
                error = L"cannot resolve patch cache directory";
                return false;
            }
            const std::wstring temp = tempDir + L"\\verify." + entry.id + L"." +
                                      std::to_wstring(GetCurrentProcessId()) + L".tmp";
            if (!WriteBytesAtomic(temp, bytes))
            {
                error = L"cannot stage patch for validation";
                return false;
            }
            const bool loaded = GlassShared::LoadGlassPatchFile(temp.c_str(), doc, &error);
            DeleteFileW(temp.c_str());
            if (!loaded)
                return false;
            if (doc.id != entry.id)
            {
                error = L"patch id does not match catalog entry";
                return false;
            }
            const std::wstring scopeName = GlassShared::GlassPatchScopeName(doc.scope);
            if (!EqualsI(scopeName, entry.scope))
            {
                error = L"patch scope does not match catalog entry";
                return false;
            }
            return true;
        }
    }

    std::wstring CatalogCachePath()
    {
        const std::wstring dir = GlassShared::GlassPatchCacheDirectory();
        return dir.empty() ? std::wstring() : dir + L"\\catalog.json";
    }

    std::wstring CachedPathFor(const Entry& entry)
    {
        const std::wstring dir = GlassShared::GlassPatchCacheDirectory();
        return dir.empty() ? std::wstring() : dir + L"\\" + entry.id + L".glasspatch";
    }

    bool FetchCatalog(FetchResult& out, std::wstring& error)
    {
        out = {};
        error.clear();
        std::string raw;
        std::wstring networkError;
        const bool online = HttpGet(kCatalogUrl, kMaxCatalogBytes, raw, networkError);

        std::vector<Entry> items;
        std::wstring parseError;
        if (online && ParseCatalog(raw, items, parseError))
        {
            const std::wstring cache = CatalogCachePath();
            if (!cache.empty())
            {
                if (!WriteBytesAtomic(cache, raw))
                    error = L"catalog received, but cache write failed";
            }
            out.items = std::move(items);
            out.fromCache = false;
            return true;
        }

        // Сеть недоступна/ответ повреждён — пробуем офлайн-кэш.
        std::wstring cacheError;
        size_t ignored = 0;
        const std::wstring cache = CatalogCachePath();
        if (cache.empty())
        {
            error = online ? parseError : networkError;
            return false;
        }
        const std::string cachedRaw = ReadFile(cache, kMaxCatalogBytes, ignored);
        if (cachedRaw.empty() || !ParseCatalog(cachedRaw, items, cacheError))
        {
            error = online ? (parseError.empty() ? networkError : parseError)
                           : (networkError + L"; cache: " + cacheError);
            return false;
        }
        out.items = std::move(items);
        out.fromCache = true;
        error.clear();
        return true;
    }

    bool DownloadPatch(const Entry& entry, std::wstring& cachedPath, std::wstring& error)
    {
        cachedPath.clear();
        error.clear();
        if (!IsSafeFileField(entry.file) || !IsHex64(entry.sha256))
        {
            error = L"invalid catalog entry";
            return false;
        }
        const std::wstring url = std::wstring(kRepoRoot) + entry.file;
        std::string bytes;
        if (!HttpGet(url, kMaxPatchBytes, bytes, error))
            return false;
        if (entry.size != 0 && bytes.size() != entry.size)
        {
            error = L"downloaded patch size does not match catalog";
            return false;
        }
        if (!EqualsI(Sha256Hex(bytes), entry.sha256))
        {
            error = L"downloaded patch SHA-256 mismatch";
            return false;
        }
        GlassShared::GlassPatchDocument doc;
        if (!ValidateCachedPatch(entry, bytes, doc, error))
            return false;

        const std::wstring path = CachedPathFor(entry);
        if (path.empty() || !WriteBytesAtomic(path, bytes))
        {
            error = L"cannot write patch cache";
            return false;
        }
        cachedPath = path;
        return true;
    }

    bool EnablePatch(const Entry& entry, const std::wstring& cachedPath, std::wstring& error)
    {
        error.clear();
        if (cachedPath.empty())
        {
            error = L"patch is not downloaded";
            return false;
        }
        size_t size = 0;
        const std::string bytes = ReadFile(cachedPath, kMaxPatchBytes, size);
        if (bytes.empty())
        {
            error = L"cached patch is missing or too large";
            return false;
        }
        GlassShared::GlassPatchDocument doc;
        if (!ValidateCachedPatch(entry, bytes, doc, error))
            return false;
        const std::wstring enabledDir = GlassShared::GlassPatchEnabledDirectory();
        if (enabledDir.empty())
        {
            error = L"cannot resolve Enabled directory";
            return false;
        }
        const std::wstring target = enabledDir + L"\\" + entry.id + L".glasspatch";
        if (!WriteBytesAtomic(target, bytes))
        {
            error = L"cannot write Enabled snapshot";
            return false;
        }
        return true;
    }

    bool IsEnabled(const Entry& entry)
    {
        const std::wstring enabledDir = GlassShared::GlassPatchEnabledDirectory();
        if (enabledDir.empty())
            return false;
        const std::wstring target = enabledDir + L"\\" + entry.id + L".glasspatch";
        return GetFileAttributesW(target.c_str()) != INVALID_FILE_ATTRIBUTES;
    }
}
