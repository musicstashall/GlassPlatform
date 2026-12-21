#pragma once

#include <windows.h>

#include <string>

#include "ClassifyDialog.h"
#include "CrosshairHandle.h"
#include "HighlightFrame.h"
#include "PatchDocument.h"
#include "WindowTree.h"

// ─────────────────────────────────────────────────────────────────────────────
//  MainWindow — главное окно GlassUIStudio: выбор цели (picker), дерево окон
//  с бейджами, Details, highlight-рамка целевого элемента, хоткеи прицела,
//  classify-диалог и сохранение *.glasspatch. Standalone-процесс: взаимодействие
//  с WndCompat — только чтение конфигурации и форсированный repaint (никаких
//  перехватов).
// ─────────────────────────────────────────────────────────────────────────────
class MainWindow
{
public:
    [[nodiscard]] bool Create(HINSTANCE instance, int showCmd);
    int Run();
    [[nodiscard]] HWND Hwnd() const noexcept { return m_hwnd; }

private:
    enum class Mode
    {
        Idle,      // обычный просмотр
        Picker,    // выбор цели через PickerOverlay
        LivePick,  // взведённый прицел (клик-бросок)
    };

    static LRESULT CALLBACK WndProc(HWND, UINT, WPARAM, LPARAM);
    LRESULT HandleMessage(UINT msg, WPARAM wParam, LPARAM lParam);

    // ── создание элементов ───────────────────────────────────────────────────
    void OnCreate();
    void Layout();
    HWND CreateButton(int id, const wchar_t* text, int x, int y, int w, int h);
    HWND CreateLabel(int id, const wchar_t* text, int x, int y, int w, int h);

    // ── действия меню / хоткеев ──────────────────────────────────────────────
    void PickTarget();
    void OnTargetPicked(std::wstring exePath, DWORD pid);
    void SetTargetExe(std::wstring fullExe, std::wstring baseExe, DWORD pid);
    void ShowClassify();
    void OnClassifyApplied(const ClassifyDialog::Fields& fields);
    void SavePatch();
    void ForceRepaint();
    void ShowHelp() const;

    // ── режимы ───────────────────────────────────────────────────────────────
    void SetMode(Mode mode, const wchar_t* statusHint);
    // held=true — захват начат с ручки (drag: бросок по отпусканию);
    // held=false — взвод горячей клавишей (бросок следующим кликом).
    void ArmLivePick(bool held);
    void ReleaseLivePick();
    // Esc / Ctrl+Alt+Esc: выход из picker или live-pick без броска.
    void CancelPickOrLive();
    void OnLivePickGrab();
    void OnLivePickDrop();

    // ── опрос / подсветка ────────────────────────────────────────────────────
    void OnPollTimer();
    [[nodiscard]] HWND PointTargetRoot() const;
    [[nodiscard]] HWND PointTargetDeepest() const;
    void UpdateHighlight();
    void RefreshFromPlatform();

    // ── состояние ────────────────────────────────────────────────────────────
    void OnSelectionChanged(HWND hwnd);
    void UpdateDetails(HWND hwnd);
    void UpdateStats();
    void SetStatus(const std::wstring& text);
    void RegisterStudioHotKeys();
    void UnregisterStudioHotKeys();

    HINSTANCE m_instance = nullptr;
    HWND m_hwnd = nullptr;
    HWND m_treeHost = nullptr;   // placeholder — дерево создаётся WindowTree
    HWND m_details = nullptr;
    HWND m_filter = nullptr;
    HWND m_stats = nullptr;
    HWND m_status = nullptr;
    HWND m_modeLabel = nullptr;
    HWND m_btnPick = nullptr;

    WindowTree m_tree;
    HighlightFrame m_frame;
    CrosshairHandle m_cross;
    ClassifyDialog m_classify;
    PatchDocument m_doc;

    Mode m_mode = Mode::Idle;
    DWORD m_targetPid = 0;
    std::wstring m_targetExeFull;
    std::wstring m_targetExeBase;
    HWND m_liveTarget = nullptr;
    bool m_livePickActive = false;
    bool m_livePickHeld = false;
    bool m_escHotkeyRegistered = false;
    std::wstring m_statusHint;
    POINT m_crossParking{ 0, 0 };
    UINT_PTR m_pollTimer = 0;
};
