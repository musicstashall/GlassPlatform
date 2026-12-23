#pragma once
#include <windows.h>

#include <GlassPatchApiCatalog.h>

#include <string>
#include <string_view>
#include <vector>

// GlassPatch — декларативный формат *.glasspatch (glasspatch/2).
// Патч содержит область действия (процесс или все процессы), классификацию
// оконных классов и хуки отрисовки, сгруппированные по сессиям отрисовки
// (зеркало PaintDispatcher: paint / postpaint / getdc / compatdc).
// Исполняемого кода, адресов и RVA в файле нет: допустимые API, режимы и
// условия задаёт каталог GlassPatchHookCatalog() (GlassPatchApiCatalog.h).
// Разрядность в патче отсутствует: проверка процесса — только по имени
// исполняемого файла. Совпадение класса окна — только точное, по
// нормализованному имени.
namespace GlassShared
{
    enum class GlassPatchScope { Process, All };
    // В схеме v2 только direct; stack вернётся, когда тела начнут
    // проверять глубину стека вызывателя.
    enum class GlassPatchCallerMatch { Direct };
    // Режимы заливки фона (только для API вида Fill): чёрный без альфы и
    // непрозрачная кисть (альфа 255). Полупрозрачность — только встроенным
    // путям стандартных классов темы, в патче не воспроизводится.
    enum class GlassPatchFillMode { Black, OpaqueBrush };
    // Заливка фона перед текстом (BWM): BLACKNESS по clip-ректу либо
    // кисть COLOR_HIGHLIGHT при OPAQUE-режиме DC.
    enum class GlassPatchOpaqueFill { None, Blackness, Highlight };

    // Условия перехвата одного хука: флаги вызываемого API
    // (формат/options/пропуски), тема (part/state), заливка и сдвиг clip.
    // Числовые флаги — биты Win32-констант этого API (DT_*, ETO_*).
    // Каталог ограничивает допустимые поля для каждого API.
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

    struct GlassPatchProcess
    {
        std::wstring exe;       // только имя файла, без пути
    };

    struct GlassPatchCaller
    {
        std::wstring module;     // basename only, never a path
        GlassPatchCallerMatch match = GlassPatchCallerMatch::Direct;
    };

    struct GlassPatchHook
    {
        std::wstring api;
        GlassPatchSessionKind session = GlassPatchSessionKind::Paint;
        GlassPatchFillMode mode = GlassPatchFillMode::Black; // Fill only
        GlassPatchCaller caller;
        GlassPatchHookConditions conditions;
    };

    struct GlassPatchMatch
    {
        std::wstring cls;        // только точное совпадение по нормализованному имени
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
        std::vector<GlassPatchHook> hooks; // хуки всех сессий, в порядке документа
        std::wstring origin = L"manual"; // auto | manual
        bool verified = false;
    };

    struct GlassPatchDocument
    {
        int schema = 2;
        std::wstring id;
        std::wstring name;
        std::wstring description;
        GlassPatchScope scope = GlassPatchScope::Process;
        GlassPatchProcess process;
        std::vector<GlassPatchRule> rules;
        std::wstring notes;
    };

    // Справочники значений, совпадающие с WindowRole/ControlKind платформы.
    // Роли: Root, Popup, Control, Special, Other. Вид Custom — для роли
    // Other (окна без встроенного хоста, только по патчу).
    [[nodiscard]] const std::vector<std::wstring>& GlassPatchRoleNames();
    [[nodiscard]] const std::vector<std::wstring>& GlassPatchKindNames();
    [[nodiscard]] bool IsValidGlassPatchRole(std::wstring_view name);
    [[nodiscard]] bool IsValidGlassPatchKind(std::wstring_view name);

    [[nodiscard]] const wchar_t* GlassPatchFillModeName(GlassPatchFillMode mode) noexcept;
    [[nodiscard]] const wchar_t* GlassPatchCallerMatchName(GlassPatchCallerMatch match) noexcept;
    [[nodiscard]] const wchar_t* GlassPatchScopeName(GlassPatchScope scope) noexcept;
    [[nodiscard]] bool IsValidGlassPatchFillMode(std::wstring_view name);
    [[nodiscard]] bool IsValidGlassPatchCallerMatch(std::wstring_view name);
    [[nodiscard]] bool ParseGlassPatchStyleMask(std::wstring_view text, UINT& outMask);

    // Каталоги на диске (без подпапок разрядности).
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

    // Проверка процесса — только по имени файла исполняемого модуля.
    [[nodiscard]] bool GlassPatchMatchesProcessIdentity(
        const GlassPatchDocument& doc, const std::wstring& exeBase);
}
