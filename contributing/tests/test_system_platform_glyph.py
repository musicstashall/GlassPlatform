"""Keep the System page's Glass Platform icon aligned with Glass Settings navigation."""
import pathlib
import re
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]


class SystemPlatformGlyphTest(unittest.TestCase):
    def test_platform_rows_share_glass_navigation_glyph(self):
        nav = (ROOT / 'GlassSettings/MainWindow.xaml.cs').read_text(encoding='utf-8')
        page = (ROOT / 'GlassSettings/Pages/SystemPage.xaml.cs').read_text(encoding='utf-8')
        glyphs = (ROOT / 'GlassSettings/Controls/SettingsSectionGlyphs.cs').read_text(encoding='utf-8')
        self.assertIn('public const string GlassSettingsNavigation = "\\uEC26";', glyphs)
        self.assertRegex(nav, r'AddNav\("glass",\s*GlassSettingsResources\.Get\("NavGlass"\),\s*SettingsSectionGlyphs\.GlassSettingsNavigation\)')
        rows = re.findall(r'NavHost\.AddNavigateSection\(\s*"glass",(.*?)canNavigate:', page, re.DOTALL)
        self.assertEqual(len(rows), 2)
        for row in rows:
            self.assertIn('SettingsSectionGlyphs.GlassSettingsNavigation', row)


if __name__ == '__main__':
    unittest.main()
