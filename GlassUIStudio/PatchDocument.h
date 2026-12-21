#pragma once

#include <windows.h>

#include <optional>
#include <string>
#include <vector>

// ─────────────────────────────────────────────────────────────────────────────
//  PatchDocument — рабочий документ патча одного приложения в GlassUIStudio.
//  Хранит classification-записи, отвечает за совпадение с HWND, валидацию,
//  сериализацию в *.glasspatch (GlassShared::GlassPatch) и сохранение.
// ─────────────────────────────────────────────────────────────────────────────
class PatchDocument
{
public:
    struct Entry
    {
        std::wstring cls;         // сырое имя класса окна на момент классификации
        std::wstring role;        // WindowRole (может быть пустой — выводится из стилей)
        std::wstring kind;        // ControlKind
        std::wstring parentClass; // опциональное условие
        bool hasStyleMask = false;
        UINT styleMask = 0;
    };

    // Имя exe без пути (заполняется при выборе цели).
    void SetExe(std::wstring exeBaseName);
    [[nodiscard]] const std::wstring& Exe() const noexcept { return m_exe; }
    [[nodiscard]] bool HasExe() const noexcept { return !m_exe.empty(); }

    [[nodiscard]] const std::vector<Entry>& Entries() const noexcept { return m_entries; }
    [[nodiscard]] bool Empty() const noexcept { return m_entries.empty(); }
    [[nodiscard]] bool Dirty() const noexcept { return m_dirty; }

    // Индекс записи, совпадающей с HWND (класс + условия), либо nullopt.
    [[nodiscard]] std::optional<size_t> FindMatch(HWND hwnd) const;

    // Совпадает ли HWND с записью (для бейджей дерева).
    [[nodiscard]] bool Matches(HWND hwnd) const { return FindMatch(hwnd).has_value(); }

    // Добавить/заменить запись для класса выбранного HWND. Возвращает индекс.
    [[nodiscard]] size_t UpsertForHwnd(
        HWND hwnd, const std::wstring& role, const std::wstring& kind,
        const std::wstring& parentClass, bool hasStyleMask, UINT styleMask);

    // JSON текущего документа (для вкладки Patch).
    [[nodiscard]] std::string ToJson() const;

    // Сохранение в *.glasspatch; false + error при сбое.
    [[nodiscard]] bool Save(const std::wstring& path, std::wstring& error);

    // Перечитать документ с диска (сверка с watcher'ом платформы).
    [[nodiscard]] bool LoadFrom(const std::wstring& path, std::wstring& error);

    // Сброс при смене цели (exe меняется — документ другой).
    void Reset(std::wstring exeBaseName);

    // Текст-подсказка для Details: «Patched: #N role/kind» или признак отсутствия.
    [[nodiscard]] std::wstring VerdictText(HWND hwnd) const;

private:
    [[nodiscard]] static bool EntryMatches(const Entry& e, HWND hwnd);

    std::wstring m_exe;
    std::vector<Entry> m_entries;
    bool m_dirty = false;
};
