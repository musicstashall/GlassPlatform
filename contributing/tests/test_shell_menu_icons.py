import struct
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SHELL = ROOT / 'GlassShellExt'


def read(name):
    return (SHELL / name).read_text(encoding='utf-8')


class ShellMenuIconsTests(unittest.TestCase):
    def test_resources_and_both_menu_paths_use_per_arch_state(self):
        resources = read('resource.rc')
        self.assertIn('IDI_GLASSSHELLEXT_PT_ENABLED ICON', resources)
        classic = read('DesktopShellMenu.cpp')
        modern = read('DesktopExplorerCommands.cpp')
        self.assertIn('IsPlatformToggleOn(arch)', classic)
        self.assertIn('IsPlatformToggleOn(kArch)', modern)
        self.assertIn('kShellExtToggleOnIconId : kShellExtToggleOffIconId', modern)
        actions = read('DesktopShellActions.cpp')
        self.assertIn('GS::QueryInjectLifecycleUi(arch) != GS::InjectLifecycleUi::Idle', actions)
        self.assertIn('const bool showEnable = !IsPlatformToggleOn(arch)', actions)
        self.assertIn('IsOpenGlassToggleOn()', classic)
        self.assertIn('IsOpenGlassToggleOn()', modern)
        self.assertIn('PP::QueryOpenGlassOrchestrationHostUiState() == OG::HostUiState::Running', actions)
        self.assertIn('if (IsOpenGlassToggleOn())', actions)

    def test_icons_have_small_and_large_layers(self):
        for name in ('app.ico', 'pt.ico', 'pt-enabled.ico'):
            with self.subTest(name=name):
                data = (SHELL / 'Resources' / name).read_bytes()
                self.assertEqual(struct.unpack_from('<HH', data), (0, 1))
                count = struct.unpack_from('<H', data, 4)[0]
                sizes = {(data[6 + i * 16] or 256, data[7 + i * 16] or 256)
                         for i in range(count)}
                self.assertTrue({(16, 16), (32, 32), (256, 256)} <= sizes)

    def test_parent_icon_matches_settings(self):
        self.assertEqual((SHELL / 'Resources/app.ico').read_bytes(),
                         (ROOT / 'GlassSettings/Assets/app.ico').read_bytes())


if __name__ == '__main__':
    unittest.main()
