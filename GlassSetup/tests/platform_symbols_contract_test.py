"""Portable wiring checks. Run platform_symbols_tests.ps1 on Windows for behavior."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
MSI = ROOT / 'GlassSetup/msi'


class PlatformSymbolsContract(unittest.TestCase):
    def test_powershell_variable_delimiter_before_colon(self):
        # An unbraced "$Architecture:" is a parser error, not interpolation.
        source = (MSI / 'scripts/Stage-PlatformSymbols.ps1').read_text()
        self.assertIn('GlassSymbols ${Architecture}: validated', source)
        self.assertNotIn('$Architecture:', source)

    def test_projects_and_architecture_phases(self):
        solution = (ROOT / 'GlassProject.sln').read_text()
        codes = set()
        for arch in ('x64', 'x86'):
            project = ET.parse(MSI / f'GlassSymbols-{arch}.wixproj').getroot()
            imports = [x.attrib['Project'] for x in project.findall('Import')]
            self.assertEqual(imports, ['Sdk.props', 'Sdk.targets', 'PlatformSymbols.targets'])
            guid = project.findtext('./PropertyGroup/ProjectGuid')
            code = project.findtext('./PropertyGroup/GlassMsiProductCode')
            self.assertNotIn(code, codes)
            codes.add(code)
            self.assertIn(f'{guid}.Release|{arch}.Build.0 = Release|{arch}', solution)
            other = 'x86' if arch == 'x64' else 'x64'
            self.assertNotIn(f'{guid}.Release|{other}.Build.0', solution)
            self.assertNotIn(f'{guid}.Debug|{arch}.Build.0', solution)

    def test_unique_upgrade_families_and_setup_wiring(self):
        seen = set()
        for project_path in MSI.glob('*.wixproj'):
            code = (ET.parse(project_path).getroot().findtext('./PropertyGroup/GlassUpgradeCode') or ET.parse(project_path).getroot().findtext('./PropertyGroup/SymbolsUpgradeCode'))
            if not code:
                continue
            self.assertNotIn(code.upper(), seen, str(project_path))
            seen.add(code.upper())
        acquisition = (ROOT / 'GlassSetup/src/InstallSupport/GlassPackageAcquisition.cpp').read_text()
        publisher = (ROOT / 'GlassSetup/scripts/New-ReleaseCatalog.ps1').read_text()
        for arch, row in (('x64', 'symbols64'), ('x86', 'symbols32')):
            project = ET.parse(MSI / f'GlassSymbols-{arch}.wixproj').getroot()
            upgrade = project.findtext('./PropertyGroup/SymbolsUpgradeCode').strip('{}')
            self.assertIn(upgrade, acquisition)
            self.assertIn(upgrade, publisher)
            self.assertIn(row, publisher)
        main = (ROOT / 'GlassSetup/src/main.cpp').read_text()
        self.assertIn('GlassProducts::SymbolsUpdateOffer(rep&&rep->installed,hasUpdate)', main)
        for row in ('symbols64', 'symbols32'):
            self.assertRegex(main, rf'item\(L"{row}",[^;]+false,[^;]+&inspect_\.{row}\);')
        rollback = (ROOT / 'GlassSetup/src/InstallSupport/GlassInstallRollback.cpp').read_text()
        fragment = rollback[rollback.index('const auto symbolsBackup='):rollback.index('GlassInstallLog::LineFormat(L"Rollback snapshot')]
        self.assertEqual(fragment.count('.pdb"'), 8)
        self.assertNotIn('CopyTree(', fragment)

    def test_native_symbol_titles_use_win32_string_pointer(self):
        main = (ROOT / 'GlassSetup/src/main.cpp').read_text()
        for arch in ('64', '32'):
            call = f'SetWindowTextW(componentSymbols{arch}_,Text(IDS_COMP_SYMBOLS{arch}_TITLE).c_str());'
            self.assertIn(call, main)
        self.assertNotRegex(main, r'SetWindowTextW\([^,]+,\s*Text\([^)]*\)\s*\)')

    def test_no_offer_card_is_explicitly_unavailable(self):
        main = (ROOT / 'GlassSetup/src/main.cpp').read_text()
        self.assertIn('const bool packageUnavailable=catalogProduct&&!hidden&&!disabled&&!applySupported&&targetVersion.empty();', main)
        self.assertIn('packageUnavailable?L"true":L"false"', main)
        retry = main[main.index('    void RetryProductCatalog()'):main.index('    void RetryVendorMetadata(')]
        self.assertIn('GlassPackageAcquisition::PrepareCatalogRetry();', retry)
        self.assertIn('inspectIn.inspectSources=true;', retry)
        self.assertIn('GlassProductInspect::Run(inspectIn)', retry)
        self.assertNotIn('selection_.', retry)

    def test_content_and_identity_gates(self):
        source = (MSI / 'scripts/Stage-PlatformSymbols.ps1').read_text()
        source.encode('ascii')
        modules = re.search(r'\$modules = @\((.*?)\)', source, re.S)[1]
        self.assertEqual(len(re.findall(r"'[^']+'", modules)), 8)
        for unwanted in ('OpenGlass', 'SecureUxTheme', 'GlassSettings', 'vc143'):
            self.assertNotIn(unwanted, modules)
        for gate in ('[GlassSymbolIdentity]::Verify', '-Algorithm SHA256', '$old.fingerprint',
                     '$old.msiSha256', '$old.harvestSha256', '-not $Force',
                     'Remove-Item -LiteralPath $stage', 'Build outputs changed during symbols staging'):
            self.assertIn(gate, source)
        self.assertLess(source.index('[GlassSymbolIdentity]::Verify'),
                        source.index('Remove-Item -LiteralPath $stage'))
        cs = (MSI / 'scripts/GlassSymbolIdentity.cs').read_text()
        for gate in ('pe.Guid != symbols.Guid', 'pe.Age != symbols.Age',
                     'Wrong PE architecture', 'Missing RSDS PDB identity', 'Not an MSF 7 PDB'):
            self.assertIn(gate, cs)

    def test_incremental_dispatch_and_clean(self):
        tree = ET.parse(MSI / 'PlatformSymbols.targets').getroot()
        targets = {t.attrib['Name']: t for t in tree.findall('Target')}
        dispatch = targets['GlassSymbolsDispatchBuild']
        self.assertEqual(dispatch.find('CallTarget').attrib['Condition'], "'$(SymbolsCurrent)' != 'true'")
        self.assertIn('GlassPreparePlatformSymbols', dispatch.attrib['DependsOnTargets'])
        self.assertEqual(targets['GlassSymbolsForceRebuild'].attrib['BeforeTargets'], 'BeforeRebuild')
        self.assertEqual(targets['GlassCommitPlatformSymbols'].attrib['DependsOnTargets'], 'GlassSignAfterBuild')
        self.assertIn('-Commit', targets['GlassCommitPlatformSymbols'].find('Exec').attrib['Command'])
        self.assertEqual(targets['GlassCleanPlatformSymbols'].attrib['AfterTargets'], 'Clean')

    def test_symbol_package_does_not_own_binaries(self):
        tree = ET.parse(MSI / 'PlatformSymbolsPackage.wxs').getroot()
        ns = {'w': 'http://wixtoolset.org/schemas/v4/wxs'}
        package = tree.find('w:Package', ns)
        self.assertEqual(package.attrib['Scope'], 'perMachine')
        self.assertEqual(package.find('w:Feature/w:ComponentGroupRef', ns).attrib['Id'], 'GlassPlatformSymbols')
        self.assertFalse(package.findall('.//w:CustomAction', ns))
        self.assertFalse(package.findall('.//w:File', ns))
        self.assertFalse(package.findall('.//w:RegistryValue', ns))
        ET.parse(MSI / 'Directory.Build.props')


if __name__ == '__main__':
    unittest.main()
