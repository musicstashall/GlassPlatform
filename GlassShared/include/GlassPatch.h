#pragma once
#include <windows.h>

#include <string>
#include <string_view>
#include <vector>

// GlassPatch — декларативный формат *.glasspatch (glasspatch/1).
// Патч содержит область действия (процесс или все процессы), классификацию
// оконных классов и список поддерживаемых хуков отрисовки с вызывающим
// модулем. Исполняемого кода, адресов и RVA в файле нет: допустимые API и
// режимы задаёт каталог GlassPatchHookCatalog().
namespace GlassShared
{
    enum class GlassPatchScope { Process, All };
    enum class GlassPatchClassMatch { Exact, Prefix };
    enum class GlassPatchCallerMatch { Direct, Stack };
    enum class GlassPatchBackgroundMode { OpaqueBlack, AlphaBrush };
    // Заливка фона перед alpha-текстом (BWM): BLACKNESS по clip-ректу либо
    // кисть COLOR_HIGHLIGHT при OPAQUE-режиме DC.
    enum class GlassPatchOpaqueFill { None, Blackness, Highlight };
    enum class GlassPatchHookRole { Background, Text };

    struct GlassPatchHookSpec
    {
        std::wstring api;
        GlassPatchHookRole role = GlassPatchHookRole::Background;
        bool supportsOpaqueBlack = false;
        bool supportsAlphaBrush = false;
        bool supportsAlphaText = false;
    };

    // Условия перехвата одного хука (схема+1, аддитивно): флаги вызываемого
    // API (формат/options/пропуски), тема (part/state), заливка и сдвиг clip.
    // Числовые флаги — биты Win32-констант этого API (DT_*, ETO_*).
    struct GlassPatchHookConditions
    {
        UINT requireFlag = 0;   // все биты обязаны присутствовать (0 — без требования)
        UINT forbidFlag = 0;    // ни одного бита не должно быть (пропуск вызова)
        int themePart = -1;     // -1 — любой
        int themeState = -1;    // -1 — любой
        GlassPatchOpaqueFill opaqueFill = GlassPatchOpaqueFill::None;
        int clipDx = 0;
        int clipDy = 0;
        bool glyphIndexUseWindowText = false; // ExtTextOut ETO_GLYPH_INDEX: текст окна
    };

    [[nodiscard]] const std::vector<GlassPatchHookSpec>& GlassPatchHookCatalog();

    struct GlassPatchProcess
    {
        std::wstring exe;
        std::wstring arch;       // x64 | x86 | any
        std::wstring product;
        std::wstring versionMin; // 1..4 numeric components
        std::wstring versionMax;
        std::wstring sha256;     // optional 64 hex
    };

    struct GlassPatchCaller
    {
        std::wstring module;     // basename only, never a path
        GlassPatchCallerMatch match = GlassPatchCallerMatch::Direct;
        int maxDepth = 8;        // 1..32 for Stack
    };

    struct GlassPatchHook
    {
        std::wstring api;
        GlassPatchHookRole role = GlassPatchHookRole::Background;
        GlassPatchBackgroundMode mode = GlassPatchBackgroundMode::OpaqueBlack;
        GlassPatchCaller caller;
        bool alphaText = false; // текстовый хук: режим alphaText (BWM-семантика)
        GlassPatchHookConditions conditions;
    };

    struct GlassPatchMatch
    {
        std::wstring cls;
        GlassPatchClassMatch classMatch = GlassPatchClassMatch::Exact;
        std::wstring parentClass;
        bool hasPopup = false;
        bool popup = false;
        bool hasStyleMask = false;
        UINT styleMask = 0;
    };

    struct GlassPatchClassification
    {
        std::wstring role;
        std::wstring kind;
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
        // Архитектура платформы, для которой предназначен патч: "x64" | "x86".
        // Патчи x64 и x86 хранятся и загружаются раздельно.
        std::wstring arch;
        std::wstring id;
        std::wstring name;
        std::wstring description;
        GlassPatchScope scope = GlassPatchScope::Process;
        GlassPatchProcess process;
        std::vector<GlassPatchRule> rules;
        std::wstring notes;
    };

    // Справочники значений, совпадающие с WindowRole/ControlKind платформы.
    [[nodiscard]] const std::vector<std::wstring>& GlassPatchRoleNames();
    [[nodiscard]] const std::vector<std::wstring>& GlassPatchKindNames();
    [[nodiscard]] bool IsValidGlassPatchRole(std::wstring_view name);
    [[nodiscard]] bool IsValidGlassPatchKind(std::wstring_view name);

    [[nodiscard]] const wchar_t* GlassPatchBackgroundModeName(GlassPatchBackgroundMode mode) noexcept;
    [[nodiscard]] const wchar_t* GlassPatchCallerMatchName(GlassPatchCallerMatch match) noexcept;
    [[nodiscard]] const wchar_t* GlassPatchScopeName(GlassPatchScope scope) noexcept;
    [[nodiscard]] const wchar_t* GlassPatchClassMatchName(GlassPatchClassMatch match) noexcept;
    [[nodiscard]] bool IsValidGlassPatchBackgroundMode(std::wstring_view name);
    [[nodiscard]] bool IsValidGlassPatchCallerMatch(std::wstring_view name);
    [[nodiscard]] bool ParseGlassPatchStyleMask(std::wstring_view text, UINT& outMask);

    // Стандартный набор хуков для авто-режима; пусто — пресета для типа нет.
    [[nodiscard]] std::vector<GlassPatchHook> DefaultGlassPatchHooks(
        std::wstring_view kind, const std::wstring& callerModule);

    // Каталоги на диске.
    [[nodiscard]] std::wstring GlassPatchEnabledDirectory(); // читает платформа
    [[nodiscard]] std::wstring GlassPatchLocalDirectory();   // исходники пользователя
    [[nodiscard]] std::wstring GlassPatchCacheDirectory();   // кэш GitHub-каталога

    [[nodiscard]] bool ValidateGlassPatchDocument(
        const GlassPatchDocument& doc, std::wstring* error = nullptr);
    [[nodiscard]] bool ParseGlassPatchJson(
        std::string_view utf8, GlassPatchDocument& out, std::wstring* error = nullptr);
    [[nodiscard]] std::string SerializeGlassPatchJson(const GlassPatchDocument& doc);
    [[nodiscard]] bool LoadGlassPatchFile(
        const wchar_t* path, GlassPatchDocument& out, std::wstring* error = nullptr);
    [[nodiscard]] bool SaveGlassPatchFile(
        const wchar_t* path, const GlassPatchDocument& doc, std::wstring* error = nullptr);

    [[nodiscard]] bool GlassPatchMatchesProcessIdentity(
        const GlassPatchDocument& doc, const std::wstring& exeBase, const std::wstring& arch);
}
