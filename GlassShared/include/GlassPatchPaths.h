#pragma once

// Путь к пользовательским патчам классификации: %LOCALAPPDATA%\GlassPlatform\Patches.
// Общие константы для EntryRundll (прогрев кэша файлов при инжекте) и
// WndCompat::PatchLibrary (загрузка индекса). Держать в синхроне с
// GlassPatchStudio/Core/GlassPatchPaths.cs (контрактная проверка).
inline constexpr wchar_t kGlassPatchDirSuffix[] = L"GlassPlatform\\Patches";
inline constexpr wchar_t kGlassPatchFileExt[] = L".glasspatch";
inline constexpr wchar_t kGlassPatchSearchPattern[] = L"*.glasspatch";

// Лимиты загрузки (fail-open): превышение — файл пропускается, чтение обрывается.
inline constexpr unsigned kGlassPatchMaxFiles = 64;
inline constexpr unsigned long long kGlassPatchMaxFileBytes = 64ull * 1024;
inline constexpr unsigned long long kGlassPatchMaxTotalBytes = 4ull * 1024 * 1024;
