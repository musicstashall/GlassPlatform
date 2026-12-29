"""Portable update failure/interval wiring checks; no Windows registry or live HTTP."""
from pathlib import Path
from datetime import datetime, timezone
import xml.etree.ElementTree as ET
root = Path(__file__).resolve().parents[2]
read = lambda p: (root / p).read_text()
coordinator = read('GlassSettings/Services/ProductUpdateCoordinator.cs')
glass = read('GlassSettings/Services/GlassReleaseUpdateService.cs')
og = read('GlassSettings/Services/OpenGlassReleaseUpdateService.cs')
registry = read('GlassSettings/Core/Registry/GlassSettingsRegistry.GlassUpdate.cs')
common = read('GlassSettings/Core/Registry/GlassSettingsRegistry.cs')
assert 'ShouldShowOfflineNotice' not in coordinator and 'OfflineNoticeText' not in coordinator
for page in ('HomePage', 'SystemPage'):
    text = read(f'GlassSettings/Pages/{page}.xaml.cs')
    assert 'ShouldShowOfflineNotice' not in text and 'OfflineNoticeText' not in text
    assert 'ShouldShowGlassNotice' in text and 'ShouldShowOpenGlassNotice' in text
for language in ('ru-RU', 'en-US'):
    resources = ET.fromstring(read(f'GlassSettings/Strings/{language}/Resources.resw'))
    assert resources.find("data[@name='Home_UpdateCheckOffline']") is None
# Сеть и каталоги живут в GlassSettings.Native: неудача не обновляет LastCheckUtc
# и не стирает pending (следующий запуск повторит проверку), а coordinator
# только делегирует проверку в Native и показывает тосты.
native = read('GlassSettings/Native/UpdateCheckNative.cpp')
assert 'GlassSettings_RunUpdateCheck' in native
assert 'Glass catalog unreachable' in native and 'Glass catalog unreadable' in native
assert 'OpenGlass releases unreachable' in native and 'OpenGlass releases schema: expected array' in native
assert 'SecureUxTheme releases unreachable' in native and 'SecureUxTheme releases unsupported tag' in native
assert 'NativeHostInterop.RunUpdateCheck' in coordinator
assert 'TryFetchLatestAsync' not in coordinator and 'TryFetchChannelsAsync' not in coordinator
state = read('GlassSettings/Core/Registry/GlassSettingsRegistry.UpdateCheckState.cs')
# Миграций нет: прежние ISO-метки не читаются, единственный источник — структура.
assert 'ReadUpdateCheckUtc' not in state and 'ReadUpdateCheckUtc' not in registry
assert 'UpdateCheckState' in state and 'ToFileTimeUtc()' in state and 'FromFileTimeUtc' in state
assert 'unchecked((uint)utc.ToFileTimeUtc())' not in registry + common + state
assert 'LegacyStampKey' not in native and 'ParseLegacyOffersString' not in native
assert 'WriteUpdateStamp' in native and 'UpdateCheckState' in native
# Demonstrate the previous DWORD format could never retain a modern FILETIME.
now = datetime(2026, 11, 15, tzinfo=timezone.utc)
filetime = int((now - datetime(1601, 1, 1, tzinfo=timezone.utc)).total_seconds() * 10_000_000)
assert filetime > 0xFFFFFFFF and (filetime & 0xFFFFFFFF) / 10_000_000 < 430
assert datetime.fromisoformat(now.isoformat()) == now
print('PASS: no failure banners, real offers retained, diagnostics distinguish failures, full UTC timestamps for both products')
print('NOTE: contracts and reference time arithmetic only; Windows HTTP/registry not executed')
