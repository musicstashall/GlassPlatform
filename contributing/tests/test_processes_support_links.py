"""Keep the Processes support topic free of an unrelated minidump destination."""
import re
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(path):
    return (ROOT / path).read_text(encoding='utf-8')


class ProcessesSupportLinksTests(unittest.TestCase):
    def test_processes_topic_keeps_only_the_process_configuration_links(self):
        catalog = read('GlassSettings/Services/GlassSupportCatalog.cs')
        topic = catalog.split('[typeof(Pages.ProcessesPage)]', 1)[1].split('[typeof(Pages.VisualStylesPage)]', 1)[0]
        links = re.findall(r'new\("(Support_Processes_[^"]+)", GlassSupportLinks\.(\w+)(?: \+ "([^"]+)")?\)', topic)
        self.assertEqual(links, [
            ('Support_Processes_How1', 'Registry', '#registry-effects'),
            ('Support_Processes_How2', 'Docs', '#glasssettings-indicators'),
            ('Support_Processes_Set1', 'Help', '#processes'),
            ('Support_Processes_Set2', 'Help', '#processes'),
        ])
        self.assertNotIn('Support_Processes_Set3', catalog)
        self.assertIn('GlassSupportLinks.Help + "#troubleshooting"', catalog)
        section = read('GlassSettings/Controls/SettingsSupportSection.xaml.cs')
        self.assertIn('GlassSupportCatalog.ForPage(pageType)', section)
        self.assertIn('GlassSettingsResources.Get("Support_ReportProblem")', section)
        self.assertIn('App.ShellWindow?.ShowFeedbackDialog()', section)

    def test_removed_label_has_no_orphaned_localizations(self):
        for language in ('ru-RU', 'en-US'):
            with self.subTest(language=language):
                tree = ET.parse(ROOT / 'GlassSettings' / 'Strings' / language / 'Resources.resw')
                keys = {data.attrib['name'] for data in tree.findall('./data')}
                self.assertTrue({'Support_Processes_Set1', 'Support_Processes_Set2', 'Support_ReportProblem'} <= keys)
                self.assertNotIn('Support_Processes_Set3', keys)


if __name__ == '__main__':
    unittest.main()
