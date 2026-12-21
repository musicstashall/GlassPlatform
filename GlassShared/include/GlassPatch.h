#pragma once
#include <windows.h>

#include <string>
#include <string_view>
#include <vector>

// ─────────────────────────────────────────────────────────────────────────────
//  GlassPatch — формат файлов патчей GlassUIStudio (*.glasspatch).
//
//  Декларативные данные для оверлея классификатора платформы: классификация
//  нестандартных классов окон и записи о путях отрисовки. Исполняемого кода
//  в патче нет; валидация значений выполняется по каталогам ниже.
//
//  Единый источник имён ControlKind/WindowRole для валидации: Studio пишет,
//  WndCompat читает. При добавлении нового ControlKind в WindowClassifier.h
//  добавить имя и сюда, и в маппинг PatchOverlay (WndCompat).
// ─────────────────────────────────────────────────────────────────────────────
namespace GlassShared
{
    // ── Условие совпадения (все присутствующие поля обязаны совпасть) ────────
    struct GlassPatchMatch
    {
        // Имя класса непосредственного предка; пусто = без условия.
        // Сравнение без учёта регистра (GetClassName родителя).
        std::wstring parentClass;

        // (GetWindowLongPtr(GWL_STYLE) & styleMask) == styleMask; иначе условие выключено.
        bool hasStyleMask = false;
        UINT styleMask = 0;
    };

    struct GlassPatchClassification
    {
        std::wstring cls;   // Имя класса окна; сравнение без учёта регистра
                            // (для WinForms допускается и сырое, и нормализованное «.Button»).
        std::wstring role;  // WindowRole: Root|Popup|Control|Tray|Special|Ignored
        std::wstring kind;  // ControlKind, см. GlassPatchKindNames()
        GlassPatchMatch match;
    };

    struct GlassPatchDrawPath
    {
        std::wstring cls;      // Класс элемента
        std::wstring kind;     // ControlKind (ссылка на classification)
        std::wstring channel;  // Paint | DC | CompatDC
        std::wstring profile;  // Именованный профиль каталога платформы
    };

    struct GlassPatchDocument
    {
        int schema = 1;
        std::wstring exe;   // Имя exe без пути; сравнение без учёта регистра
        bool enabled = true;
        std::vector<GlassPatchClassification> classification;
        std::vector<GlassPatchDrawPath> drawPaths;
        std::wstring notes;
    };

    // ── Каталоги значений ────────────────────────────────────────────────────
    // Имена ControlKind (паритет WindowClassifier.h) и WindowRole.
    [[nodiscard]] const std::vector<std::wstring>& GlassPatchKindNames();
    [[nodiscard]] const std::vector<std::wstring>& GlassPatchRoleNames();
    [[nodiscard]] bool IsValidGlassPatchKind(std::wstring_view name);
    [[nodiscard]] bool IsValidGlassPatchRole(std::wstring_view name);

    // Имена каналов отрисовки (паритет PaintDispatcher).
    [[nodiscard]] bool IsValidGlassPatchChannel(std::wstring_view name);

    // Разбор styleMask: «WS_CHILD», «0x40000000», «1073741824» (окна windows.h).
    [[nodiscard]] bool ParseGlassPatchStyleMask(std::wstring_view text, UINT& outMask);

    // ── Каталог патчей ───────────────────────────────────────────────────────
    // %LOCALAPPDATA%\GlassPlatform\Patches (создаёт каталог при отсутствии);
    // пустая строка, если переменная окружения недоступна.
    [[nodiscard]] std::wstring GlassPatchDirectory();

    // ── JSON (схема 1) ───────────────────────────────────────────────────────
    // Минимальный парсер/сериализатор без сторонних зависимостей и исключений.
    // Ошибка разбора → false + текст в error (может быть nullptr).
    bool ParseGlassPatchJson(std::string_view utf8, GlassPatchDocument& out, std::wstring* error);
    [[nodiscard]] std::string SerializeGlassPatchJson(const GlassPatchDocument& doc);

    bool LoadGlassPatchFile(const wchar_t* path, GlassPatchDocument& out, std::wstring* error);
    bool SaveGlassPatchFile(const wchar_t* path, const GlassPatchDocument& doc, std::wstring* error);
}
