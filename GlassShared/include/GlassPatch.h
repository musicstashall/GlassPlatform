#pragma once
#include <windows.h>

#include <string>
#include <string_view>
#include <vector>

// ─────────────────────────────────────────────────────────────────────────────
//  GlassPatch — формат файлов патчей GlassUIStudio (*.glasspatch).
//
//  Патч — декларативные данные: область действия (все процессы или один
//  процесс), классификация нестандартных классов и поддерживаемые хуки
//  отрисовки (фон/текст) с вызывающим модулем. Исполняемого кода, адресов и
//  RVA в патче нет. Допустимые API и режимы задаёт каталог ниже; он является
//  единым контрактом студии и платформы.
// ─────────────────────────────────────────────────────────────────────────────
namespace GlassShared
{
    enum class GlassPatchScope
    {
        Process,
        All,
    };

    enum class GlassPatchClassMatch
    {
        Exact,
        Prefix,
    };

    enum class GlassPatchCallerMatch
    {
        Direct, // модуль по адресу возврата (немедленный вызывающий)
        Stack,  // модуль в стеке вызовов (фреймворк вызывает API за приложение)
    };

    enum class GlassPatchBackgroundMode
    {
        OpaqueBlack, // очистка чёрным без альфы (непрозрачная база)
        AlphaBrush,  // заливка кистью с альфой для цветных элементов
    };

    enum class GlassPatchHookRole
    {
        Background,
        Text,
    };

    // ── Каталог поддерживаемых хуков ─────────────────────────────────────────
    struct GlassPatchHookSpec
    {
        std::wstring api;          // каноническое «module!function»
        GlassPatchHookRole role;
        bool supportsOpaqueBlack;
        bool supportsAlphaBrush;
    };

    [[nodiscard]] const std::vector<GlassPatchHookSpec>& GlassPatchHookCatalog();
    [[nodiscard]] const GlassPatchHookSpec* FindGlassPatchHook(std::wstring_view api) noexcept;

    // ── Модель патча ─────────────────────────────────────────────────────────
    struct GlassPatchProcess
    {
        std::wstring exe;        // имя exe без пути; сравнение без учёта регистра
        std::wstring arch;       // x64 | x86 | any; пусто = any
        std::wstring product;    // ProductName из version resource (опционально)
        std::wstring versionMin; // Major.Minor.Patch.Build (опционально)
        std::wstring versionMax;
        std::wstring sha256;     // 64 hex (опционально, строгая привязка)
    };

    struct GlassPatchCaller
    {
        std::wstring module;     // basename модуля, без пути
        GlassPatchCallerMatch match = GlassPatchCallerMatch::Direct;
        int maxDepth = 8;        // 1..32, актуально только для Stack
    };

    struct GlassPatchHook
    {
        std::wstring api;        // module!function из каталога
        GlassPatchHookRole role = GlassPatchHookRole::Background;
        GlassPatchBackgroundMode mode = GlassPatchBackgroundMode::OpaqueBlack;
        GlassPatchCaller caller;
    };

    struct GlassPatchMatch
    {
        std::wstring cls;        // имя класса (сырое или нормализованное WinForms)
        GlassPatchClassMatch classMatch = GlassPatchClassMatch::Exact;
        std::wstring parentClass; // пусто = без условия
        bool hasPopup = false;
        bool popup = false;
        bool hasStyleMask = false;
        UINT styleMask = 0;
    };

    struct GlassPatchClassification
    {
        std::wstring role; // WindowRole
        std::wstring kind; // ControlKind
    };

    struct GlassPatchRule
    {
        GlassPatchMatch match;
        GlassPatchClassification classify;
        std::vector<GlassPatchHook> hooks;
        std::wstring origin = L"manual"; // auto | manual
        bool verified = false;
    };

    struct GlassPatchDocument
    {
        int schema = 1;
        std::wstring id;          // стабильный id: [A-Za-z0-9][A-Za-z0-9._-]{0,79}
        std::wstring name;
        std::wstring description;
        GlassPatchScope scope = GlassPatchScope::Process;
        GlassPatchProcess process; // значимо только для scope == Process
        std::vector<GlassPatchRule> rules;
        std::wstring notes;
    };

    // ── Каталоги значений ────────────────────────────────────────────────────
    [[nodiscard]] const std::vector<std::wstring>& GlassPatchKindNames();
    [[nodiscard]] const std::vector<std::wstring>& GlassPatchRoleNames();
    [[nodiscard]] bool IsValidGlassPatchKind(std::wstring_view name);
    [[nodiscard]] bool IsValidGlassPatchRole(std::wstring_view name);

    [[nodiscard]] bool IsValidGlassPatchBackgroundMode(std::wstring_view name);
    [[nodiscard]] bool IsValidGlassPatchCallerMatch(std::wstring_view name);
    [[nodiscard]] const wchar_t* GlassPatchBackgroundModeName(GlassPatchBackgroundMode mode) noexcept;
    [[nodiscard]] const wchar_t* GlassPatchCallerMatchName(GlassPatchCallerMatch match) noexcept;
    [[nodiscard]] const wchar_t* GlassPatchScopeName(GlassPatchScope scope) noexcept;
    [[nodiscard]] const wchar_t* GlassPatchClassMatchName(GlassPatchClassMatch match) noexcept;

    // Разбор styleMask: «WS_CHILD», «0x40000000», «1073741824».
    [[nodiscard]] bool ParseGlassPatchStyleMask(std::wstring_view text, UINT& outMask);

    // Пресет хуков для автоматического режима: тип контрола → стандартный
    // набор фоновых и текстовых хуков. Пустой результат — для типа нет
    // автоматического пресета (нужен ручной режим).
    [[nodiscard]] std::vector<GlassPatchHook> DefaultGlassPatchHooks(
        std::wstring_view kind, const std::wstring& callerModule);

    // ── Каталоги на диске ────────────────────────────────────────────────────
    // %LOCALAPPDATA%\GlassPlatform\Patches\Enabled — снимки, читаемые платформой.
    [[nodiscard]] std::wstring GlassPatchEnabledDirectory();
    // %LOCALAPPDATA%\GlassPlatform\Patches\Local — собственные/импортированные файлы.
    [[nodiscard]] std::wstring GlassPatchLocalDirectory();
    // %LOCALAPPDATA%\GlassPlatform\Cache\Resources\Patches — кэш GitHub-каталога.
    [[nodiscard]] std::wstring GlassPatchCacheDirectory();
    // Синоним Enabled (совместимость с ранним именем).
    [[nodiscard]] std::wstring GlassPatchDirectory();

    // ── Проверка, JSON, файлы ────────────────────────────────────────────────
    bool ValidateGlassPatchDocument(const GlassPatchDocument& doc, std::wstring* error);

    // Ошибка разбора → false + текст в error (может быть nullptr).
    bool ParseGlassPatchJson(std::string_view utf8, GlassPatchDocument& out, std::wstring* error);
    [[nodiscard]] std::string SerializeGlassPatchJson(const GlassPatchDocument& doc);

    bool LoadGlassPatchFile(const wchar_t* path, GlassPatchDocument& out, std::wstring* error);
    bool SaveGlassPatchFile(const wchar_t* path, const GlassPatchDocument& doc, std::wstring* error);

    // Совпадает ли процесс (имя exe + архитектура) с областью патча.
    // Версия/продукт/хеш проверяются платформой отдельно (доступ к файлу).
    [[nodiscard]] bool GlassPatchMatchesProcessIdentity(
        const GlassPatchDocument& doc, const std::wstring& exeBase, const std::wstring& arch);
}
