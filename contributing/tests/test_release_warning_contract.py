import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2] / 'GlassSettings'


def read(path):
    return (ROOT / path).read_text(encoding='utf-8')


class ReleaseWarningContractTests(unittest.TestCase):
    def test_windbg_older_windows_retains_installed_location_fallback(self):
        source = read('Services/WinDbgInstallerService.cs')
        guard = source.index('if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))')
        installed_path = source.index('best.InstalledPath', guard)
        fallback = source.index('best.InstalledLocation?.Path', installed_path)
        self.assertLess(guard, installed_path)
        self.assertLess(installed_path, fallback)
        self.assertIn('if (string.IsNullOrWhiteSpace(installPath))', source[installed_path:fallback])

    def test_immutable_theme_entry_uses_one_time_binding(self):
        model = read('Services/VisualStyleTileModel.cs')
        xaml = read('Pages/VisualStylesPage.xaml')
        self.assertIn('VisualStyleThemeEntry Entry { get; init; }', model)
        self.assertIn('Entry="{x:Bind Entry}"', xaml)
        self.assertIn('ThemeItems.ItemsSource = models', read('Pages/VisualStylesPage.xaml.cs'))

    def test_symbol_filename_must_be_present_and_match(self):
        source = read('Services/GlassSymbolDownloadService.cs')
        start = source.index('internal static bool TryParseSymbolAssetFromCatalog(')
        end = source.index('private static async Task', start)
        parser = source[start:end]
        self.assertIn('|| file is null', parser)
        self.assertIn('!string.Equals(file, expectedFile, StringComparison.Ordinal)', parser)


if __name__ == '__main__':
    unittest.main()
