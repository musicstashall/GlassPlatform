#pragma once

#include "pch.h"
#include "AtlControls.h"

namespace GalleryIds
{
    inline constexpr UINT kMainTab              = 1001;
    inline constexpr UINT kMainStatusBar        = 1002;

    // Вкладка 0: Standard
    inline constexpr UINT kBtnPush              = 1101;
    inline constexpr UINT kBtnDefault           = 1102;
    inline constexpr UINT kBtnDisabled          = 1103;
    inline constexpr UINT kBtnIcon              = 1104;
    inline constexpr UINT kBtnCheck             = 1105;
    inline constexpr UINT kBtnCheck3            = 1106;
    inline constexpr UINT kBtnRadio1            = 1107;
    inline constexpr UINT kBtnRadio2            = 1108;
    inline constexpr UINT kBtnGroup             = 1109;
    inline constexpr UINT kBtnSplit             = 1110;
    inline constexpr UINT kBtnOwnerDraw         = 1111;
    inline constexpr UINT kStaticLeft           = 1120;
    inline constexpr UINT kStaticCenter         = 1121;
    inline constexpr UINT kStaticEtched         = 1122;
    inline constexpr UINT kStaticIcon           = 1123;
    inline constexpr UINT kStaticBitmap         = 1124;
    inline constexpr UINT kEditSingle           = 1130;
    inline constexpr UINT kEditPassword         = 1131;
    inline constexpr UINT kEditReadOnly         = 1132;
    inline constexpr UINT kEditDisabled         = 1133;
    inline constexpr UINT kEditMultiline        = 1134;
    inline constexpr UINT kListBoxStd           = 1140;
    inline constexpr UINT kListBoxOwnerDraw     = 1141;
    inline constexpr UINT kComboDropDown        = 1150;
    inline constexpr UINT kComboDropDownList    = 1151;
    inline constexpr UINT kComboSimple          = 1152;
    inline constexpr UINT kScrollHorz           = 1160;
    inline constexpr UINT kScrollVert           = 1161;
    inline constexpr UINT kScrollReadout        = 1162;
    inline constexpr UINT kSplitCmdBase         = 1180;

    // Вкладка 1: Common Controls
    inline constexpr UINT kListView             = 1201;
    inline constexpr UINT kLvBtnReport          = 1202;
    inline constexpr UINT kLvBtnList            = 1203;
    inline constexpr UINT kLvBtnIcon            = 1204;
    inline constexpr UINT kTreeView             = 1205;
    inline constexpr UINT kHeader               = 1206;
    inline constexpr UINT kMiniTab              = 1207;
    inline constexpr UINT kComboBoxEx           = 1208;

    // Вкладка 2: Bars & Pickers
    inline constexpr UINT kReBar                = 1301;
    inline constexpr UINT kReBarToolBar         = 1302;
    inline constexpr UINT kReBarCombo           = 1303;
    inline constexpr UINT kStandaloneToolBar    = 1304;
    inline constexpr UINT kProgressNormal       = 1310;
    inline constexpr UINT kProgressPaused       = 1311;
    inline constexpr UINT kProgressError        = 1312;
    inline constexpr UINT kProgressMarquee      = 1313;
    inline constexpr UINT kTrackBarHorz         = 1320;
    inline constexpr UINT kTrackBarVert         = 1321;
    inline constexpr UINT kTrackReadout         = 1322;
    inline constexpr UINT kUpDownBuddy          = 1330;
    inline constexpr UINT kUpDown               = 1331;
    inline constexpr UINT kDtpDate              = 1340;
    inline constexpr UINT kDtpTime              = 1341;
    inline constexpr UINT kMonthCal             = 1342;
    inline constexpr UINT kSysLink              = 1350;
    inline constexpr UINT kHotKey               = 1351;
    inline constexpr UINT kIpAddress            = 1352;
    inline constexpr UINT kAnimate              = 1353;
    inline constexpr UINT kNestedStatusBar      = 1354;
    inline constexpr UINT kTbCmdBase            = 1380;

    // Вкладка 3: RichEdit & Popups
    inline constexpr UINT kRichEdit20           = 1401;
    inline constexpr UINT kRichEdit50           = 1402;
    inline constexpr UINT kBtnOpenListBoxPopup  = 1410;
    inline constexpr UINT kChkUseAnimateWindow  = 1411;
    inline constexpr UINT kBtnShowTooltipPopup  = 1412;
    inline constexpr UINT kBtnTooltipTarget     = 1413;
    inline constexpr UINT kBtnOpenHexWindow     = 1414;
    inline constexpr UINT kBtnOpenHexModal      = 1415;
    inline constexpr UINT kPopupListBoxResult   = 1416;

    // Вкладка 4: ATL:<hex> & Custom
    inline constexpr UINT kHexNestedContainer   = 1501;
    inline constexpr UINT kHexNestedLabel       = 1502;
    inline constexpr UINT kHexNestedButton      = 1503;
    inline constexpr UINT kHexNestedEdit        = 1504;
    inline constexpr UINT kHexCanvas            = 1510;
    inline constexpr UINT kChkDoubleBuffer      = 1511;
    inline constexpr UINT kBtnTriggerGetDc      = 1512;
    inline constexpr UINT kBtnTriggerCompatDc   = 1513;
    inline constexpr UINT kCustomNamedCanvas    = 1520;
    inline constexpr UINT kNamedSuperEdit       = 1521;
    inline constexpr UINT kCustomPaintStatic    = 1522;
    inline constexpr UINT kHexNullSuperButton   = 1523;

    // Вкладка 5: Native Baseline
    inline constexpr UINT kNativeGroup          = 1601;
    inline constexpr UINT kNativeBtnPush        = 1602;
    inline constexpr UINT kNativeBtnCheck       = 1603;
    inline constexpr UINT kNativeBtnRadio       = 1604;
    inline constexpr UINT kNativeStatic         = 1605;
    inline constexpr UINT kNativeEdit           = 1606;
    inline constexpr UINT kNativeListBox        = 1607;
    inline constexpr UINT kNativeComboBox       = 1608;
    inline constexpr UINT kNativeListView       = 1609;
    inline constexpr UINT kNativeTreeView       = 1610;
    inline constexpr UINT kNativeProgress       = 1611;
    inline constexpr UINT kNativeTrackBar       = 1612;
    inline constexpr UINT kNativeTab            = 1613;

    // Вкладка 6: Class Inspector
    inline constexpr UINT kInspectorListView    = 1701;
    inline constexpr UINT kBtnInspRefresh       = 1702;
    inline constexpr UINT kBtnInspCopyTsv       = 1703;
    inline constexpr UINT kBtnInspDebugDump     = 1704;
    inline constexpr UINT kBtnInspInvalidate    = 1705;
    inline constexpr UINT kInspSummary          = 1706;
}

// Страница 0: стандартные контролы user32, обёрнутые как ATL:<Base>.
struct StandardPage
{
    CAtlHexContainer host;
    CAtlButton btnPush, btnDefault, btnDisabled, btnIcon;
    CAtlButton btnCheck, btnCheck3, btnRadio1, btnRadio2;
    CAtlButton btnGroup, btnSplit, btnOwnerDraw;
    CAtlStatic lblLeft, lblCenter, lblEtched, lblIcon, lblBitmap;
    CAtlEdit editSingle, editPassword, editReadOnly, editDisabled, editMultiline;
    CAtlListBox listStd, listOwnerDraw;
    CAtlComboBox comboDropDown, comboDropDownList, comboSimple;
    CAtlScrollBar scrollHorz, scrollVert;
    CAtlStatic lblScrollReadout;
    wil::unique_hbitmap sampleBitmap;
    std::vector<std::unique_ptr<CAtlStatic>> captions;
    int scrollPosH = 25;
    int scrollPosV = 40;
};

// Страница 1: основные Common Controls.
struct CommonControlsPage
{
    CAtlHexContainer host;
    CAtlListView listView;
    CAtlButton btnReport, btnList, btnIcon;
    CAtlTreeView treeView;
    CAtlHeader header;
    CAtlTabControl miniTab;
    CAtlComboBoxEx comboBoxEx;
    CAtlStatic lblHeader;
    CAtlStatic lblComboBoxEx;
    CAtlStatic lblMiniTab;
    std::vector<std::unique_ptr<CAtlStatic>> captions;
};

// Страница 2: ReBar, Toolbar, Progress, TrackBar, UpDown, календари и пр.
struct BarsPickersPage
{
    CAtlHexContainer host;
    CAtlReBar reBar;
    CAtlToolBar reBarToolBar;
    CAtlComboBox reBarCombo;
    CAtlToolBar standaloneToolBar;
    CAtlProgressBar progNormal, progPaused, progError, progMarquee;
    CAtlTrackBar trackHorz, trackVert;
    CAtlStatic lblTrackReadout;
    CAtlEdit upDownBuddy;
    CAtlUpDown upDown;
    CAtlDateTimePicker dtpDate, dtpTime;
    CAtlMonthCal monthCal;
    CAtlSysLink sysLink;
    CAtlHotKey hotKey;
    CAtlIPAddress ipAddress;
    CAtlAnimate animate;
    CAtlStatusBar nestedStatusBar;
    std::vector<std::unique_ptr<CAtlStatic>> captions;
};

// Страница 3: RichEdit и запуск popup/modal окон ATL.
struct RichEditPopupsPage
{
    CAtlHexContainer host;
    CAtlRichEdit20W richEdit20;
    CAtlRichEdit50W richEdit50;
    CAtlStatic lblRichEdit50;
    CAtlButton btnOpenListBoxPopup;
    CAtlButton chkUseAnimateWindow;
    CAtlButton btnShowTooltipPopup;
    CAtlButton btnTooltipTarget;
    CAtlButton btnOpenHexWindow;
    CAtlButton btnOpenHexModal;
    CAtlStatic lblPopupResult;
    std::vector<std::unique_ptr<CAtlStatic>> captions;
};

// Страница 4: ATL:<hex>, переименованный суперкласс и нестандартный WM_PAINT.
struct EdgeCasesPage
{
    CAtlHexContainer host;
    CAtlHexContainer nestedContainer;
    CAtlStatic nestedLabel;
    CAtlButton nestedButton;
    CAtlEdit nestedEdit;
    CAtlHexCanvas hexCanvas;
    CAtlButton chkDoubleBuffer;
    CAtlButton btnTriggerGetDc;
    CAtlButton btnTriggerCompatDc;
    CAtlCustomNamedClass customNamedCanvas;
    CAtlNamedSuperEdit namedSuperEdit;
    CAtlStatic customPaintStatic;
    CAtlHexButton hexNullSuperButton;
    std::vector<std::unique_ptr<CAtlStatic>> captions;
};

// Страница 5: обычные Win32-классы (эталон для сравнения с ATL:*).
struct NativeBaselinePage
{
    CAtlHexContainer host;
    HWND btnGroup = nullptr;
    HWND btnPush = nullptr;
    HWND btnCheck = nullptr;
    HWND btnRadio = nullptr;
    HWND lblStatic = nullptr;
    HWND edit = nullptr;
    HWND listBox = nullptr;
    HWND comboBox = nullptr;
    HWND listView = nullptr;
    HWND treeView = nullptr;
    HWND progress = nullptr;
    HWND trackBar = nullptr;
    HWND tab = nullptr;
    std::vector<HWND> captions;
};

// Страница 6: Class Inspector (перечисление классов, стилей, тем).
struct InspectorPage
{
    CAtlHexContainer host;
    CAtlListView listView;
    CAtlButton btnRefresh;
    CAtlButton btnCopyTsv;
    CAtlButton btnDebugDump;
    CAtlButton btnInvalidate;
    CAtlStatic lblSummary;
};

// Создаёт набор простых 32-bpp DIB-иконок (чистый GDI, без GDI+).
[[nodiscard]] HIMAGELIST CreateGalleryImageList(int cx, int cy) noexcept;

// Создаёт демонстрационный 32-bpp DIB-битмап для SS_BITMAP.
[[nodiscard]] wil::unique_hbitmap CreateGallerySampleBitmap(int w, int h) noexcept;

// Фабрики страниц.
void BuildStandardPage(StandardPage& page, HWND notifySink, UINT dpi, std::vector<ControlMeta>& metaOut);
void BuildCommonControlsPage(CommonControlsPage& page, HWND notifySink, HIMAGELIST himl, UINT dpi, std::vector<ControlMeta>& metaOut);
void BuildBarsPickersPage(BarsPickersPage& page, HWND notifySink, HIMAGELIST himl, UINT dpi, std::vector<ControlMeta>& metaOut);
void BuildRichEditPopupsPage(RichEditPopupsPage& page, HWND notifySink, UINT dpi, std::vector<ControlMeta>& metaOut);
void BuildEdgeCasesPage(EdgeCasesPage& page, HWND notifySink, UINT dpi, std::vector<ControlMeta>& metaOut);
void BuildNativeBaselinePage(NativeBaselinePage& page, HWND notifySink, HIMAGELIST himl, UINT dpi, std::vector<ControlMeta>& metaOut);
void BuildInspectorPage(InspectorPage& page, HWND notifySink, UINT dpi, std::vector<ControlMeta>& metaOut);

// Обновляет размеры адаптивных элементов на вкладках при изменении размера окна.
void ResizeCommonControlsPage(CommonControlsPage& page, int w, int h, UINT dpi) noexcept;
void ResizeBarsPickersPage(BarsPickersPage& page, int w, int h, UINT dpi) noexcept;
void ResizeRichEditPopupsPage(RichEditPopupsPage& page, int w, int h, UINT dpi) noexcept;
void ResizeEdgeCasesPage(EdgeCasesPage& page, int w, int h, UINT dpi) noexcept;
void ResizeNativeBaselinePage(NativeBaselinePage& page, int w, int h, UINT dpi) noexcept;
void ResizeInspectorPage(InspectorPage& page, int w, int h, UINT dpi) noexcept;

// Обработчики owner-draw (BS_OWNERDRAW и LBS_OWNERDRAWFIXED).
void HandleGalleryMeasureItem(MEASUREITEMSTRUCT* mis, UINT dpi) noexcept;
void HandleGalleryDrawItem(DRAWITEMSTRUCT* dis, UINT dpi) noexcept;

// Рекурсивное назначение шрифта дочерним окнам.
void ApplyFontRecursive(HWND root, HFONT font) noexcept;
