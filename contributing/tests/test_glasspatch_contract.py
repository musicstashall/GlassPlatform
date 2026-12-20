#!/usr/bin/env python3
"""Cross-project contracts for Phase 0 .glasspatch patches + GlassPatchStudio.

Portable (no msbuild): checks flag parity C++/C#, export surface, project/sln
registration, path constants parity, ControlKind enum <-> X-macro, EntryRundll
flag wiring, docs rows, and the Studio skeleton invariants.
"""

from pathlib import Path
import re
import unittest


ROOT = Path(__file__).resolve().parents[2]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8")


def function(source: str, signature: str) -> str:
    start = source.index(signature)
    brace = source.index("{", start)
    depth = 0
    for index in range(brace, len(source)):
        if source[index] == "{":
            depth += 1
        elif source[index] == "}":
            depth -= 1
            if depth == 0:
                return source[start : index + 1]
    raise AssertionError(f"unclosed function: {signature}")


def control_kind_names() -> list[str]:
    src = read("WndCompat/Tracker/WindowClassifier.h")
    start = src.index("enum class ControlKind")
    block = src[start : src.index("};", start)]
    names: list[str] = []
    for line in block.splitlines()[1:]:
        line = re.sub(r"//.*$", "", line).strip().rstrip(",")
        if not line or line.startswith("[[nodiscard]]") or line.startswith("friend"):
            continue
        match = re.match(r"^([A-Za-z_][A-Za-z0-9_]*)\s*(=.*)?$", line)
        if match:
            names.append(match.group(1))
    return names


def patch_kind_x_macro_names() -> list[str]:
    src = read("WndCompat/Patch/PatchLibrary.cpp")
    marker = "#define WNDCOMPAT_PATCH_KINDS(X)"
    lines = src[src.index(marker) :].splitlines()
    block: list[str] = []
    for line in lines:
        block.append(line)
        if not line.rstrip().endswith("\\"):
            break
    return re.findall(r"X\(([A-Za-z0-9_]+)\)", "\n".join(block))


class GlassPatchFlagContractTests(unittest.TestCase):
    def test_reload_flag_parity_cpp_and_csharp(self) -> None:
        header = read("GlassShared/include/ReloadRenderFlags.h")
        csharp = read("GlassSettings/Core/Platform/ReloadRenderFlags.cs")

        self.assertIn("kReloadRenderFlagPatches = 0x00000800u", header)
        self.assertRegex(csharp, r"public const uint Patches = 0x00000800;")

        # Флаг намеренно не входит в All ни на одной стороне.
        cpp_all = re.search(r"kReloadRenderFlagAll\s*=(.*?);", header, re.S)
        self.assertIsNotNone(cpp_all)
        self.assertNotIn("kReloadRenderFlagPatches", cpp_all.group(1))
        cs_all = re.search(r"public const uint All = ([^;]+);", csharp)
        self.assertIsNotNone(cs_all)
        self.assertNotIn("Patches", cs_all.group(1))

        # Studio шлёт тот же бит.
        studio = read("GlassPatchStudio/Core/PlatformReload.cs")
        self.assertIn("FlagPatches = 0x00000800", studio)

    def test_reload_patches_export_in_cpp_and_def(self) -> None:
        source = read("WndCompat/WndCompat.cpp")
        def_file = read("WndCompat/WndCompat.def")
        self.assertIn(
            "__declspec(dllexport) void WINAPI WndCompat_ReloadPatches() noexcept",
            source,
        )
        export = function(source, "__declspec(dllexport) void WINAPI WndCompat_ReloadPatches()")
        self.assertIn("PatchLibrary::Load()", export)
        self.assertIn("WndCompat_ReloadPatches", def_file)
        # .def: экспорт добавлен после последнего существующего.
        lines = [line.strip() for line in def_file.splitlines() if line.strip()]
        self.assertEqual(lines[-1], "WndCompat_ReloadPatches")

    def test_classify_consult_slot_after_hard_block_before_atl(self) -> None:
        source = read("WndCompat/Tracker/WindowClassifier.cpp")
        self.assertIn('#include "Patch/PatchLibrary.h"', source)
        self.assertIn("WndCompat::PatchLibrary::HasRules()", source)
        self.assertIn("WndCompat::PatchLibrary::TryClassify(hwnd, cls)", source)
        self.assertLess(
            source.index("if (IsHardBlockedClass(cls))"),
            source.index("WndCompat::PatchLibrary::TryClassify"),
        )
        self.assertLess(
            source.index("WndCompat::PatchLibrary::TryClassify"),
            source.index("IsAtlWtlNoiseOrUnknown(cls)"),
        )
        # Runtime-гарды consult-слота.
        for guard in (
            "!IsTrayWindow(cls)",
            "!IsUnderShellDesktopOrTrayRoot(hwnd)",
            "!Shared::ExplorerCompatHostPolicy::IsHostWindowClass(cls)",
            '!Equals(cls, L"DropDown")',
            '!Equals(cls, L"#32768")',
        ):
            self.assertIn(guard, source)

    def test_initialize_loads_patches_before_winevent_hook(self) -> None:
        source = read("WndCompat/WndCompat.cpp")
        init = function(source, "void Initialize(Shared::InjectionMode mode)")
        self.assertIn("PatchLibrary::Load()", init)
        self.assertLess(init.index("InstallGuiMessageHook(tid);"), init.index("PatchLibrary::Load()"))
        self.assertLess(init.index("PatchLibrary::Load()"), init.index("WinEventHook_Initialize(mode)"))


class GlassPatchProjectRegistrationTests(unittest.TestCase):
    def test_wndcompat_vcxproj_registers_patch_sources_with_pch_off(self) -> None:
        vcxproj = read("WndCompat/WndCompat.vcxproj")
        self.assertRegex(
            vcxproj,
            re.compile(
                r'<ClCompile Include="Patch\\PatchSchema\.cpp">\s*'
                r"<PrecompiledHeader>NotUsing</PrecompiledHeader>\s*</ClCompile>"
            ),
        )
        self.assertIn('<ClCompile Include="Patch\\PatchLibrary.cpp" />', vcxproj)
        self.assertIn('<ClInclude Include="Patch\\PatchLibrary.h" />', vcxproj)
        self.assertIn('<ClInclude Include="Patch\\PatchSchema.h" />', vcxproj)

        filters = read("WndCompat/WndCompat.vcxproj.filters")
        self.assertIn('<Filter Include="Patch">', filters)
        for item in (
            "Patch\\PatchLibrary.cpp",
            "Patch\\PatchSchema.cpp",
            "Patch\\PatchLibrary.h",
            "Patch\\PatchSchema.h",
        ):
            self.assertRegex(
                filters,
                re.compile(
                    rf'<{("ClCompile" if item.endswith(".cpp") else "ClInclude")} '
                    rf'Include="{re.escape(item)}">\s*<Filter>Patch</Filter>'
                ),
            )

    def test_glassshared_registers_glasspatchpaths_header(self) -> None:
        vcxproj = read("GlassShared/GlassShared.vcxproj")
        filters = read("GlassShared/GlassShared.vcxproj.filters")
        self.assertIn('<ClInclude Include="include\\GlassPatchPaths.h" />', vcxproj)
        self.assertRegex(
            filters,
            re.compile(
                r'<ClInclude Include="include\\GlassPatchPaths\.h">\s*'
                r"<Filter>include</Filter>"
            ),
        )

    def test_glasssetup_registers_mock_tests(self) -> None:
        vcxproj = read("GlassSetup/GlassSetup.vcxproj")
        self.assertIn('<None Include="tests\\glasspatch_schema_mock.py" />', vcxproj)
        self.assertIn('<None Include="tests\\glasspatch_schema_tests.cpp" />', vcxproj)

    def test_solution_registers_glasspatchstudio(self) -> None:
        sln = read("GlassProject.sln")
        guid = "{9B4E2D71-5C3A-4F8E-B26D-8E1A7C4F0D93}"
        self.assertIn(
            f'Project("{{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}}") = "GlassPatchStudio", '
            f'"GlassPatchStudio\\GlassPatchStudio.csproj", "{guid}"',
            sln,
        )
        # 12 строк конфигураций (Debug/Release x AnyCPU/x64/x86, ActiveCfg+Build.0).
        rows = [line for line in sln.splitlines() if line.startswith(f"\t\t{guid}.")]
        self.assertEqual(len(rows), 12)
        self.assertIn(f"\t\t{guid}.Debug|x64.Build.0 = Debug|x64", rows)
        self.assertIn(f"\t\t{guid}.Release|x86.Build.0 = Release|x86", rows)

    def test_glasspatchstudio_exe_is_always_trusted(self) -> None:
        source = read("GlassCompat/DllMain.cpp")
        trusted = function(source, "bool GateIsAlwaysTrusted(const wchar_t* exeName)")
        self.assertIn('L"GlassPatchStudio.exe",', trusted)


class GlassPatchStringParityTests(unittest.TestCase):
    def test_patch_directory_and_extension_parity(self) -> None:
        header = read("GlassShared/include/GlassPatchPaths.h")
        studio = read("GlassPatchStudio/Core/GlassPatchPaths.cs")

        h_dir = re.search(r'kGlassPatchDirSuffix\[\] = L"([^"]+)"', header)
        cs_dir = re.search(r'DirSuffix = @"([^"]+)"', studio)
        self.assertIsNotNone(h_dir)
        self.assertIsNotNone(cs_dir)
        # C++: "GlassPlatform\\Patches" (экранировано) == C#: @"GlassPlatform\Patches".
        self.assertEqual(h_dir.group(1).replace("\\\\", "\\"), cs_dir.group(1))

        self.assertIn('kGlassPatchFileExt[] = L".glasspatch"', header)
        self.assertIn('FileExtension = ".glasspatch"', studio)
        self.assertIn("kGlassPatchSearchPattern", header)

        # Строки каталога есть в коде загрузчика и прогрева.
        loader = read("WndCompat/Patch/PatchLibrary.cpp")
        self.assertIn("kGlassPatchDirSuffix", loader)
        self.assertIn("kGlassPatchSearchPattern", loader)
        entry = read("GlassCompat/src/EntryRundll.cpp")
        self.assertIn("kGlassPatchDirSuffix", entry)
        self.assertIn("kGlassPatchSearchPattern", entry)

    def test_control_kind_enum_matches_x_macro(self) -> None:
        enum_names = control_kind_names()
        x_names = patch_kind_x_macro_names()
        self.assertEqual(len(enum_names), 58)
        self.assertEqual(enum_names, x_names)


class GlassPatchRuntimeWiringTests(unittest.TestCase):
    def test_entry_rundll_flag_and_branch_order(self) -> None:
        source = read("GlassCompat/src/EntryRundll.cpp")
        self.assertIn("kReloadRenderFlagPatches", source)
        self.assertIn('cmd.find(L"/reloadRenderPatches")', source)
        # Ветка Patches обязана предшествовать ветке isReloadRender
        # ("/reloadRenderPatches" содержит "/reloadRender" как подстроку).
        self.assertLess(source.index("if (isReloadPatches)"), source.index("if (isReloadRender)"))
        branch = function(source, "if (isReloadPatches)")
        self.assertIn("SignalReloadRender(kReloadRenderFlagPatches)", branch)
        self.assertIn("StopLogClientForShortLivedMain()", branch)

    def test_entry_rundll_prewarm_after_attach_gate(self) -> None:
        source = read("GlassCompat/src/EntryRundll.cpp")
        self.assertIn("void PrewarmGlassPatchFiles() noexcept", source)
        self.assertLess(
            source.index("void PrewarmGlassPatchFiles()"),
            source.index("PrewarmGlassPatchFiles();"),
        )
        self.assertLess(
            source.index("WriteAttachGateFile();"),
            source.index("PrewarmGlassPatchFiles();"),
        )
        prewarm = function(source, "void PrewarmGlassPatchFiles()")
        self.assertIn("FindFirstFileW", prewarm)
        self.assertIn("ReadFile", prewarm)
        self.assertIn("CloseHandle", prewarm)

    def test_glasscompat_guithread_patches_block(self) -> None:
        source = read("GlassCompat/src/GlassCompat.cpp")
        self.assertIn("kReloadRenderFlagPatches", source)
        self.assertIn('GetProcAddress(hWndCompat, "WndCompat_ReloadPatches")', source)
        # Блок Patches идёт после AttachList.
        self.assertLess(
            source.index("ReloadAttachListFromRegistry();"),
            source.index("kReloadRenderFlagPatches"),
        )

    def test_patch_library_load_and_fail_open_surface(self) -> None:
        source = read("WndCompat/Patch/PatchLibrary.cpp")
        header = read("WndCompat/Patch/PatchLibrary.h")
        self.assertIn("void Load() noexcept", header)
        self.assertIn("HasRules()", header)
        self.assertIn("TryClassify", header)
        self.assertIn("std::atomic<bool> g_hasRules", source)
        self.assertIn("g_hasRules.load(std::memory_order_acquire)", source)
        self.assertIn("catch (...)", source)
        self.assertIn("IsProtectedClass", source)
        self.assertIn("kGlassPatchMaxFiles", source)
        self.assertIn("kGlassPatchMaxFileBytes", source)
        self.assertIn("kGlassPatchMaxTotalBytes", source)

    def test_patch_schema_is_win32_free(self) -> None:
        def code_only(text: str) -> str:
            # Комментарии могли упоминать Win32/DebugLog — смотрим только код.
            return "\n".join(re.sub(r"//.*$", "", line) for line in text.splitlines())

        source = code_only(read("WndCompat/Patch/PatchSchema.cpp"))
        header = code_only(read("WndCompat/Patch/PatchSchema.h"))
        for unit in (source, header):
            self.assertNotIn("windows.h", unit)
            self.assertNotIn("DebugLog", unit)
            self.assertNotIn("WndPch", unit)
        self.assertIn("kMaxDepth = 32", source)
        self.assertIn("duplicate key", source)
        self.assertIn("unknown key", source)


class GlassPatchStudioSkeletonTests(unittest.TestCase):
    def test_manifest_is_asinvoker(self) -> None:
        manifest = read("GlassPatchStudio/app.manifest")
        self.assertIn('level="asInvoker"', manifest)
        self.assertNotIn("requireAdministrator", manifest)
        self.assertIn("PerMonitorV2", manifest)

    def test_csproj_core_properties(self) -> None:
        csproj = read("GlassPatchStudio/GlassPatchStudio.csproj")
        self.assertIn("DISABLE_XAML_GENERATED_MAIN", csproj)
        self.assertIn('Microsoft.WindowsAppSDK" Version="2.1.3"', csproj)
        self.assertIn("<StackReserveSize>4194304</StackReserveSize>", csproj)
        self.assertIn("<WindowsPackageType>None</WindowsPackageType>", csproj)
        # Studio не тащит настройки/векторы/MSI-цепочку GlassSettings.
        for banned in ("SettingsControls", "System.Drawing", "TrimWasdk", "CopyXbf", "UiLanguageCatalog"):
            self.assertNotIn(banned, csproj)

    def test_single_instance_uses_wm_app_a04_and_bitness_mutex(self) -> None:
        source = read("GlassPatchStudio/SingleInstance.cs")
        self.assertIn("WmGlassPatchStudioActivate = 0x8000 + 0xA04", source)
        self.assertIn('"GlassPatchStudio.Instance.Mutex.x64"', source)
        self.assertIn('"GlassPatchStudio.Instance.Mutex.x86"', source)
        # 0xA04 не занят GlassSettings (там 0xA03).
        settings = read("GlassSettings/SingleInstance.cs")
        self.assertIn("0x8000 + 0xA03", settings)
        self.assertNotIn("0xA04", settings)

    def test_navigation_pages_registered(self) -> None:
        window = read("GlassPatchStudio/MainWindow.xaml")
        for tag in ("patches", "analyze", "catalog"):
            self.assertIn(f'Tag="{tag}"', window)
        self.assertIn("NavigationView", window)
        self.assertIn('x:Name="PageHost"', window)

    def test_patches_page_atomic_save_and_signal(self) -> None:
        source = read("GlassPatchStudio/Pages/PatchesPage.xaml.cs")
        self.assertIn(".tmp", source)
        self.assertIn("File.Move(tmp, _currentFile, overwrite: true)", source)
        self.assertIn("PlatformReload.FlagPatches", source)
        self.assertIn("IsAnyGlassPlatformRunning()", source)

    def test_docs_rows_present(self) -> None:
        wiki = read("docs/wiki/05-window-classifier.md")
        self.assertRegex(wiki, r"(?m)^\| 1a \| .*\.glasspatch")
        agents = read("AGENTS.md")
        self.assertIn(
            "| GlassPatchStudio | [GlassPatchStudio/README.md](GlassPatchStudio/README.md) | — |",
            agents,
        )
        wnd_readme = read("WndCompat/README.md")
        self.assertIn("## User classification patches", wnd_readme)
        self.assertLess(
            wnd_readme.index("## User classification patches"),
            wnd_readme.index("## Documentation"),
        )


if __name__ == "__main__":
    unittest.main()
