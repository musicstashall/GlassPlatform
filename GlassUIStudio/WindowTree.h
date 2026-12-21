#pragma once

#include <windows.h>
#include <commctrl.h>

#include <functional>
#include <string>
#include <unordered_map>
#include <vector>

class PatchDocument;

// ─────────────────────────────────────────────────────────────────────────────
//  WindowTree — дерево окон выбранного приложения: ленивое построение
//  (дети при expand), бейджи-квадраты (цвет = состояние классификации),
//  фильтр (при активном фильтре — полный eager-обход с подсветкой совпадений),
//  выделение по HWND с доразворачиванием пути root → … → элемент.
// ─────────────────────────────────────────────────────────────────────────────
class WindowTree
{
public:
    // Индексы бейджей (порядок imagelist).
    enum Badge : int
    {
        BadgeGrey = 0,    // root-контейнер / игнорируется
        BadgeAmber = 1,   // неклассифицирован
        BadgeGreen = 2,   // известный класс (встроенный список — фаза 2)
        BadgeBlue = 3,    // классифицирован патчем
        BadgeViolet = 4,  // есть путь отрисовки
        BadgeRed = 5,     // ошибка
    };

    [[nodiscard]] bool Create(HINSTANCE instance, HWND parent, int controlId);
    void Destroy() noexcept;

    [[nodiscard]] HWND Hwnd() const noexcept { return m_hwnd; }

    // Полное перестроение под процесс (pid == 0 → очистка).
    void BuildProcess(DWORD pid);

    // Выделить HWND: доразворачивает путь, выбирает узел. false — узла нет.
    [[nodiscard]] bool SelectHwnd(HWND hwnd);

    // Обновить бейджи всех загруженных узлов по документу патча.
    void RefreshBadges(const PatchDocument& doc);

    // Фильтр: пустая строка → ленивый режим; непустой → eager-обход с
    // сохранением только совпавших поддеревьев.
    void SetFilter(std::wstring filter, const PatchDocument& doc);

    //HWND выделенного узла (0 — ничего).
    [[nodiscard]] HWND SelectedHwnd() const noexcept { return m_selected; }

    // Колбэки владельца.
    std::function<void(HWND)> OnSelectionChanged;

private:
    struct Node
    {
        HWND hwnd = nullptr;
        bool childrenLoaded = false;
        bool hasChildren = false;
    };

    static LRESULT CALLBACK SubclassProc(HWND, UINT, WPARAM, LPARAM,
        UINT_PTR uIdSubclass, DWORD_PTR dwRefData);
    LRESULT HandleMessage(UINT msg, WPARAM wParam, LPARAM lParam);

    [[nodiscard]] HTREEITEM AddNode(HTREEITEM parent, HWND hwnd, bool isRoot);
    void LoadChildren(HTREEITEM item);
    [[nodiscard]] HTREEITEM FindChildByHwnd(HTREEITEM parent, HWND hwnd) const;
    [[nodiscard]] HTREEITEM FindTopByHwnd(HWND hwnd) const;
    [[nodiscard]] HTREEITEM EnsurePath(const std::vector<HWND>& chain);
    [[nodiscard]] std::vector<HWND> BuildChain(HWND hwnd) const;
    void BuildFiltered(HTREEITEM parent, HWND hwnd, const std::wstring& filter);
    [[nodiscard]] static bool NodeMatches(HWND hwnd, const std::wstring& filter);
    [[nodiscard]] static Node* NodeFrom(HTREEITEM item) const;
    [[nodiscard]] int BadgeFor(HWND hwnd, const PatchDocument* doc, bool isRoot) const;

    HWND m_hwnd = nullptr;
    HINSTANCE m_instance = nullptr;
    HIMAGELIST m_images = nullptr;
    HWND m_owner = nullptr;
    DWORD m_pid = 0;
    HTREEITEM m_lastSelection = nullptr;
    bool m_eagerMode = false;
    std::wstring m_filter;
    std::unordered_map<HTREEITEM, Node> m_nodes;
};
