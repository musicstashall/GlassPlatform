#pragma once

#pragma warning(push)
#pragma warning(disable : 4458) // сокрытие члена класса в ATL/Win32 заголовках
#pragma warning(disable : 4514) // неиспользуемая inline-функция удалена

#include <windows.h>
#include <windowsx.h>
#include <commctrl.h>
#include <richedit.h>
#include <uxtheme.h>
#include <vssym32.h>
#include <dwmapi.h>
#include <shellapi.h>
#include <objbase.h>

#include <algorithm>
#include <array>
#include <cstdint>
#include <cstdio>
#include <functional>
#include <memory>
#include <string>
#include <string_view>
#include <unordered_map>
#include <utility>
#include <vector>

#include <atlbase.h>
#include <atlwin.h>

#include <wil/common.h>
#include <wil/resource.h>

#pragma warning(pop)
