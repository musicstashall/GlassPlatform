#pragma once
#include "WndPch.h"
#include "WindowClassifier.h"
#include <GlassControlKind.h>

namespace WndCompat
{
    // Итог переклассификации уже подключённого окна на потоке-владельце.
    enum class ReattachResult
    {
        NoChange,        // запись подключения соответствует новой классификации
        Reattached,      // откат по записи + повторный synthetic CREATE с новым kind
        NotAttached,     // фактической записи нет — откатывать нечего
        RequiresRestart, // прежний kind не имеет полного detach: окно не тронуто,
                         // нужен перезапуск приложения (без полуотключённых окон)
    };

    // Маркеру GlassControlKind соответствует новая классификация?
    // Неизвестный маркер → false (безопасный путь: DetachRecordedAttachment
    // вернёт RequiresRestart, пока для него не появится полный detach).
    [[nodiscard]] bool MarkerMatchesKind(GlassShared::GlassControlKind marker, WindowRole role, ControlKind kind) noexcept;

    // Отцепление по одному маркеру (таблица маркер → *_Detach хоста).
    // Возвращает false для маркеров без записи в таблице (AMCCustomTab и
    // WinForms_Window сюда входят только для best-effort на DESTROY).
    [[nodiscard]] bool DetachRecordedKind(HWND hWnd, GlassShared::GlassControlKind kind) noexcept;

    // Есть ли хоть одна фактическая запись подключения: маркер, root-реестр
    // или реально стоящий popup-подкласс (Menu/Tooltip/KbxLabel/DropDown/
    // ListviewPopup/ViewControl/ComboLBox).
    [[nodiscard]] bool HasRecordedAttachment(HWND hWnd) noexcept;

    // Соответствует ли фактическая запись подключения новой классификации?
    // Используется для окон без маркера (Root_Attach, popup-хосты): откат
    // нужен только если запись больше не ожидается классификатором.
    [[nodiscard]] bool RecordedAttachmentMatches(HWND hWnd, const ClassifyResult& classify) noexcept;

    // Полный откат по фактической записи: сначала маркер (таблица Detach),
    // затем root-реестр и popup-подклассы, если реально приаттачены.
    // Если маркер не имеет полного detach (AMCCustomTab: класс-кисть/тема не
    // восстанавливаются поштучно; WinForms_Window: снятый WS_EX_CLIENTEDGE не
    // возвращается) — ничего не отцепляет и ставит requiresRestart=true:
    // полуотключённых окон не оставляем.
    bool DetachRecordedAttachment(HWND hWnd, bool& requiresRestart) noexcept;

    // Гарантированный detach при EVENT_OBJECT_DESTROY: маркер → таблица Detach
    // (best effort, включая AMCCustomTab/WinForms_Window — окно умирает),
    // затем фактические root/popup-записи. Закрывает Static/Edit/ListView/
    // TreeView/TabControl, у которых не было гарантированного detach.
    void DetachRecordedAttachmentForDestroy(HWND hWnd) noexcept;

    // Переклассификация на потоке-владельце по WM_GLASS_REATTACH: если запись
    // подключения не соответствует новой классификации — откат по записи и
    // повторный synthetic EVENT_OBJECT_CREATE. Attach-гейты хостов (маркер/
    // tracked-список) после отката сняты, двойных подклассов не остаётся.
    ReattachResult HandleOwnerThreadReattach(HWND hWnd) noexcept;

    // Принудительная перепривязка на потоке-владельце (PatchSession preview):
    // всегда откат по фактической записи (даже при том же kind — могли смениться
    // хуки/правило предпросмотра), затем synthetic EVENT_OBJECT_CREATE.
    // Вызывать только из GetMsgHook-обработчика WM_GLASS_FORCE_REATTACH.
    ReattachResult ForceReattach(HWND hWnd) noexcept;
}
