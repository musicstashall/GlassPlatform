#include <Windows.h>
#include <ShlObj.h>
#include <bcrypt.h>
#include <wincodec.h>
#include <wil/com.h>
#include <ReflectionProfileApi.h>
#include <DebugLog.h>
#include <Helpers/RealUserReg.h>
#include <GlassPlatformTask.h>
#include <ReloadRenderFlags.h>
#include <algorithm>
#include <atomic>
#include <string>
#include <string_view>
#include <vector>
#include <cstdio>
#include <cwchar>
#include <cwctype>
#ifndef _WIN64
#pragma comment(linker, "/EXPORT:GlassSettings_CaptureReflectionProfileV1=_GlassSettings_CaptureReflectionProfileV1@4")
#pragma comment(linker, "/EXPORT:GlassSettings_SignalReflectionDisplayChangeV1=_GlassSettings_SignalReflectionDisplayChangeV1@0")
#pragma comment(linker, "/EXPORT:GlassSettings_SignalReflectionEnvironmentChangeV1=_GlassSettings_SignalReflectionEnvironmentChangeV1@4")
#pragma comment(linker, "/EXPORT:GlassSettings_TickReflectionProfilesV1=_GlassSettings_TickReflectionProfilesV1@0")
#endif
#pragma comment(lib, "bcrypt.lib")
#pragma comment(lib, "windowscodecs.lib")

namespace
{
    using namespace Shared::ReflectionProfiles;
    ULONGLONG due = 0;
    ULONGLONG environmentDue = 0;
    DWORD pendingEnvironmentChanges = 0;
    std::wstring lastKey;
    std::atomic<ULONGLONG> temporarySequence{ 0 };
    struct Key
    {
        HKEY value = nullptr;
        ~Key() { if (value) RegCloseKey(value); }
    };
    struct TemporaryFile
    {
        std::wstring path;
        ~TemporaryFile() { if (!path.empty()) DeleteFileW(path.c_str()); }
    };
    std::wstring ReadString(HKEY key, const wchar_t* name)
    {
        DWORD bytes = 0, type = 0;
        if (RegQueryValueExW(key, name, nullptr, &type, nullptr, &bytes) || type != REG_SZ || bytes > 65536) return {};
        std::vector<wchar_t> text(bytes / sizeof(wchar_t) + 1, 0);
        if (RegQueryValueExW(key, name, nullptr, &type, reinterpret_cast<BYTE*>(text.data()), &bytes)) return {};
        return text.data();
    }
    void WriteString(HKEY key, const wchar_t* name, const std::wstring& value)
    {
        const auto error = RegSetValueExW(key, name, 0, REG_SZ,
            reinterpret_cast<const BYTE*>(value.c_str()), static_cast<DWORD>((value.size() + 1) * sizeof(wchar_t)));
        if (error) throw error;
    }
    void WriteDword(HKEY key, const wchar_t* name, DWORD value)
    {
        const auto error = RegSetValueExW(key, name, 0, REG_DWORD,
            reinterpret_cast<const BYTE*>(&value), sizeof(value));
        if (error) throw error;
    }
    bool ReadDwordValue(HKEY key, const wchar_t* name, DWORD& value)
    {
        DWORD type = 0, bytes = sizeof(value);
        return RegQueryValueExW(key, name, nullptr, &type,
            reinterpret_cast<BYTE*>(&value), &bytes) == ERROR_SUCCESS
            && type == REG_DWORD && bytes == sizeof(value);
    }
    bool ReadDwordPath(const wchar_t* subkey, const wchar_t* name, DWORD& value)
    {
        Key key;
        if (RegOpenKeyExW(HKEY_CURRENT_USER, subkey, 0, KEY_READ | KEY_WOW64_64KEY, &key.value)) return false;
        return ReadDwordValue(key.value, name, value);
    }
    bool JsonStringEnd(const std::wstring& json, size_t quote, size_t& end) noexcept
    {
        if (quote >= json.size() || json[quote] != L'"') return false;
        for (size_t i = quote + 1; i < json.size(); ++i)
        {
            if (json[i] == L'\\') { if (++i >= json.size()) return false; continue; }
            if (json[i] == L'"') { end = i + 1; return true; }
        }
        return false;
    }
    bool JsonPropertyRange(const std::wstring& json, const wchar_t* property, size_t& valueStart, size_t& valueEnd) noexcept
    {
        if (!property) return false;
        const std::wstring_view wanted(property);
        bool found = false;
        for (size_t i = 0; i < json.size();)
        {
            if (json[i] != L'"') { ++i; continue; }
            size_t stringEnd = 0;
            if (!JsonStringEnd(json, i, stringEnd)) return false;
            const size_t contentStart = i + 1;
            const size_t contentLength = stringEnd - contentStart - 1;
            const bool exactName = contentLength == wanted.size()
                && json.compare(contentStart, contentLength, wanted) == 0;
            size_t after = stringEnd;
            while (after < json.size() && std::iswspace(json[after])) ++after;
            if (exactName && after < json.size() && json[after] == L':')
            {
                if (found) return false;
                valueStart = after + 1;
                while (valueStart < json.size() && std::iswspace(json[valueStart])) ++valueStart;
                if (valueStart >= json.size()) return false;
                if (json[valueStart] == L'"')
                {
                    if (!JsonStringEnd(json, valueStart, valueEnd)) return false;
                }
                else
                {
                    valueEnd = valueStart;
                    while (valueEnd < json.size() && !iswspace(json[valueEnd])
                        && json[valueEnd] != L',' && json[valueEnd] != L'}' && json[valueEnd] != L']')
                        ++valueEnd;
                    if (valueEnd == valueStart) return false;
                }
                found = true;
            }
            i = stringEnd;
        }
        return found;
    }
    bool ReadJsonDword(const std::wstring& json, const wchar_t* property, DWORD& value,
        std::wstring* rawValue = nullptr)
    {
        size_t start = 0, end = 0;
        if (!JsonPropertyRange(json, property, start, end) || json[start] == L'"') return false;
        const std::wstring raw = json.substr(start, end - start);
        wchar_t* parsedEnd = nullptr;
        const unsigned long long parsed = std::wcstoull(raw.c_str(), &parsedEnd, 10);
        if (!parsedEnd || parsedEnd == raw.c_str() || *parsedEnd || parsed > 0xFFFFFFFFull) return false;
        value = static_cast<DWORD>(parsed);
        if (rawValue) *rawValue = raw;
        return true;
    }
    bool ReadJsonNullableBool(const std::wstring& json, const wchar_t* property,
        bool& value, bool& isNull, std::wstring& rawValue)
    {
        size_t start = 0, end = 0;
        if (!JsonPropertyRange(json, property, start, end)) return false;
        rawValue = json.substr(start, end - start);
        if (rawValue == L"null") { isNull = true; return true; }
        if (rawValue == L"true") { value = true; isNull = false; return true; }
        if (rawValue == L"false") { value = false; isNull = false; return true; }
        return false;
    }
    bool ReadJsonNullableDword(const std::wstring& json, const wchar_t* property,
        DWORD& value, bool& isNull, std::wstring& rawValue)
    {
        size_t start = 0, end = 0;
        if (!JsonPropertyRange(json, property, start, end) || json[start] == L'"') return false;
        rawValue = json.substr(start, end - start);
        if (rawValue == L"null") { isNull = true; return true; }
        wchar_t* parsedEnd = nullptr;
        const unsigned long long parsed = std::wcstoull(rawValue.c_str(), &parsedEnd, 10);
        if (!parsedEnd || parsedEnd == rawValue.c_str() || *parsedEnd || parsed > 0xFFFFFFFFull) return false;
        value = static_cast<DWORD>(parsed);
        isNull = false;
        return true;
    }
    bool JsonStringEquals(const std::wstring& json, const wchar_t* property, const std::wstring& expected)
    {
        size_t start = 0, end = 0;
        if (!JsonPropertyRange(json, property, start, end) || end - start < 2
            || json[start] != L'"' || json[end - 1] != L'"') return false;
        std::wstring decoded;
        for (size_t i = start + 1; i + 1 < end; ++i)
        {
            wchar_t value = json[i];
            if (value == L'\\')
            {
                if (++i + 1 >= end) return false;
                switch (json[i])
                {
                case L'"': value = L'"'; break;
                case L'\\': value = L'\\'; break;
                case L'/': value = L'/'; break;
                case L'b': value = L'\b'; break;
                case L'f': value = L'\f'; break;
                case L'n': value = L'\n'; break;
                case L'r': value = L'\r'; break;
                case L't': value = L'\t'; break;
                case L'u':
                {
                    if (i + 4 >= end) return false;
                    wchar_t unit = 0;
                    for (int digit = 0; digit < 4; ++digit)
                    {
                        const wchar_t c = json[++i];
                        const int nibble = c >= L'0' && c <= L'9' ? c - L'0'
                            : c >= L'a' && c <= L'f' ? c - L'a' + 10
                            : c >= L'A' && c <= L'F' ? c - L'A' + 10 : -1;
                        if (nibble < 0) return false;
                        unit = static_cast<wchar_t>((unit << 4) | nibble);
                    }
                    value = unit;
                    break;
                }
                default: return false;
                }
            }
            decoded.push_back(value);
        }
        return decoded == expected;
    }
    bool ReplaceJsonValue(std::wstring& json, const wchar_t* property,
        const std::wstring& expected, const std::wstring& replacement)
    {
        size_t start = 0, end = 0;
        if (!JsonPropertyRange(json, property, start, end)
            || json.compare(start, end - start, expected) != 0) return false;
        json.replace(start, end - start, replacement);
        return true;
    }
    bool ReplaceJsonString(std::wstring& json, const wchar_t* property,
        const std::wstring& expected, const std::wstring& replacement)
    {
        return ReplaceJsonValue(json, property, L"\"" + expected + L"\"", L"\"" + replacement + L"\"");
    }
    bool ReadCurrentThemeIsDark()
    {
        DWORD appsUseLightTheme = 1;
        (void)ReadDwordPath(L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize",
            L"AppsUseLightTheme", appsUseLightTheme);
        return appsUseLightTheme == 0;
    }
    DWORD ReadCurrentAccentRgb()
    {
        constexpr DWORD fallback = 0x000078D7u;
        constexpr auto explorerAccent = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Accent";
        constexpr auto colorHistory = L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\History\\Colors";
        constexpr auto dwmPath = L"Software\\Microsoft\\Windows\\DWM";
        Key accent;
        if (!RegOpenKeyExW(HKEY_CURRENT_USER, explorerAccent, 0, KEY_READ | KEY_WOW64_64KEY, &accent.value))
        {
            BYTE palette[4096]{};
            DWORD type = 0, bytes = sizeof(palette);
            if (RegQueryValueExW(accent.value, L"AccentPalette", nullptr, &type, palette, &bytes) == ERROR_SUCCESS
                && type == REG_BINARY && bytes >= 16)
                return (DWORD(palette[12]) << 16) | (DWORD(palette[13]) << 8) | palette[14];
        }
        DWORD history = 0;
        if (ReadDwordPath(colorHistory, L"ColorHistory0", history))
            return (history & 0xFFu) << 16 | (history & 0xFF00u) | ((history >> 16) & 0xFFu);
        DWORD accentColor = 0, colorizationColor = 0;
        const bool hasAccent = ReadDwordPath(dwmPath, L"AccentColor", accentColor);
        const bool hasColorization = ReadDwordPath(dwmPath, L"ColorizationColor", colorizationColor);
        if (hasAccent)
        {
            const DWORD colorRefRgb = (accentColor & 0xFFu) << 16
                | (accentColor & 0xFF00u) | ((accentColor >> 16) & 0xFFu);
            const DWORD argbRgb = accentColor & 0x00FFFFFFu;
            if (hasColorization && colorRefRgb == (colorizationColor & 0x00FFFFFFu)) return colorRefRgb;
            if (hasColorization && argbRgb == (colorizationColor & 0x00FFFFFFu)) return argbRgb;
            return colorRefRgb;
        }
        return hasColorization ? colorizationColor & 0x00FFFFFFu : fallback;
    }
    bool SafeFile(const std::wstring& path)
    {
        auto current = path;
        while (!current.empty())
        {
            const DWORD attributes = GetFileAttributesW(current.c_str());
            if (attributes == INVALID_FILE_ATTRIBUTES || (attributes & FILE_ATTRIBUTE_REPARSE_POINT)) return false;
            auto slash = current.find_last_of(L"\\/");
            if (slash == std::wstring::npos || slash <= 2) break;
            current.resize(slash);
        }
        return true;
    }
    // Shared ProgramData root. Each user writes only to its SID child directory.
    std::wstring PublishedRootDirectory()
    {
        std::wstring directory;
        PWSTR programData = nullptr;
        if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_ProgramData, 0, nullptr, &programData)))
        {
            directory = std::wstring(programData) + L"\\OpenGlass\\Presets\\Textured";
            CoTaskMemFree(programData);
        }
        return directory;
    }
    std::wstring PublishedDirectory()
    {
        const auto root = PublishedRootDirectory();
        wchar_t sid[128]{};
        if (root.empty() || !Shared::RealUserReg::TryGetUserSidString(sid, ARRAYSIZE(sid))) return {};
        return root + L"\\" + sid;
    }
    bool IsProfileCanvasName(const std::wstring& name)
    {
        if (name.size() < 4 || _wcsicmp(name.c_str() + name.size() - 4, L".png")) return false;
        const auto key = name.substr(0, name.size() - 4);
        const auto first = key.find(L'_');
        const auto second = first == std::wstring::npos ? std::wstring::npos : key.find(L'_', first + 1);
        if (first == std::wstring::npos || second == std::wstring::npos
            || key.find(L'_', second + 1) != std::wstring::npos) return false;
        const auto resolution = key.substr(0, first);
        const auto x = resolution.find(L'x');
        if (x == std::wstring::npos || resolution.find(L'x', x + 1) != std::wstring::npos) return false;
        const auto isDigitRange = [](const std::wstring& value, size_t begin, size_t end)
        {
            return begin < end && std::all_of(value.begin() + begin, value.begin() + end,
                [](wchar_t c) { return c >= L'0' && c <= L'9'; });
        };
        if (!isDigitRange(resolution, 0, x) || !isDigitRange(resolution, x + 1, resolution.size())) return false;
        const auto dpi = key.substr(first + 1, second - first - 1);
        if (dpi.size() <= 3 || _wcsnicmp(dpi.c_str(), L"DPI", 3) || !isDigitRange(dpi, 3, dpi.size())) return false;
        const auto hash = key.substr(second + 1);
        return hash.size() == 16 && std::all_of(hash.begin(), hash.end(), [](wchar_t c)
        {
            return (c >= L'0' && c <= L'9') || (c >= L'A' && c <= L'F') || (c >= L'a' && c <= L'f');
        });
    }
    bool InsidePublishedDirectory(const std::wstring& path)
    {
        const auto directory = PublishedDirectory();
        if (directory.empty() || path.size() <= directory.size() + 1) return false;
        if (_wcsnicmp(path.c_str(), directory.c_str(), directory.size()) != 0) return false;
        if (path[directory.size()] != L'\\') return false;
        const auto name = path.substr(directory.size() + 1);
        return name.find_first_of(L"\\/:") == std::wstring::npos
            && name.find(L"..") == std::wstring::npos
            && IsProfileCanvasName(name);
    }
    bool ValidHash(const std::wstring& path, const std::wstring& expected, LONG width, LONG height,
        std::wstring* actualHash = nullptr)
    {
        if ((!actualHash && expected.size() != 64)
            || (actualHash && !expected.empty() && expected.size() != 64)
            || !SafeFile(path)) return false;
        HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
        if (file == INVALID_HANDLE_VALUE) return false;
        LARGE_INTEGER length{};
        if (!GetFileSizeEx(file, &length) || length.QuadPart <= 0 || length.QuadPart > 67108864) { CloseHandle(file); return false; }
        // Check actual PNG signature/IHDR and canvas dimensions, not only its filename.
        BYTE header[24]{}; DWORD headerRead = 0;
        const BYTE signature[] = {137, 80, 78, 71, 13, 10, 26, 10};
        bool validHeader = ReadFile(file, header, sizeof(header), &headerRead, nullptr) && headerRead == sizeof(header);
        for (int i = 0; i < 8; ++i) validHeader = validHeader && header[i] == signature[i];
        auto integer = [&](int offset) -> DWORD { return (DWORD(header[offset]) << 24) | (DWORD(header[offset + 1]) << 16)
            | (DWORD(header[offset + 2]) << 8) | header[offset + 3]; };
        validHeader = validHeader && integer(8) == 13 && header[12] == 'I' && header[13] == 'H'
            && header[14] == 'D' && header[15] == 'R' && integer(16) == DWORD(width) && integer(20) == DWORD(height);
        if (!validHeader || SetFilePointer(file, 0, nullptr, FILE_BEGIN) == INVALID_SET_FILE_POINTER)
        { CloseHandle(file); return false; }
        BCRYPT_ALG_HANDLE algorithm = nullptr;
        BCRYPT_HASH_HANDLE hash = nullptr;
        bool ok = BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) >= 0;
        if (ok) ok = BCryptCreateHash(algorithm, &hash, nullptr, 0, nullptr, 0, 0) >= 0;
        BYTE buffer[65536], digest[32]; DWORD read = 0;
        while (ok)
        {
            if (!ReadFile(file, buffer, sizeof(buffer), &read, nullptr)) { ok = false; break; }
            if (!read) break;
            ok = BCryptHashData(hash, buffer, read, 0) >= 0;
        }
        if (ok) ok = BCryptFinishHash(hash, digest, sizeof(digest), 0) >= 0;
        if (hash) BCryptDestroyHash(hash);
        if (algorithm) BCryptCloseAlgorithmProvider(algorithm, 0);
        CloseHandle(file);
        if (!ok) return false;
        std::wstring hex;
        for (BYTE value : digest) { hex += L"0123456789ABCDEF"[value >> 4]; hex += L"0123456789ABCDEF"[value & 15]; }
        if (actualHash) *actualHash = hex;
        return expected.empty() ? actualHash != nullptr : _wcsicmp(hex.c_str(), expected.c_str()) == 0;
    }
    HRESULT LoadCanvasPixels(const std::wstring& path, LONG expectedWidth, LONG expectedHeight,
        std::vector<BYTE>& pixels)
    {
        wil::com_ptr<IWICImagingFactory> factory;
        HRESULT hr = CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
            IID_PPV_ARGS(factory.put()));
        if (FAILED(hr)) return hr;
        wil::com_ptr<IWICBitmapDecoder> decoder;
        hr = factory->CreateDecoderFromFilename(path.c_str(), nullptr, GENERIC_READ,
            WICDecodeMetadataCacheOnLoad, decoder.put());
        if (FAILED(hr)) return hr;
        wil::com_ptr<IWICBitmapFrameDecode> frame;
        hr = decoder->GetFrame(0, frame.put());
        if (FAILED(hr)) return hr;
        UINT width = 0, height = 0;
        hr = frame->GetSize(&width, &height);
        if (FAILED(hr)) return hr;
        if (width != static_cast<UINT>(expectedWidth) || height != static_cast<UINT>(expectedHeight)
            || !width || !height || width > 16384 || height > 16384
            || static_cast<ULONGLONG>(width) * height > 33554432ull)
            return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
        const ULONGLONG byteCount = static_cast<ULONGLONG>(width) * height * 4;
        if (byteCount > MAXDWORD) return HRESULT_FROM_WIN32(ERROR_FILE_TOO_LARGE);
        wil::com_ptr<IWICFormatConverter> converter;
        hr = factory->CreateFormatConverter(converter.put());
        if (FAILED(hr)) return hr;
        hr = converter->Initialize(frame.get(), GUID_WICPixelFormat32bppBGRA,
            WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom);
        if (FAILED(hr)) return hr;
        try { pixels.resize(static_cast<size_t>(byteCount)); }
        catch (...) { return E_OUTOFMEMORY; }
        return converter->CopyPixels(nullptr, width * 4, static_cast<UINT>(byteCount), pixels.data());
    }
    HRESULT WriteCanvasPixels(const std::wstring& path, LONG width, LONG height,
        const std::vector<BYTE>& pixels)
    {
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384
            || static_cast<ULONGLONG>(width) * height > 33554432ull
            || pixels.size() != static_cast<size_t>(width) * height * 4
            || pixels.size() > MAXDWORD)
            return E_INVALIDARG;
        wil::com_ptr<IWICImagingFactory> factory;
        HRESULT hr = CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
            IID_PPV_ARGS(factory.put()));
        if (FAILED(hr)) return hr;
        wil::com_ptr<IWICStream> stream;
        hr = factory->CreateStream(stream.put());
        if (FAILED(hr)) return hr;
        hr = stream->InitializeFromFilename(path.c_str(), GENERIC_WRITE);
        if (FAILED(hr)) return hr;
        wil::com_ptr<IWICBitmapEncoder> encoder;
        hr = factory->CreateEncoder(GUID_ContainerFormatPng, nullptr, encoder.put());
        if (FAILED(hr)) return hr;
        hr = encoder->Initialize(stream.get(), WICBitmapEncoderNoCache);
        if (FAILED(hr)) return hr;
        wil::com_ptr<IWICBitmapFrameEncode> frame;
        wil::com_ptr<IPropertyBag2> options;
        hr = encoder->CreateNewFrame(frame.put(), options.put());
        if (FAILED(hr)) return hr;
        hr = frame->Initialize(options.get());
        if (FAILED(hr)) return hr;
        hr = frame->SetSize(static_cast<UINT>(width), static_cast<UINT>(height));
        if (FAILED(hr)) return hr;
        WICPixelFormatGUID format = GUID_WICPixelFormat32bppBGRA;
        hr = frame->SetPixelFormat(&format);
        if (FAILED(hr)) return hr;
        if (!IsEqualGUID(format, GUID_WICPixelFormat32bppBGRA)) return WINCODEC_ERR_UNSUPPORTEDPIXELFORMAT;
        hr = frame->WritePixels(static_cast<UINT>(height), static_cast<UINT>(width) * 4,
            static_cast<UINT>(pixels.size()), const_cast<BYTE*>(pixels.data()));
        if (FAILED(hr)) return hr;
        hr = frame->Commit();
        if (FAILED(hr)) return hr;
        hr = encoder->Commit();
        if (FAILED(hr)) return hr;
        return stream->Commit(STGC_DEFAULT);
    }
    std::wstring MakeTemporarySiblingPath(const std::wstring& target, const wchar_t* tag)
    {
        const auto slash = target.find_last_of(L"\\/");
        if (slash == std::wstring::npos) return {};
        for (int attempt = 0; attempt < 32; ++attempt)
        {
            const ULONGLONG sequence = temporarySequence.fetch_add(1, std::memory_order_relaxed);
            wchar_t name[96]{};
            swprintf_s(name, L".GlassReflection-%lu-%016llX-%ls.tmp",
                GetCurrentProcessId(), GetTickCount64() ^ sequence, tag);
            std::wstring path = target.substr(0, slash + 1) + name;
            if (GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES
                && GetLastError() == ERROR_FILE_NOT_FOUND) return path;
        }
        return {};
    }
    DWORD EstimateCanvasRgb(const std::vector<BYTE>& pixels)
    {
        ULONGLONG blue = 0, green = 0, red = 0, count = 0;
        for (size_t i = 0; i + 3 < pixels.size(); i += 4)
        {
            if (!pixels[i + 3]) continue;
            blue += pixels[i]; green += pixels[i + 1]; red += pixels[i + 2]; ++count;
        }
        if (!count) return 0;
        return (static_cast<DWORD>(red / count) << 16)
            | (static_cast<DWORD>(green / count) << 8)
            | static_cast<DWORD>(blue / count);
    }
    void SetCanvasRgb(std::vector<BYTE>& pixels, DWORD rgb)
    {
        const BYTE red = static_cast<BYTE>((rgb >> 16) & 255);
        const BYTE green = static_cast<BYTE>((rgb >> 8) & 255);
        const BYTE blue = static_cast<BYTE>(rgb & 255);
        for (size_t i = 0; i + 3 < pixels.size(); i += 4)
        {
            pixels[i] = blue;
            pixels[i + 1] = green;
            pixels[i + 2] = red;
        }
    }
    void ShiftCanvasRgb(std::vector<BYTE>& pixels, DWORD oldRgb, DWORD newRgb)
    {
        const int deltaRed = static_cast<int>((newRgb >> 16) & 255) - static_cast<int>((oldRgb >> 16) & 255);
        const int deltaGreen = static_cast<int>((newRgb >> 8) & 255) - static_cast<int>((oldRgb >> 8) & 255);
        const int deltaBlue = static_cast<int>(newRgb & 255) - static_cast<int>(oldRgb & 255);
        for (size_t i = 0; i + 3 < pixels.size(); i += 4)
        {
            pixels[i] = static_cast<BYTE>(std::clamp(static_cast<int>(pixels[i]) + deltaBlue, 0, 255));
            pixels[i + 1] = static_cast<BYTE>(std::clamp(static_cast<int>(pixels[i + 1]) + deltaGreen, 0, 255));
            pixels[i + 2] = static_cast<BYTE>(std::clamp(static_cast<int>(pixels[i + 2]) + deltaRed, 0, 255));
        }
    }
    struct Enumeration { Snapshot* snapshot; HRESULT error = S_OK; };
    BOOL CALLBACK Enumerate(HMONITOR monitor, HDC, LPRECT rect, LPARAM data)
    {
        auto& state = *reinterpret_cast<Enumeration*>(data);
        auto& snapshot = *state.snapshot;
        if (snapshot.count >= 32) { state.error = HRESULT_FROM_WIN32(ERROR_BUFFER_OVERFLOW); return FALSE; }
        using DpiFn = HRESULT(WINAPI*)(HMONITOR, int, UINT*, UINT*);
        HMODULE shcore = LoadLibraryExW(L"shcore.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        auto dpi = shcore ? reinterpret_cast<DpiFn>(GetProcAddress(shcore, "GetDpiForMonitor")) : nullptr;
        UINT x = 96, y = 96;
        if (dpi) state.error = dpi(monitor, 0, &x, &y);
        else state.error = HRESULT_FROM_WIN32(ERROR_PROC_NOT_FOUND);
        if (shcore) FreeLibrary(shcore);
        if (FAILED(state.error)) return FALSE;
        snapshot.monitors[snapshot.count++] = {rect->left, rect->top, rect->right - rect->left, rect->bottom - rect->top, x, y};
        return TRUE;
    }
    HRESULT CaptureSnapshot(Snapshot* snapshot)
    {
        if (!snapshot || snapshot->size != sizeof(Snapshot)) return E_INVALIDARG;
        *snapshot = {}; snapshot->size = sizeof(Snapshot); snapshot->version = Version;
        auto previous = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        if (!previous) return HRESULT_FROM_WIN32(GetLastError());
        Enumeration state{snapshot};
        const BOOL ok = EnumDisplayMonitors(nullptr, nullptr, Enumerate, reinterpret_cast<LPARAM>(&state));
        if (previous) SetThreadDpiAwarenessContext(previous);
        if (!ok || FAILED(state.error) || !snapshot->count) return FAILED(state.error) ? state.error : E_FAIL;
        auto begin = snapshot->monitors;
        std::sort(begin, begin + snapshot->count, [](const Monitor& a, const Monitor& b)
        {
            if (a.x != b.x) return a.x < b.x;
            if (a.y != b.y) return a.y < b.y;
            if (a.width != b.width) return a.width < b.width;
            if (a.height != b.height) return a.height < b.height;
            if (a.dpiX != b.dpiX) return a.dpiX < b.dpiX;
            return a.dpiY < b.dpiY;
        });
        LONG left = begin[0].x, top = begin[0].y, right = left, bottom = top;
        for (UINT i = 0; i < snapshot->count; i++)
        {
            auto& m = begin[i]; left = (std::min)(left, m.x); top = (std::min)(top, m.y);
            right = (std::max)(right, m.x + m.width); bottom = (std::max)(bottom, m.y + m.height);
        }
        snapshot->width = right - left; snapshot->height = bottom - top;
        // FNV-1a over canonical explicit integers (not struct padding or device IDs).
        ULONGLONG fingerprint = 14695981039346656037ull;
        for (UINT i = 0; i < snapshot->count; i++)
        {
            auto m = begin[i]; m.x -= left; m.y -= top;
            const DWORD values[] = {static_cast<DWORD>(m.x), static_cast<DWORD>(m.y), static_cast<DWORD>(m.width), static_cast<DWORD>(m.height), m.dpiX, m.dpiY};
            for (DWORD value : values) for (int byte = 0; byte < 4; byte++) { fingerprint ^= (value >> (8 * byte)) & 255; fingerprint *= 1099511628211ull; }
        }
        swprintf_s(snapshot->key, L"%ldx%ld_DPI%u_%016llX", snapshot->width, snapshot->height, begin[0].dpiX, fingerprint);
        return S_OK;
    }
    struct ComApartment
    {
        HRESULT result = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        bool initialized = SUCCEEDED(result);
        ~ComApartment() { if (initialized) CoUninitialize(); }
        bool Usable() const noexcept { return SUCCEEDED(result) || result == RPC_E_CHANGED_MODE; }
    };
    HRESULT RefreshDynamicCanvas(DWORD changes, bool& canvasUpdated)
    {
        canvasUpdated = false;
        Snapshot current{}; current.size = sizeof(current);
        HRESULT captured = CaptureSnapshot(&current);
        if (FAILED(captured)) return captured;
        HANDLE mutex = CreateMutexW(nullptr, FALSE, MutexName);
        if (!mutex) return HRESULT_FROM_WIN32(GetLastError());
        const DWORD wait = WaitForSingleObject(mutex, 0);
        if (wait != WAIT_OBJECT_0 && wait != WAIT_ABANDONED)
        {
            const DWORD error = wait == WAIT_TIMEOUT ? ERROR_BUSY : GetLastError();
            CloseHandle(mutex);
            return HRESULT_FROM_WIN32(error ? error : ERROR_GEN_FAILURE);
        }
        HRESULT result = E_FAIL;
        try
        {
            result = [&]() -> HRESULT
            {
                Key root, profile;
                if (RegOpenKeyExW(HKEY_CURRENT_USER, RegistryRoot, 0,
                    KEY_READ | KEY_WRITE | KEY_WOW64_64KEY, &root.value)) return S_FALSE;
                const std::wstring subkey = std::wstring(L"Profiles\\") + current.key;
                if (RegOpenKeyExW(root.value, subkey.c_str(), 0,
                    KEY_READ | KEY_WRITE, &profile.value)) return S_FALSE;
                DWORD ready = 0;
                if (!ReadDwordValue(profile.value, L"Ready", ready) || ready != 1) return S_FALSE;
                const std::wstring state = ReadString(profile.value, L"State");
                const std::wstring output = ReadString(profile.value, L"Output");
                const std::wstring oldHash = ReadString(profile.value, L"OutputHash");
                DWORD version = 0, stateWidth = 0, stateHeight = 0, colorRgb = 0;
                bool stateReady = false, stateReadyNull = false, enabled = false, enabledNull = false;
                std::wstring readyRaw, enabledRaw;
                if (state.empty() || !ReadJsonDword(state, L"Version", version) || version != 2
                    || !ReadJsonDword(state, L"Width", stateWidth) || stateWidth != static_cast<DWORD>(current.width)
                    || !ReadJsonDword(state, L"Height", stateHeight) || stateHeight != static_cast<DWORD>(current.height)
                    || !ReadJsonNullableBool(state, L"Ready", stateReady, stateReadyNull, readyRaw)
                    || stateReadyNull || !stateReady
                    || !JsonStringEquals(state, L"Profile", current.key)
                    || !JsonStringEquals(state, L"Output", output)
                    || !ReadJsonNullableBool(state, L"Enabled", enabled, enabledNull, enabledRaw)
                    || enabledNull || !enabled
                    || !ReadJsonDword(state, L"ColorRgb", colorRgb)) return S_FALSE;
                const bool usesTheme = colorRgb == ThemeColorSentinel;
                const bool usesAccent = colorRgb == AccentColorSentinel;
                if ((!usesTheme && !usesAccent)
                    || (usesTheme && !(changes & EnvironmentThemeChanged))
                    || (usesAccent && !(changes & EnvironmentAccentChanged))) return S_FALSE;
                const bool currentThemeIsDark = usesTheme && ReadCurrentThemeIsDark();
                const DWORD publishedColor = usesTheme
                    ? (currentThemeIsDark ? DarkThemeColorRgb : LightThemeColorRgb)
                    : ReadCurrentAccentRgb();
                const auto published = PublishedDirectory();
                const std::wstring expectedName = std::wstring(current.key) + L".png";
                const std::wstring outputName = output.size() > published.size() + 1
                    ? output.substr(published.size() + 1) : L"";
                if (published.empty() || !InsidePublishedDirectory(output)
                    || _wcsicmp(outputName.c_str(), expectedName.c_str()) != 0) return S_FALSE;
                bool oldThemeIsDark = false, oldThemeIsNull = false;
                std::wstring oldThemeRaw;
                DWORD oldAccentRgb = 0;
                bool oldAccentIsNull = false;
                std::wstring oldAccentRaw;
                if (usesTheme)
                {
                    if (!ReadJsonNullableBool(state, L"RenderedThemeIsDark", oldThemeIsDark,
                        oldThemeIsNull, oldThemeRaw)) return S_FALSE;
                    if (!oldThemeIsNull && oldThemeIsDark == currentThemeIsDark) return S_FALSE;
                }
                else
                {
                    if (!ReadJsonNullableDword(state, L"RenderedAccentRgb", oldAccentRgb,
                        oldAccentIsNull, oldAccentRaw)) return S_FALSE;
                    if (!oldAccentIsNull && (oldAccentRgb & 0x00FFFFFFu) == publishedColor) return S_FALSE;
                }
                if (!ValidHash(output, oldHash, current.width, current.height)) return S_FALSE;
                ComApartment apartment;
                if (!apartment.Usable()) return apartment.result;
                std::vector<BYTE> pixels;
                HRESULT imageResult = LoadCanvasPixels(output, current.width, current.height, pixels);
                if (FAILED(imageResult)) return imageResult;
                const bool oldColorKnown = usesTheme ? !oldThemeIsNull : !oldAccentIsNull;
                const DWORD oldColor = usesTheme
                    ? (oldThemeIsNull ? ((EstimateCanvasRgb(pixels) & 0x00FFFFFFu) > 0x00808080u
                        ? LightThemeColorRgb : DarkThemeColorRgb)
                        : oldThemeIsDark ? DarkThemeColorRgb : LightThemeColorRgb)
                    : (oldAccentIsNull ? EstimateCanvasRgb(pixels) : oldAccentRgb & 0x00FFFFFFu);
                if (oldColorKnown) ShiftCanvasRgb(pixels, oldColor, publishedColor);
                else SetCanvasRgb(pixels, publishedColor); // No stamp: never guess which palette to shift from.
                TemporaryFile staged{ MakeTemporarySiblingPath(output, L"stage") };
                TemporaryFile backup{ MakeTemporarySiblingPath(output, L"backup") };
                if (staged.path.empty() || backup.path.empty()) return HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS);
                imageResult = WriteCanvasPixels(staged.path, current.width, current.height, pixels);
                if (FAILED(imageResult)) return imageResult;
                std::wstring newHash;
                if (!ValidHash(staged.path, L"", current.width, current.height, &newHash))
                    return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
                const bool environmentStillMatches = usesTheme
                    ? ReadCurrentThemeIsDark() == currentThemeIsDark
                    : ReadCurrentAccentRgb() == publishedColor;
                if (!environmentStillMatches) return HRESULT_FROM_WIN32(ERROR_RETRY);
                Snapshot check{}; check.size = sizeof(check);
                if (FAILED(CaptureSnapshot(&check)) || wcscmp(current.key, check.key))
                    return HRESULT_FROM_WIN32(ERROR_RETRY);
                if (ReadString(profile.value, L"State") != state
                    || ReadString(profile.value, L"Output") != output
                    || ReadString(profile.value, L"OutputHash") != oldHash
                    || !ReadDwordValue(profile.value, L"Ready", ready) || ready != 1)
                    return HRESULT_FROM_WIN32(ERROR_RETRY);
                if (!CopyFileW(output.c_str(), backup.path.c_str(), TRUE)
                    || !ValidHash(backup.path, oldHash, current.width, current.height))
                    return HRESULT_FROM_WIN32(GetLastError() ? GetLastError() : ERROR_WRITE_FAULT);
                std::wstring updatedState = state;
                if (!ReplaceJsonString(updatedState, L"OutputHash", oldHash, newHash))
                    return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
                if (usesTheme)
                {
                    std::wstring expectedTheme = oldThemeRaw;
                    if (!ReplaceJsonValue(updatedState, L"RenderedThemeIsDark", expectedTheme,
                        currentThemeIsDark ? L"true" : L"false"))
                        return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
                }
                else
                {
                    if (!ReplaceJsonValue(updatedState, L"RenderedAccentRgb", oldAccentRaw,
                        std::to_wstring(publishedColor)))
                        return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
                }
                bool fileReplaced = false;
                try
                {
                    WriteDword(profile.value, L"Ready", 0);
                    WriteString(profile.value, L"OutputHash", newHash);
                    WriteString(profile.value, L"State", updatedState);
                    if (!MoveFileExW(staged.path.c_str(), output.c_str(),
                        MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
                        throw static_cast<DWORD>(GetLastError());
                    fileReplaced = true;
                    WriteDword(profile.value, L"Ready", 1);
                }
                catch (...)
                {
                    bool fileRestored = true;
                    if (fileReplaced)
                        fileRestored = MoveFileExW(backup.path.c_str(), output.c_str(),
                            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != FALSE;
                    bool registryRestored = false;
                    try
                    {
                        WriteString(profile.value, L"OutputHash", oldHash);
                        WriteString(profile.value, L"State", state);
                        WriteDword(profile.value, L"Ready", fileRestored ? 1u : 0u);
                        registryRestored = true;
                    }
                    catch (...)
                    {
                        const DWORD notReady = 0;
                        (void)RegSetValueExW(profile.value, L"Ready", 0, REG_DWORD,
                            reinterpret_cast<const BYTE*>(&notReady), sizeof(notReady));
                    }
                    if (!fileRestored)
                    {
                        DebugLog(DBG_WARNING, L"[GlassSettings][ReflectionProfiles] refresh rollback could not restore canvas; backup retained at %ls",
                            backup.path.c_str());
                        backup.path.clear();
                    }
                    if (!registryRestored || !fileRestored)
                        DebugLog(DBG_WARNING, L"[GlassSettings][ReflectionProfiles] refresh rollback incomplete fileRestored=%d registryRestored=%d",
                            fileRestored, registryRestored);
                    throw;
                }
                canvasUpdated = true;
                DebugLog(DBG_IMPORTANT,
                    L"[GlassSettings][ReflectionProfiles] refreshed dynamic canvas mode=%ls profile=%ls oldRgb=0x%06lX newRgb=0x%06lX output=%ls hash=%ls",
                    usesTheme ? L"theme" : L"accent", current.key, oldColor & 0x00FFFFFFu,
                    publishedColor & 0x00FFFFFFu, output.c_str(), newHash.c_str());
                return S_OK;
            }();
        }
        catch (DWORD error) { result = HRESULT_FROM_WIN32(error); }
        catch (...) { result = E_FAIL; }
        ReleaseMutex(mutex);
        CloseHandle(mutex);
        return result;
    }
    void RequestOpenGlassReflectionReload() noexcept
    {
        const bool signaled = GlassShared::GlassPlatformTask::SignalReloadRender(kReloadRenderFlagGlassCore);
        HWND window = FindWindowW(L"Dwm", nullptr);
        const BOOL posted = window ? PostMessageW(window, WM_THEMECHANGED, 0, 0) : FALSE;
        DebugLog(signaled && posted ? DBG_IMPORTANT : DBG_WARNING,
            L"[GlassSettings][ReflectionProfiles] dynamic canvas live reload: GlassCore signaled=%d Dwm=%p WM_THEMECHANGED posted=%d",
            signaled, window, posted);
    }
    HRESULT Synchronize()
    {
        Snapshot current{}; current.size = sizeof(current);
        HRESULT result = CaptureSnapshot(&current);
        if (FAILED(result)) return result;
        DebugLog(DBG_IMPORTANT, L"[GlassSettings][ReflectionProfiles] reconcile profile=%ls canvas=%ldx%ld monitors=%lu",
            current.key, current.width, current.height, current.count);
        if (lastKey == current.key) return S_FALSE;
        HANDLE mutex = CreateMutexW(nullptr, FALSE, MutexName);
        if (!mutex) return HRESULT_FROM_WIN32(GetLastError());
        DWORD wait = WaitForSingleObject(mutex, 0);
        if (wait != WAIT_OBJECT_0 && wait != WAIT_ABANDONED) { CloseHandle(mutex); return HRESULT_FROM_WIN32(ERROR_BUSY); }
        try
        {
            Key root, dwm;
            if (RegOpenKeyExW(HKEY_CURRENT_USER, RegistryRoot, 0, KEY_READ | KEY_WRITE | KEY_WOW64_64KEY, &root.value))
            {
                DebugLog(DBG_NORMAL, L"[GlassSettings][ReflectionProfiles] skip: no HKCU profile state (no legacy adoption)");
                lastKey = current.key;
                ReleaseMutex(mutex); CloseHandle(mutex); return S_FALSE;
            }
            if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\DWM", 0, KEY_READ | KEY_WRITE | KEY_WOW64_64KEY, &dwm.value)) throw static_cast<DWORD>(ERROR_NOT_FOUND);
            auto owned = ReadString(root.value, L"ManagedOutput");
            auto active = ReadString(dwm.value, L"CustomThemeReflection");
            DWORD managed = 0, bytes = sizeof(managed);
            RegGetValueW(root.value, nullptr, L"Managed", RRF_RT_REG_DWORD, nullptr, &managed, &bytes);
            // Same ABI decision table as GlassSettings: never a second rule set.
            const auto published = PublishedDirectory();
            const std::wstring expectedName = std::wstring(current.key) + L".png";
            std::wstring output;
            bool recipe = false;
            Key profile;
            auto subkey = std::wstring(L"Profiles\\") + current.key;
            if (!RegOpenKeyExW(root.value, subkey.c_str(), 0, KEY_READ, &profile.value))
            {
                DWORD ready = 0; bytes = sizeof(ready);
                RegGetValueW(profile.value, nullptr, L"Ready", RRF_RT_REG_DWORD, nullptr, &ready, &bytes);
                auto candidate = ReadString(profile.value, L"Output");
                auto name = candidate.size() > published.size() + 1 ? candidate.substr(published.size() + 1) : L"";
                if (ready && InsidePublishedDirectory(candidate)
                    && _wcsicmp(name.c_str(), expectedName.c_str()) == 0
                    && ValidHash(candidate, ReadString(profile.value, L"OutputHash"), current.width, current.height)) output = candidate;
                // A recipe that can be rendered again: source present and belonging to
                // this profile. Generation itself belongs to GS (SVG/PNG pipeline).
                auto source = ReadString(profile.value, L"Source");
                recipe = !source.empty() && GetFileAttributesW(source.c_str()) != INVALID_FILE_ATTRIBUTES
                    && SafeFile(source);
            }
            const bool matches = !output.empty() && _wcsicmp(active.c_str(), output.c_str()) == 0;
            const auto decision = Decide(active.empty(), InsidePublishedDirectory(active), matches,
                !output.empty(), recipe);
            if (decision.action == Action::None)
            {
                DebugLog(DBG_IMPORTANT, L"[GlassSettings][ReflectionProfiles] synchronised: Managed=%lu active=%ls owned=%ls ready=%d recipe=%d",
                    managed, active.c_str(), owned.c_str(), output.empty() ? 0 : 1, recipe ? 1 : 0);
                lastKey = current.key; result = S_FALSE;
            }
            else
            {
                DebugLog(DBG_IMPORTANT, L"[GlassSettings][ReflectionProfiles] reconcile action=%d active=%ls output=%ls recipe=%d",
                    static_cast<int>(decision.action), active.c_str(), output.c_str(), recipe ? 1 : 0);
                Snapshot check{}; check.size = sizeof(check);
                if (FAILED(CaptureSnapshot(&check)) || wcscmp(current.key, check.key)) throw static_cast<DWORD>(ERROR_RETRY);
                // Dynamic-color refresh of a verified ready PNG runs before this
                // reconcile. A missing/corrupt canvas still needs the full Settings
                // source renderer; never guess from unverified bytes here.
                if (decision.action == Action::Clear || decision.action == Action::Regenerate)
                {
                    auto error = RegDeleteValueW(dwm.value, L"CustomThemeReflection");
                    if (error && error != ERROR_FILE_NOT_FOUND) throw static_cast<DWORD>(error);
                    // Same end state as GS ClearStaleProfileCanvas: nothing is ours now.
                    WriteString(root.value, L"ManagedOutput", L"");
                    WriteDword(root.value, L"Managed", 0);
                    HWND window = FindWindowW(L"Dwm", nullptr);
                    const BOOL posted = window ? PostMessageW(window, WM_THEMECHANGED, 0, 0) : FALSE;
                    DebugLog(posted ? DBG_IMPORTANT : DBG_WARNING,
                        L"[GlassSettings][ReflectionProfiles] cleared action=%d; Dwm=%p WM_THEMECHANGED posted=%d",
                        static_cast<int>(decision.action), window, posted);
                }
                else
                {
                    // Adopt: the ready canvas of the current profile becomes applied.
                    if (_wcsicmp(active.c_str(), output.c_str()))
                    {
                        WriteString(dwm.value, L"CustomThemeReflection", output);
                        // Match GS reflection reload: address the Dwm window, never restart OG.
                        HWND window = FindWindowW(L"Dwm", nullptr);
                        const BOOL posted = window ? PostMessageW(window, WM_THEMECHANGED, 0, 0) : FALSE;
                        DebugLog(posted ? DBG_IMPORTANT : DBG_WARNING,
                            L"[GlassSettings][ReflectionProfiles] applied; Dwm=%p WM_THEMECHANGED posted=%d error=%lu",
                            window, posted, posted ? ERROR_SUCCESS : (window ? GetLastError() : ERROR_NOT_FOUND));
                    }
                    // Ownership after the value, as GS AdoptReadyProfile does: the next
                    // Read() resolves the profile the applied value now points at.
                    WriteString(root.value, L"ManagedOutput", output);
                    WriteDword(root.value, L"Managed", 1);
                }
                lastKey = current.key; result = S_OK;
            }
        }
        catch (DWORD error) { result = HRESULT_FROM_WIN32(error); }
        catch (...) { result = E_FAIL; }
        ReleaseMutex(mutex); CloseHandle(mutex);
        return result;
    }
}
extern "C" __declspec(dllexport) HRESULT WINAPI GlassSettings_CaptureReflectionProfileV1(Shared::ReflectionProfiles::Snapshot* snapshot) noexcept
{
    try { return CaptureSnapshot(snapshot); } catch (...) { return E_FAIL; }
}
extern "C" __declspec(dllexport) void WINAPI GlassSettings_SignalReflectionDisplayChangeV1() noexcept
{
    lastKey.clear();
    due = GetTickCount64() + 750;
}
extern "C" __declspec(dllexport) void WINAPI GlassSettings_SignalReflectionEnvironmentChangeV1(DWORD changes) noexcept
{
    constexpr DWORD knownChanges = Shared::ReflectionProfiles::EnvironmentThemeChanged
        | Shared::ReflectionProfiles::EnvironmentAccentChanged
        | Shared::ReflectionProfiles::EnvironmentStartupRefresh;
    changes &= knownChanges;
    if (!changes) return;
    pendingEnvironmentChanges |= changes;
    environmentDue = GetTickCount64() + 750;
}
extern "C" __declspec(dllexport) HRESULT WINAPI GlassSettings_TickReflectionProfilesV1() noexcept
{
    const ULONGLONG now = GetTickCount64();
    const bool reconcileDue = due && now >= due;
    const bool environmentIsDue = environmentDue && now >= environmentDue;
    if (!reconcileDue && !environmentIsDue) return S_FALSE;
    DWORD environmentChanges = 0;
    if (environmentIsDue)
    {
        environmentDue = 0;
        environmentChanges = pendingEnvironmentChanges;
        pendingEnvironmentChanges = 0;
    }
    if (reconcileDue || environmentIsDue) due = 0;
    if (environmentIsDue) lastKey.clear();
    HRESULT environmentResult = S_FALSE;
    bool canvasUpdated = false;
    if (environmentChanges)
    {
        environmentResult = RefreshDynamicCanvas(environmentChanges, canvasUpdated);
        if (FAILED(environmentResult))
        {
            DebugLog(DBG_WARNING, L"[GlassSettings][ReflectionProfiles] theme/accent refresh failed hr=0x%08lX; retry scheduled",
                environmentResult);
            pendingEnvironmentChanges |= environmentChanges;
            environmentDue = GetTickCount64() + 2000;
        }
    }
    HRESULT reconcileResult = S_FALSE;
    if (reconcileDue || environmentIsDue)
    {
        reconcileResult = Synchronize();
        if (FAILED(reconcileResult))
        {
            DebugLog(DBG_WARNING, L"[GlassSettings][ReflectionProfiles] reconcile failed hr=0x%08lX; retry scheduled", reconcileResult);
            due = GetTickCount64() + 2000;
        }
    }
    if (canvasUpdated) RequestOpenGlassReflectionReload();
    if (FAILED(environmentResult)) return environmentResult;
    if (FAILED(reconcileResult)) return reconcileResult;
    return canvasUpdated ? S_OK : reconcileResult;
}
