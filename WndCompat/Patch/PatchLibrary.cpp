// PatchLibrary: индекс пользовательских правил классификации (.glasspatch).
// Load() — fail-open и синхронный: читает ≤64 файлов × ≤64 КБ (≤4 МБ суммарно),
// валидирует схему (PatchSchema) и защитные классы, строит per-процессный индекс
// с префильтром exe. TryClassify — первый матч без аллокаций на hot-path.
#include "WndPch.h"

#include "Patch/PatchLibrary.h"

#include <wil.h>  // после PCH: RAII-хендлы файловой I/O (код-стандарт)

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

#include <ExplorerCompatHostPolicy.h>
#include <GlassPatchPaths.h>
#include <RootBackdropPolicy.h>

#include "Patch/PatchSchema.h"
#include "Tracker/WindowClassUtils.h"

// Имена ControlKind, допустимые в .glasspatch-правилах. Держать в ТОЧНОМ
// соответствии с enum class ControlKind (Tracker/WindowClassifier.h) —
// сверку выполняет contributing/tests/test_glasspatch_contract.py.
#define WNDCOMPAT_PATCH_KINDS(X) \
    X(Unknown) \
    X(Button) \
    X(Static) \
    X(Edit) \
    X(RichEdit20W) \
    X(RichEdit50W) \
    X(ListBox) \
    X(ComboBox) \
    X(ComboBoxEx32) \
    X(ListView) \
    X(TreeView) \
    X(TabControl) \
    X(ProgressBar) \
    X(StatusBar) \
    X(TrackBar) \
    X(UpDown) \
    X(Header) \
    X(Animate) \
    X(ScrollBar) \
    X(DateTimePicker) \
    X(MonthCal) \
    X(ReBar) \
    X(CoolBar) \
    X(ToolBar) \
    X(DirectUI) \
    X(NetUI) \
    X(NetUiToolWindow) \
    X(AMCCustomTab) \
    X(DelphiContainer) \
    X(GenericContainer) \
    X(WinForms_Button) \
    X(WinForms_Static) \
    X(WinForms_Edit) \
    X(WinForms_RichEdit20W) \
    X(WinForms_RichEdit50W) \
    X(WinForms_ListBox) \
    X(WinForms_ListView) \
    X(WinForms_TabControl) \
    X(WinForms_DateTimePicker) \
    X(WinForms_ComboBox) \
    X(WinForms_Window) \
    X(Atl_Edit) \
    X(Atl_ToolBar) \
    X(Atl_ListBox) \
    X(Wtl_SearchBand) \
    X(WinUiDesktopBridge) \
    X(WinUiContentBridge) \
    X(WinUiPopupBridge) \
    X(ListviewPopup) \
    X(ViewControl) \
    X(ComboLBox) \
    X(InternetExplorer_Server) \
    X(ShellTray) \
    X(ShellNotificationCore) \
    X(ShellStartMenuCore) \
    X(NativeTopLevelRoot) \
    X(FileExplorerShellRoot) \
    X(FileExplorerIslandContainer)

namespace WndCompat::PatchLibrary
{
namespace
{
    // ----------------------------- вспомогательное -----------------------------

    [[nodiscard]] char AsciiLower(char c) noexcept
    {
        return (c >= 'A' && c <= 'Z') ? static_cast<char>(c - 'A' + 'a') : c;
    }

    // ASCII-инсуффиксация: не-ASCII байты/символы не трогаем (см. README).
    [[nodiscard]] std::wstring AsciiLowerW(std::wstring s) noexcept
    {
        for (wchar_t& c : s)
        {
            if (c >= L'A' && c <= L'Z')
                c = static_cast<wchar_t>(c - L'A' + L'a');
        }
        return s;
    }

    [[nodiscard]] std::wstring Utf8ToWide(const std::string& s)
    {
        if (s.empty())
            return {};
        const int needed = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s.data(),
                                               static_cast<int>(s.size()), nullptr, 0);
        if (needed <= 0)
            return {};
        std::wstring out(static_cast<std::size_t>(needed), L'\0');
        MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s.data(),
                            static_cast<int>(s.size()), out.data(), needed);
        return out;
    }

    // Имя образа текущего процесса (basename, без пути): фильтр exe-правил.
    [[nodiscard]] std::wstring CurrentExeBase()
    {
        wchar_t path[MAX_PATH]{};
        const DWORD n = GetModuleFileNameW(nullptr, path, MAX_PATH);
        if (n == 0 || n >= MAX_PATH)
            return {};
        std::wstring p(path, n);
        const std::size_t slash = p.find_last_of(L"\\/");
        if (slash != std::wstring::npos)
            p.erase(0, slash + 1);
        return p;
    }

    // Защитные классы на стороне загрузки (дополняет runtime-гарды в Classify):
    // жёсткий список + host-мосты + tray/меню/базовые классы.
    // IsTrayWindow — private у WindowClassifier, поэтому tray здесь литералами.
    [[nodiscard]] bool IsProtectedClass(const std::wstring& cls) noexcept
    {
        if (Shared::RootBackdropPolicy::IsNormalizedClassBackdropExempt(cls))
            return true;
        if (Shared::ExplorerCompatHostPolicy::IsHostWindowClass(cls))
            return true;
        static constexpr const wchar_t* kProtectedLiterals[] = {
            L"Shell_TrayWnd",
            L"Shell_SecondaryTrayWnd",
            L"#32768",
            L"DropDown",
            L"TApplication",
            L"TPUtilWindow",
        };
        for (const wchar_t* lit : kProtectedLiterals)
        {
            if (lstrcmpiW(cls.c_str(), lit) == 0)
                return true;
        }
        return false;
    }

    [[nodiscard]] WindowRole ToRole(PatchSchema::Role role) noexcept
    {
        switch (role)
        {
        case PatchSchema::Role::Root: return WindowRole::Root;
        case PatchSchema::Role::Popup: return WindowRole::Popup;
        case PatchSchema::Role::Control:
        default: return WindowRole::Control;
        }
    }

    // Имя ControlKind → enum; found=false, если имени нет в X-макросе.
    [[nodiscard]] ControlKind KindFromName(std::string_view name, bool& found) noexcept
    {
        struct Entry
        {
            const char* name;
            ControlKind kind;
        };
        static constexpr Entry kTable[] = {
#define X(n) { #n, ControlKind::n },
            WNDCOMPAT_PATCH_KINDS(X)
#undef X
        };
        for (const Entry& e : kTable)
        {
            if (name == e.name)
            {
                found = true;
                return e.kind;
            }
        }
        found = false;
        return ControlKind::Unknown;
    }

    // ------------------------------ индекс/состояние ------------------------------

    struct IndexedRule
    {
        WindowRole role{ WindowRole::Control };
        ControlKind kind{ ControlKind::Unknown };
        std::wstring clsLower;     // ASCII-lower нормализованного класса
        std::wstring parentLower;  // пусто = без проверки предка
        std::uint32_t styleMask{ 0 };
        std::uint32_t styleClearMask{ 0 };
        bool hasControlId{ false };
        int controlId{ 0 };
    };

    struct Index
    {
        // Ключ — ASCII-lower класса; вектор сохраняет порядок first-match
        // (сначала файлы по имени, затем индекс правила внутри файла).
        std::unordered_map<std::wstring, std::vector<IndexedRule>> byClass;
        std::size_t totalRules{ 0 };
    };

    std::mutex g_mutex;
    std::shared_ptr<const Index> g_index;      // под мьютексом: shared_ptr-свап
    std::atomic<bool> g_hasRules{ false };     // zero-cost miss до всех проверок

    [[nodiscard]] std::shared_ptr<const Index> CurrentIndex()
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        return g_index;
    }

    void InstallIndex(std::shared_ptr<const Index> index) noexcept
    {
        const bool any = index && index->totalRules > 0;
        {
            std::lock_guard<std::mutex> lock(g_mutex);
            g_index = std::move(index);
        }
        g_hasRules.store(any, std::memory_order_release);
    }

    // Чтение одного файла (≤64 КБ) в строку; ошибка → пусто.
    [[nodiscard]] std::string ReadPatchFile(const std::wstring& path)
    {
        wil::unique_handle file(CreateFileW(path.c_str(), GENERIC_READ,
                                            FILE_SHARE_READ | FILE_SHARE_WRITE |
                                                FILE_SHARE_DELETE,
                                            nullptr, OPEN_EXISTING,
                                            FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN,
                                            nullptr));
        if (!file)
            return {};
        LARGE_INTEGER size{};
        if (!GetFileSizeEx(file.get(), &size) || size.QuadPart < 0 ||
            static_cast<unsigned long long>(size.QuadPart) > kGlassPatchMaxFileBytes)
            return {};
        std::string buf(static_cast<std::size_t>(size.QuadPart), '\0');
        if (buf.empty())
            return {};
        DWORD read = 0;
        if (!ReadFile(file.get(), buf.data(), static_cast<DWORD>(buf.size()), &read, nullptr) ||
            read != buf.size())
            return {};
        buf.resize(read);
        return buf;
    }
}

    // --------------------------------- Load -----------------------------------

    void Load() noexcept
    {
        const ULONGLONG t0 = GetTickCount64();
        unsigned filesSeen = 0;
        unsigned filesLoaded = 0;
        unsigned filesSkipped = 0;
        std::size_t totalRules = 0;

        try
        {
            auto fresh = std::make_shared<Index>();
            wchar_t localAppData[MAX_PATH]{};
            const DWORD envLen =
                GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH);
            if (envLen != 0 && envLen < MAX_PATH)
            {
                std::wstring dir(localAppData, envLen);
                dir += L'\\';
                dir += kGlassPatchDirSuffix;  // "GlassPlatform\Patches"
                const std::wstring pattern = dir + L'\\' + kGlassPatchSearchPattern;

                // 1. Имена файлов, порядок ordinal по имени (first-match: файлы по имени).
                std::vector<std::wstring> names;
                WIN32_FIND_DATAW fd{};
                const HANDLE hFind = FindFirstFileW(pattern.c_str(), &fd);
                if (hFind != INVALID_HANDLE_VALUE)
                {
                    do
                    {
                        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                            continue;
                        names.emplace_back(fd.cFileName);
                    } while (FindNextFileW(hFind, &fd));
                    FindClose(hFind);
                }
                std::sort(names.begin(), names.end());

                if (names.size() > kGlassPatchMaxFiles)
                {
                    DebugLog(L"[WndCompat][WARNING][Patch] Load: файлов %u > лимита %u — "
                             L"остальные не читаются",
                             static_cast<unsigned>(names.size()),
                             static_cast<unsigned>(kGlassPatchMaxFiles));
                    names.resize(kGlassPatchMaxFiles);
                }

                const std::wstring exeLower = AsciiLowerW(CurrentExeBase());
                unsigned long long totalBytes = 0;

                // 2. Разбор и валидация каждого файла.
                for (const std::wstring& fileName : names)
                {
                    ++filesSeen;
                    const std::wstring path = dir + L'\\' + fileName;
                    const std::string text = ReadPatchFile(path);
                    if (text.empty())
                    {
                        // Пустой валидный файл ≠ ошибка чтения: пустой — редкость,
                        // но и пустой валидный парсится ниже. Пустая строка = ошибка
                        // чтения/лимита → считаем пропуском.
                        ++filesSkipped;
                        DebugLog(L"[WndCompat][WARNING][Patch] %ls: не прочитан (I/O или "
                                 L">64 КБ)",
                                 fileName.c_str());
                        continue;
                    }
                    totalBytes += text.size();
                    if (totalBytes > kGlassPatchMaxTotalBytes)
                    {
                        DebugLog(L"[WndCompat][WARNING][Patch] Load: лимит %llu байт "
                                 L"исчерпан — чтение остановлено",
                                 kGlassPatchMaxTotalBytes);
                        ++filesSkipped;
                        continue;
                    }

                    const PatchSchema::ParseResult parsed =
                        PatchSchema::Parse(std::string_view(text));
                    if (!parsed.ok)
                    {
                        ++filesSkipped;
                        DebugLog(L"[WndCompat][WARNING][Patch] %ls: ошибка схемы (%hs)",
                                 fileName.c_str(), parsed.error.c_str());
                        continue;
                    }

                    // Префильтр exe: чужой процесс — это норма, без warning.
                    if (AsciiLowerW(Utf8ToWide(parsed.file.exe)) != exeLower)
                        continue;

                    // Валидация правил: kind → enum, защитные классы. Ошибка → весь файл.
                    std::vector<IndexedRule> rules;
                    rules.reserve(parsed.file.rules.size());
                    std::string reject;
                    for (const PatchSchema::Rule& rule : parsed.file.rules)
                    {
                        bool kindFound = false;
                        const ControlKind kind = KindFromName(rule.kind, kindFound);
                        if (!kindFound)
                        {
                            reject = "неизвестный kind: " + rule.kind;
                            break;
                        }
                        const std::wstring cls = Utf8ToWide(rule.cls);
                        if (cls.empty())
                        {
                            reject = "класс не в UTF-8";
                            break;
                        }
                        if (IsProtectedClass(cls))
                        {
                            reject = "защищённый класс: " + rule.cls;
                            break;
                        }
                        IndexedRule ir;
                        ir.role = ToRole(rule.role);
                        ir.kind = kind;
                        ir.clsLower = AsciiLowerW(cls);
                        if (!rule.parentClass.empty())
                            ir.parentLower = AsciiLowerW(Utf8ToWide(rule.parentClass));
                        ir.styleMask = rule.styleMask;
                        ir.styleClearMask = rule.styleClearMask;
                        ir.hasControlId = rule.hasControlId;
                        ir.controlId = rule.controlId;
                        rules.push_back(std::move(ir));
                    }
                    if (!reject.empty())
                    {
                        ++filesSkipped;
                        DebugLog(L"[WndCompat][WARNING][Patch] %ls: %hs — файл пропущен",
                                 fileName.c_str(), reject.c_str());
                        continue;
                    }

                    for (IndexedRule& ir : rules)
                    {
                        fresh->byClass[ir.clsLower].push_back(std::move(ir));
                        ++fresh->totalRules;
                    }
                    ++filesLoaded;
                }
            }
            else
            {
                DebugLog(L"[WndCompat][Patch] Load: LOCALAPPDATA не задан — индекс пуст");
            }

            totalRules = fresh->totalRules;
            InstallIndex(std::move(fresh));
        }
        catch (...)
        {
            // fail-open: при исключении (bad_alloc и т.п.) — пустой индекс.
            DebugLog(L"[WndCompat][ERROR][Patch] Load: исключение — патчи отключены");
            g_hasRules.store(false, std::memory_order_release);
            try
            {
                InstallIndex(std::make_shared<Index>());
            }
            catch (...)
            {
            }
            return;
        }

        DebugLog(L"[WndCompat][Patch] Load: файлов=%u (загружено=%u, пропущено=%u), "
                 L"правил=%zu, %llu мс",
                 filesSeen, filesLoaded, filesSkipped, totalRules,
                 GetTickCount64() - t0);
    }

    // ------------------------------- API --------------------------------------

    bool HasRules() noexcept
    {
        return g_hasRules.load(std::memory_order_acquire);
    }

    std::optional<ClassifyResult> TryClassify(HWND hwnd, const std::wstring& cls)
    {
        // Zero-cost miss: один atomic до мьютекса/поиска/проверок стилей.
        if (!g_hasRules.load(std::memory_order_acquire))
            return std::nullopt;

        const std::shared_ptr<const Index> index = CurrentIndex();
        if (!index || index->byClass.empty())
            return std::nullopt;

        const auto it = index->byClass.find(AsciiLowerW(cls));
        if (it == index->byClass.end())
            return std::nullopt;

        const auto style = static_cast<std::uint32_t>(GetWindowLongPtrW(hwnd, GWL_STYLE));
        for (const IndexedRule& r : it->second)
        {
            // Role-семантика (см. README): control → WS_CHILD,
            // root → GA_ROOT==hwnd, popup → WS_POPUP (sanity).
            if (r.role == WindowRole::Control && (style & WS_CHILD) == 0)
                continue;
            if (r.role == WindowRole::Root && GetAncestor(hwnd, GA_ROOT) != hwnd)
                continue;
            if (r.role == WindowRole::Popup && (style & WS_POPUP) == 0)
                continue;

            if (r.styleMask != 0 && (style & r.styleMask) != r.styleMask)
                continue;
            if (r.styleClearMask != 0 && (style & r.styleClearMask) != 0)
                continue;
            if (r.hasControlId && GetDlgCtrlID(hwnd) != r.controlId)
                continue;
            if (!r.parentLower.empty())
            {
                // GA_PARENT (не GetParent): тот же смысл, но без ловушки owner-окон.
                const HWND parent = GetAncestor(hwnd, GA_PARENT);
                if (!parent)
                    continue;
                if (AsciiLowerW(NormalizeWindowClass(parent)) != r.parentLower)
                    continue;
            }
            return ClassifyResult{ r.role, r.kind };
        }
        return std::nullopt;
    }
}
