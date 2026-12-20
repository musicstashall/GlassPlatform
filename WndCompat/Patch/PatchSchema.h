#pragma once

// Ограниченный JSON-парсер формата .glasspatch (v1).
// Не зависит от Win32 и от DebugLog — компилируется и тестируется
// портативно (GlassSetup/tests/glasspatch_schema_mock.py). Исключения не используются:
// любая ошибка возвращает ParseResult с ASCII-сообщением.
//
// Формат: {"schemaVersion":1, "exe":"app.exe", "name"?, "author"?, "rules":[...]}
// Правило: {"class":..., "kind":..., "role"?:control|root|popup,
//          "styleMask"?, "styleClearMask"?, "controlId"?, "parentClass"?}
// Маски: JSON-целое или строка "0x…". Строгий разбор: неизвестные и дублирующиеся
// ключи — ошибка, только целые числа, глубина ≤32, UTF-8 валиден, BOM отбрасывается.

#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

namespace WndCompat::PatchSchema
{
    enum class Role { Control, Root, Popup };

    struct Rule
    {
        std::string cls;   // нормализованный класс окна (ASCII case-insensitive)
        std::string kind;  // имя ControlKind; маппинг на enum — в PatchLibrary::Load
        Role role{ Role::Control };
        std::uint32_t styleMask{ 0 };
        std::uint32_t styleClearMask{ 0 };
        bool hasControlId{ false };
        int controlId{ 0 };
        std::string parentClass;  // пусто = без проверки предка
    };

    struct PatchFile
    {
        std::string exe;     // имя образа процесса-владельца (ASCII case-insensitive)
        std::string name;    // опционально
        std::string author;  // опционально
        std::vector<Rule> rules;
    };

    struct ParseResult
    {
        bool ok{ false };
        std::string error;  // ASCII/UTF-8 сообщение (для DebugLog), пусто при ok
        PatchFile file;
    };

    // Разбор UTF-8 текста .glasspatch. Строгий: любое отклонение от схемы — ошибка.
    [[nodiscard]] ParseResult Parse(std::string_view json);
}
