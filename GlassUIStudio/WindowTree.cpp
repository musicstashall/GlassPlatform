#include "WindowTree.h"

#include "PatchDocument.h"

#include <uxtheme.h>

#include <algorithm>
#include <string>
#include <cwchar>

#pragma comment(lib, "uxtheme.lib")

namespace
{
    constexpr int kImageSize = 16;
    constexpr size_t kMaxChain = 64;

    [[nodiscard]] std::wstring ClassNameOf(HWND hwnd)
    {
        wchar_t buf[256]{};
        if (!hwnd || !GetClassNameW(hwnd, buf, 256))
            return {};
        return buf;
    }

    [[nodiscard]] std::wstring TitleOf(HWND hwnd)
    {
        wchar_t buf[256]{};
        if (!hwnd)
            return {};
        GetWindowTextW(hwnd, buf, 256);
        return buf;
    }

    [[nodiscard]] bool ContainsI(const std::wstring& haystack, const std::wstring& needle)
    {
        if (needle.empty())
            return true;
        if (haystack.size() < needle.size())
            return false;
        for (size_t i = 0; i + needle.size() <= haystack.size(); ++i)
        {
            if (_wcsnicmp(haystack.c_str() + i, needle.c_str(), needle.size()) == 0)
                return true;
        }
        return false;
    }
}

bool WindowTree::Create(HINSTANCE instance, HWND parent, int controlId)
{
    m_instance = instance;
    m_owner = parent;

    m_hwnd = CreateWindowExW(
        WS_EX_CLIENTEDGE,
        WC_TREEVIEWW, L"",
        WS_CHILD | WS_VISIBLE | TVS_HASLINES | TVS_LINESATROOT |
            TVS_HASBUTTONS | TVS_SHOWSELALWAYS | TVS_FULLROWSELECT,
        0, 0, 0, 0, parent,
        reinterpret_cast<HMENU>(static_cast<INT_PTR>(controlId)),
        instance, nullptr);
    if (!m_hwnd)
        return false;

    SetWindowTheme(m_hwnd, L"Explorer", nullptr);
    TreeView_SetExtendedStyle(m_hwnd, TVS_EX_DOUBLEBUFFER, TVS_EX_DOUBLEBUFFER);

    // ── Бейджи: квадраты состояний классификации ─────────────────────────────
    m_images = ImageList_Create(kImageSize, kImageSize, ILC_COLOR32, 6, 0);
    if (m_images)
    {
        const COLORREF colors[6] = {
            RGB(150, 150, 150), // grey
            RGB(255, 176, 0),   // amber
            RGB(60, 180, 75),   // green
            RGB(60, 140, 255),  // blue
            RGB(165, 95, 225),  // violet
            RGB(220, 60, 60),   // red
        };
        HDC screen = GetDC(nullptr);
        if (screen)
        {
            for (const COLORREF c : colors)
            {
                HBITMAP bmp = CreateCompatibleBitmap(screen, kImageSize, kImageSize);
                if (bmp)
                {
                    HDC dc = CreateCompatibleDC(screen);
                    HGDIOBJ old = SelectObject(dc, bmp);
                    HBRUSH border = CreateSolidBrush(RGB(24, 24, 24));
                    RECT rc{ 0, 0, kImageSize, kImageSize };
                    FillRect(dc, &rc, border);
                    DeleteObject(border);
                    HBRUSH fill = CreateSolidBrush(c);
                    RECT inner{ 2, 2, kImageSize - 2, kImageSize - 2 };
                    FillRect(dc, &inner, fill);
                    DeleteObject(fill);
                    SelectObject(dc, old);
                    DeleteDC(dc);
                    ImageList_Add(m_images, bmp, nullptr);
                    DeleteObject(bmp);
                }
            }
            ReleaseDC(nullptr, screen);
        }
        TreeView_SetImageList(m_hwnd, m_images, TVSIL_NORMAL);
    }

    if (!SetWindowSubclass(m_hwnd, &WindowTree::SubclassProc, 1,
                           reinterpret_cast<DWORD_PTR>(this)))
    {
        return false;
    }
    return true;
}

void WindowTree::Destroy() noexcept
{
    if (m_hwnd)
    {
        RemoveWindowSubclass(m_hwnd, &WindowTree::SubclassProc, 1);
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
    if (m_images)
    {
        ImageList_Destroy(m_images);
        m_images = nullptr;
    }
}

LRESULT CALLBACK WindowTree::SubclassProc(
    HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam,
    UINT_PTR /*uIdSubclass*/, DWORD_PTR dwRefData)
{
    auto* self = reinterpret_cast<WindowTree*>(dwRefData);
    if (self)
        return self->HandleMessage(msg, wParam, lParam);
    return DefSubclassProc(hwnd, msg, wParam, lParam);
}

LRESULT WindowTree::HandleMessage(UINT msg, WPARAM wParam, LPARAM lParam)
{
    if (msg == WM_NOTIFY)
    {
        auto* hdr = reinterpret_cast<LPNMHDR>(lParam);
        if (hdr && hdr->hwndFrom == m_hwnd)
        {
            if (hdr->code == TVN_SELCHANGEDW)
            {
                auto* nmtv = reinterpret_cast<LPNMTREEVIEWW>(lParam);
                m_lastSelection = nmtv->itemNew.hItem;
                HWND hwnd = nullptr;
                if (Node* node = NodeFrom(m_lastSelection))
                    hwnd = node->hwnd;
                if (OnSelectionChanged)
                    OnSelectionChanged(hwnd);
                return 0;
            }
            if (hdr->code == TVN_ITEMEXPANDEDW)
            {
                auto* nmtv = reinterpret_cast<LPNMTREEVIEWW>(lParam);
                if ((nmtv->action & TVE_EXPAND) && nmtv->itemNew.hItem)
                    LoadChildren(nmtv->itemNew.hItem);
                return 0;
            }
        }
    }
    return DefSubclassProc(m_hwnd, msg, wParam, lParam);
}

WindowTree::Node* WindowTree::NodeFrom(HTREEITEM item) const
{
    auto* self = const_cast<WindowTree*>(this);
    auto it = self->m_nodes.find(item);
    return it == self->m_nodes.end() ? nullptr : &it->second;
}

HWND WindowTree::SelectedHwnd() const noexcept
{
    if (const Node* node = NodeFrom(m_lastSelection))
        return node->hwnd;
    return nullptr;
}

int WindowTree::BadgeFor(HWND hwnd, const PatchDocument* doc, bool isRoot) const
{
    if (doc && doc->Matches(hwnd))
        return BadgeBlue;
    if (isRoot)
        return BadgeGrey;
    return BadgeAmber;
}

HTREEITEM WindowTree::AddNode(HTREEITEM parent, HWND hwnd, bool isRoot)
{
    const std::wstring cls = ClassNameOf(hwnd);
    const std::wstring title = TitleOf(hwnd);
    std::wstring text = cls.empty() ? L"(unknown)" : cls;
    if (!title.empty())
    {
        text += L" — ";
        text += title.size() > 48 ? title.substr(0, 48) + L"…" : title;
    }

    const int badge = BadgeFor(hwnd, nullptr, isRoot);

    TVINSERTSTRUCTW ins{};
    ins.hParent = parent;
    ins.hInsertAfter = TVI_LAST;
    ins.item.mask = TVIF_TEXT | TVIF_PARAM | TVIF_IMAGE | TVIF_SELECTEDIMAGE | TVIF_CHILDREN;
    ins.item.pszText = const_cast<LPWSTR>(text.c_str());
    ins.item.lParam = reinterpret_cast<LPARAM>(hwnd);
    ins.item.iImage = badge;
    ins.item.iSelectedImage = badge;
    ins.item.cChildren = GetWindow(hwnd, GW_CHILD) ? 1 : 0;

    const HTREEITEM item = TreeView_InsertItem(m_hwnd, &ins);
    if (item)
    {
        Node node;
        node.hwnd = hwnd;
        node.hasChildren = ins.item.cChildren != 0;
        m_nodes.emplace(item, node);
    }
    return item;
}

void WindowTree::LoadChildren(HTREEITEM item)
{
    Node* node = NodeFrom(item);
    if (!node || node->childrenLoaded)
        return;
    node->childrenLoaded = true;

    for (HWND child = GetWindow(node->hwnd, GW_CHILD);
         child; child = GetWindow(child, GW_HWNDNEXT))
    {
        AddNode(item, child, false);
    }
    // Стрелка могла появиться у окна без детей — снять флаг «есть дети».
    if (!TreeView_GetChild(m_hwnd, item))
    {
        TVITEMW vi{};
        vi.hItem = item;
        vi.mask = TVIF_CHILDREN;
        vi.cChildren = 0;
        TreeView_SetItem(m_hwnd, &vi);
        node->hasChildren = false;
    }
}

HTREEITEM WindowTree::FindChildByHwnd(HTREEITEM parent, HWND hwnd) const
{
    for (HTREEITEM item = TreeView_GetChild(m_hwnd, parent);
         item; item = TreeView_GetNextSibling(m_hwnd, item))
    {
        if (const Node* node = NodeFrom(item); node && node->hwnd == hwnd)
            return item;
    }
    return nullptr;
}

HTREEITEM WindowTree::FindTopByHwnd(HWND hwnd) const
{
    for (HTREEITEM item = TreeView_GetRoot(m_hwnd);
         item; item = TreeView_GetNextSibling(m_hwnd, item))
    {
        if (const Node* node = NodeFrom(item); node && node->hwnd == hwnd)
            return item;
    }
    return nullptr;
}

std::vector<HWND> WindowTree::BuildChain(HWND hwnd) const
{
    std::vector<HWND> chain;
    HWND cur = hwnd;
    while (cur && chain.size() < kMaxChain)
    {
        chain.push_back(cur);
        HWND parent = GetParent(cur);
        if (parent == cur)
            break;
        cur = parent;
    }
    std::reverse(chain.begin(), chain.end());
    return chain;
}

HTREEITEM WindowTree::EnsurePath(const std::vector<HWND>& chain)
{
    HTREEITEM cur = nullptr;
    for (HWND hwnd : chain)
    {
        if (!cur)
        {
            HTREEITEM item = FindTopByHwnd(hwnd);
            if (!item)
                item = AddNode(nullptr, hwnd, true);
            if (!item)
                return nullptr;
            cur = item;
            continue;
        }
        if (Node* node = NodeFrom(cur); node && !node->childrenLoaded)
            LoadChildren(cur);
        HTREEITEM item = FindChildByHwnd(cur, hwnd);
        if (!item)
            item = AddNode(cur, hwnd, false);
        if (!item)
            return nullptr;
        cur = item;
    }
    return cur;
}

void WindowTree::BuildProcess(DWORD pid)
{
    m_pid = pid;
    m_nodes.clear();
    m_lastSelection = nullptr;
    if (m_hwnd)
        TreeView_DeleteItem(m_hwnd, TVI_ROOT);
    if (pid == 0)
        return;

    // Top-level окна процесса.
    struct EnumCtx { DWORD pid; WindowTree* self; };
    EnumCtx ctx{ pid, this };
    EnumWindows(
        [](HWND hwnd, LPARAM lParam) -> BOOL {
            auto* c = reinterpret_cast<EnumCtx*>(lParam);
            DWORD wndPid = 0;
            GetWindowThreadProcessId(hwnd, &wndPid);
            if (wndPid != c->pid)
                return TRUE;
            if (c->self->m_filter.empty())
            {
                c->self->AddNode(nullptr, hwnd, true);
            }
            else
            {
                c->self->BuildFiltered(nullptr, hwnd, c->self->m_filter);
            }
            return TRUE;
        },
        reinterpret_cast<LPARAM>(&ctx));
}

bool WindowTree::NodeMatches(HWND hwnd, const std::wstring& filter)
{
    return ContainsI(ClassNameOf(hwnd), filter) || ContainsI(TitleOf(hwnd), filter);
}

void WindowTree::BuildFiltered(HTREEITEM parent, HWND hwnd, const std::wstring& filter)
{
    // Добавляем узел, если сам элемент или кто-то из потомков совпал с фильтром.
    bool subtreeMatch = NodeMatches(hwnd, filter);
    if (!subtreeMatch)
    {
        struct DeepCtx { bool found; const std::wstring* filter; };
        DeepCtx deep{ false, &filter };
        EnumChildWindows(
            hwnd,
            [](HWND child, LPARAM lParam) -> BOOL {
                auto* d = reinterpret_cast<DeepCtx*>(lParam);
                if (NodeMatches(child, *d->filter))
                {
                    d->found = true;
                    return FALSE;
                }
                return TRUE;
            },
            reinterpret_cast<LPARAM>(&deep));
        subtreeMatch = deep.found;
    }
    if (!subtreeMatch)
        return;

    const HTREEITEM item = AddNode(parent, hwnd, parent == nullptr);
    if (!item)
        return;
    Node* node = NodeFrom(item);
    if (node)
    {
        node->childrenLoaded = true; // eager: детей добавляем сейчас же
        if (node->hasChildren)
        {
            for (HWND child = GetWindow(hwnd, GW_CHILD);
                 child; child = GetWindow(child, GW_HWNDNEXT))
            {
                BuildFiltered(item, child, filter);
            }
        }
        if (!TreeView_GetChild(m_hwnd, item))
        {
            TVITEMW vi{};
            vi.hItem = item;
            vi.mask = TVIF_CHILDREN;
            vi.cChildren = 0;
            TreeView_SetItem(m_hwnd, &vi);
            node->hasChildren = false;
        }
    }
}

bool WindowTree::SelectHwnd(HWND hwnd)
{
    if (!m_hwnd || !hwnd)
        return false;

    std::vector<HWND> chain = BuildChain(hwnd);
    if (chain.empty())
        return false;

    HTREEITEM item = EnsurePath(chain);
    if (!item)
    {
        // Fallback: root-владелец цепочки.
        HWND root = GetAncestor(hwnd, GA_ROOT);
        item = FindTopByHwnd(root ? root : hwnd);
        if (!item)
            return false;
    }
    if (item == m_lastSelection)
        return true;
    TreeView_SelectItem(m_hwnd, item);
    TreeView_EnsureVisible(m_hwnd, item);
    return true;
}

void WindowTree::RefreshBadges(const PatchDocument& doc)
{
    if (!m_hwnd)
        return;

    struct BadgeCtx { WindowTree* self; const PatchDocument* doc; };
    BadgeCtx ctx{ this, &doc };

    // Рекурсивный обход через stack-контейнер (дерево неглубокое).
    std::vector<HTREEITEM> stack;
    for (HTREEITEM item = TreeView_GetRoot(m_hwnd);
         item; item = TreeView_GetNextSibling(m_hwnd, item))
    {
        stack.push_back(item);
    }
    while (!stack.empty())
    {
        const HTREEITEM item = stack.back();
        stack.pop_back();
        Node* node = NodeFrom(item);
        if (!node)
            continue;
        const bool isRoot = TreeView_GetParent(m_hwnd, item) == nullptr;
        const int badge = BadgeFor(node->hwnd, ctx.doc, isRoot);
        TVITEMW vi{};
        vi.hItem = item;
        vi.mask = TVIF_IMAGE | TVIF_SELECTEDIMAGE;
        vi.iImage = badge;
        vi.iSelectedImage = badge;
        TreeView_SetItem(m_hwnd, &vi);
        for (HTREEITEM child = TreeView_GetChild(m_hwnd, item);
             child; child = TreeView_GetNextSibling(m_hwnd, child))
        {
            stack.push_back(child);
        }
    }
}

void WindowTree::SetFilter(std::wstring filter, const PatchDocument& doc)
{
    if (m_filter == filter)
        return;
    m_filter = std::move(filter);
    if (m_pid != 0)
        BuildProcess(m_pid);
    RefreshBadges(doc);
}
