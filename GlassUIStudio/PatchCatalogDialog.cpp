#include "PatchCatalogDialog.h"

#include "PatchCatalog.h"
#include "StudioFont.h"
#include "resource.h"

#include <commctrl.h>

#include <atomic>
#include <cwchar>
#include <iterator>
#include <memory>
#include <string>
#include <thread>
#include <utility>
#include <vector>

namespace
{
    constexpr UINT WM_CATALOG_INIT = WM_APP + 300;
    constexpr UINT WM_CATALOG_FETCH_DONE = WM_APP + 301;
    constexpr UINT WM_CATALOG_ENABLE_DONE = WM_APP + 302;

    struct FetchMsg
    {
        GlassPatchCatalog::FetchResult result;
        std::wstring error;
    };

    struct EnableMsg
    {
        bool ok = false;
        std::wstring text;
    };

    struct State
    {
        std::atomic<HWND> dlg{ nullptr };
        bool busy = false;
        std::vector<GlassPatchCatalog::Entry> items;
    };

    struct DialogData
    {
        std::shared_ptr<State> state;
    };

    void SetStatus(State& state, const std::wstring& text)
    {
        if (HWND dlg = state.dlg.load())
            SetWindowTextW(GetDlgItem(dlg, IDC_CATALOG_STATUS), text.c_str());
    }

    void SetBusy(State& state, bool busy)
    {
        state.busy = busy;
        if (HWND dlg = state.dlg.load())
        {
            EnableWindow(GetDlgItem(dlg, IDC_CATALOG_REFRESH), !busy);
            EnableWindow(GetDlgItem(dlg, IDC_CATALOG_ENABLE), !busy);
        }
    }

    [[nodiscard]] std::wstring EntryStatus(const GlassPatchCatalog::Entry& entry)
    {
        if (GlassPatchCatalog::IsEnabled(entry))
            return L"enabled";
        const std::wstring cached = GlassPatchCatalog::CachedPathFor(entry);
        if (!cached.empty() && GetFileAttributesW(cached.c_str()) != INVALID_FILE_ATTRIBUTES)
            return L"cached";
        return L"not downloaded";
    }

    void PopulateList(State& state)
    {
        HWND list = GetDlgItem(state.dlg.load(), IDC_CATALOG_LIST);
        if (!list)
            return;
        SendMessageW(list, WM_SETREDRAW, FALSE, 0);
        ListView_DeleteAllItems(list);
        for (size_t i = 0; i < state.items.size(); ++i)
        {
            const auto& e = state.items[i];
            LVITEMW item{};
            item.mask = LVIF_TEXT | LVIF_PARAM;
            item.iItem = static_cast<int>(i);
            item.pszText = const_cast<LPWSTR>(e.title.c_str());
            item.lParam = static_cast<LPARAM>(i);
            const int row = ListView_InsertItem(list, &item);
            if (row < 0)
                continue;
            auto setCol = [&](int col, const std::wstring& text)
            {
                ListView_SetItemText(
                    list, row, col, const_cast<LPWSTR>(text.c_str()));
            };
            setCol(1, e.scope);
            setCol(2, e.application.empty() ? L"all processes" : e.application);
            setCol(3, e.author);
            setCol(4, EntryStatus(e));
        }
        SendMessageW(list, WM_SETREDRAW, TRUE, 0);
        InvalidateRect(list, nullptr, TRUE);
    }

    [[nodiscard]] const GlassPatchCatalog::Entry* SelectedEntry(
        const State& state, size_t& indexOut)
    {
        HWND dlg = state.dlg.load();
        if (!dlg)
            return nullptr;
        HWND list = GetDlgItem(dlg, IDC_CATALOG_LIST);
        if (!list)
            return nullptr;
        const int row = ListView_GetNextItem(list, -1, LVNI_SELECTED);
        if (row < 0)
            return nullptr;
        LVITEMW item{};
        item.mask = LVIF_PARAM;
        item.iItem = row;
        if (!ListView_GetItem(list, &item))
            return nullptr;
        indexOut = static_cast<size_t>(item.lParam);
        if (indexOut >= state.items.size())
            return nullptr;
        return &state.items[indexOut];
    }

    void StartFetch(const std::shared_ptr<State>& state)
    {
        if (state->busy)
            return;
        SetBusy(*state, true);
        SetStatus(*state, L"Loading catalog from GitHub...");
        std::thread(
            [state]()
            {
                auto* msg = new FetchMsg();
                GlassPatchCatalog::FetchCatalog(msg->result, msg->error);
                HWND dlg = state->dlg.load();
                if (!dlg || !PostMessageW(dlg, WM_CATALOG_FETCH_DONE, 0,
                                          reinterpret_cast<LPARAM>(msg)))
                {
                    delete msg;
                }
            })
            .detach();
    }

    void StartEnable(const std::shared_ptr<State>& state)
    {
        if (state->busy)
            return;
        size_t index = 0;
        const auto* selected = SelectedEntry(*state, index);
        if (!selected)
        {
            SetStatus(*state, L"Select a patch in the list first.");
            return;
        }
        const GlassPatchCatalog::Entry entry = *selected;
        SetBusy(*state, true);
        SetStatus(*state, L"Downloading and verifying " + entry.title + L"...");
        std::thread(
            [state, entry]()
            {
                auto* msg = new EnableMsg();
                std::wstring error;
                std::wstring cached = GlassPatchCatalog::CachedPathFor(entry);
                bool ok = GlassPatchCatalog::EnablePatch(entry, cached, error);
                if (!ok)
                {
                    // Нет кэша или он повреждён — скачиваем заново и проверяем SHA-256.
                    error.clear();
                    ok = GlassPatchCatalog::DownloadPatch(entry, cached, error) &&
                         GlassPatchCatalog::EnablePatch(entry, cached, error);
                }
                msg->ok = ok;
                msg->text = ok ? (L"Enabled: " + entry.title + L" (" + entry.id + L")")
                               : (L"Enable failed: " + (error.empty() ? L"unknown error" : error));
                HWND dlg = state->dlg.load();
                if (!dlg || !PostMessageW(dlg, WM_CATALOG_ENABLE_DONE, 0,
                                          reinterpret_cast<LPARAM>(msg)))
                {
                    delete msg;
                }
            })
            .detach();
    }

    INT_PTR CALLBACK DlgProc(HWND dlg, UINT msg, WPARAM wParam, LPARAM lParam)
    {
        auto* data = reinterpret_cast<DialogData*>(GetWindowLongPtrW(dlg, DWLP_USER));
        State* state = data ? data->state.get() : nullptr;
        switch (msg)
        {
        case WM_INITDIALOG:
        {
            data = reinterpret_cast<DialogData*>(lParam);
            SetWindowLongPtrW(dlg, DWLP_USER, reinterpret_cast<LONG_PTR>(data));
            state = data->state.get();
            state->dlg.store(dlg);
            StudioFont::Apply(dlg);
            HWND list = GetDlgItem(dlg, IDC_CATALOG_LIST);
            if (list)
            {
                ListView_SetExtendedListViewStyle(
                    list, LVS_EX_FULLROWSELECT | LVS_EX_DOUBLEBUFFER | LVS_EX_GRIDLINES);
                const struct { const wchar_t* text; int width; } cols[] = {
                    { L"Patch", 160 }, { L"Scope", 64 }, { L"Application", 96 },
                    { L"Author", 80 }, { L"State", 74 },
                };
                for (int i = 0; i < static_cast<int>(std::size(cols)); ++i)
                {
                    LVCOLUMNW col{};
                    col.mask = LVCF_TEXT | LVCF_WIDTH;
                    col.pszText = const_cast<LPWSTR>(cols[i].text);
                    col.cx = cols[i].width;
                    ListView_InsertColumn(list, i, &col);
                }
            }
            PostMessageW(dlg, WM_CATALOG_INIT, 0, 0);
            return TRUE;
        }
        case WM_CATALOG_INIT:
            if (data)
                StartFetch(data->state);
            return TRUE;
        case WM_CATALOG_FETCH_DONE:
        {
            std::unique_ptr<FetchMsg> message(reinterpret_cast<FetchMsg*>(lParam));
            if (!state || !message)
                return TRUE;
            SetBusy(*state, false);
            if (message->error.empty())
            {
                state->items = std::move(message->result.items);
                PopulateList(*state);
                SetStatus(
                    *state,
                    (message->result.fromCache ? L"Offline cache: " : L"Catalog: ") +
                        std::to_wstring(state->items.size()) + L" patch(es). Select and enable.");
            }
            else
            {
                SetStatus(*state, L"Catalog error: " + message->error);
            }
            return TRUE;
        }
        case WM_CATALOG_ENABLE_DONE:
        {
            std::unique_ptr<EnableMsg> message(reinterpret_cast<EnableMsg*>(lParam));
            if (!state || !message)
                return TRUE;
            SetBusy(*state, false);
            SetStatus(*state, message->text);
            PopulateList(*state);
            return TRUE;
        }
        case WM_COMMAND:
            switch (LOWORD(wParam))
            {
            case IDC_CATALOG_REFRESH:
                if (data)
                    StartFetch(data->state);
                return TRUE;
            case IDC_CATALOG_ENABLE:
            case IDOK:
                if (data)
                    StartEnable(data->state);
                return TRUE;
            case IDCANCEL:
                EndDialog(dlg, 0);
                return TRUE;
            default:
                break;
            }
            break;
        case WM_NOTIFY:
        {
            auto* hdr = reinterpret_cast<NMHDR*>(lParam);
            if (hdr && hdr->idFrom == IDC_CATALOG_LIST && hdr->code == NM_DBLCLK && data)
            {
                StartEnable(data->state);
                return TRUE;
            }
            break;
        }
        case WM_DESTROY:
            if (state)
                state->dlg.store(nullptr);
            return TRUE;
        default:
            break;
        }
        return FALSE;
    }
}

namespace PatchCatalogDialog
{
    void Show(HINSTANCE instance, HWND owner)
    {
        DialogData data{ std::make_shared<State>() };
        DialogBoxParamW(
            instance, MAKEINTRESOURCEW(IDD_CATALOG), owner, &DlgProc,
            reinterpret_cast<LPARAM>(&data));
    }
}
