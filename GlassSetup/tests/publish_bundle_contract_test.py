"""Source-level safety gates; not an end-to-end Windows/GitHub publication test."""
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[2]


class PublishBundleContract(unittest.TestCase):
    def test_safety_gates(self):
        source = (ROOT / 'GlassSetup/scripts/Publish-GlassBundle.ps1').read_text(encoding='utf-8')
        source.encode('ascii')  # Windows PowerShell 5.1 without BOM
        for text in ('-Mode Verify -Policy Require', '-RequireFiles',
                     "'--draft'", "'--draft=false'", '[switch]$CheckOnly',
                     'Bundle/MSI version mismatch', 'Get-FileHash',
                     'already exists', 'Working tree must be clean',
                     'New-ReleaseCatalog.ps1', 'payloadVersion'):
            self.assertIn(text, source)
        packages = source.index("Invoke-Gh (@('release','upload'")
        catalog = source.index("Invoke-Gh @('release','upload',$tag,$manifestPath")
        download = source.index("Invoke-Gh @('release','download'")
        verify = source.index('Uploaded SHA-256 mismatch')
        publish = source.index("Invoke-Gh @('release','edit'")
        self.assertLess(packages, catalog)
        self.assertLess(catalog, download)
        self.assertLess(download, verify)
        self.assertLess(verify, publish)
        self.assertLess(source.index('if ($CheckOnly)'), packages)
        self.assertNotIn('--clobber', source)
        self.assertNotIn('-Mode Sign', source)


if __name__ == '__main__':
    unittest.main()
