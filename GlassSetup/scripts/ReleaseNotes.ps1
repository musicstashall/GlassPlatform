# Pure release-note validation/formatting. No network, publication or Wiki writes.
# UTF-8 with BOM for Windows PowerShell 5.1 compatibility.
function Get-GlassReleaseNotes {
    param(
        [Parameter(Mandatory = $true)][string]$BuildNumber,
        [Parameter(Mandatory = $true)][string]$WikiText,
        [string]$PreviousTag = '',
        [string]$Repository = 'musicstashall/GlassPlatform'
    )
    if ($BuildNumber -notmatch '^2\.0\.0\.\d{4,5}$') { throw 'Некорректная версия для описания релиза.' }
    if ($Repository -ne 'musicstashall/GlassPlatform') { throw 'Некорректный репозиторий для описания релиза.' }
    if ($PreviousTag -and $PreviousTag -notmatch '^v\d+\.\d+\.\d+\.\d+$') { throw 'Некорректный тег предыдущего релиза.' }
    $details = Convert-GlassUnreleased -BuildNumber $BuildNumber -WikiText $WikiText
    $notes = $details.TrimEnd() + "`n`n[Detailed changelog](https://github.com/$Repository/wiki/Changelog-$BuildNumber)"
    if ($PreviousTag) {
        $notes += "`n`n[Full comparison](https://github.com/$Repository/compare/${PreviousTag}...v$BuildNumber)"
    }
    $notes += "`n`nOpenGlass: [official author releases](https://github.com/ALTaleX531/OpenGlass/releases)."
    $notes += "`nSecureUxTheme: [official author releases](https://github.com/namazso/SecureUxTheme/releases). Their installers are distributed by their respective authors."
    return $notes + "`n"
}

# Return a proposed page; never mutate the input or write remotely.
function Convert-GlassUnreleased {
    param([string]$BuildNumber, [string]$WikiText)
    if ($BuildNumber -notmatch '^2\.0\.0\.\d{4,5}$') { throw 'Некорректная версия журнала изменений.' }
    $versionPattern = '(?m)^##[ \t]+' + [regex]::Escape($BuildNumber) + '(?:[ \t]+-[ \t]+[^\r\n]+)?[ \t]*\r?$'
    if ([regex]::IsMatch($WikiText, $versionPattern)) { throw 'Версия уже есть в Wiki; проверьте её вручную.' }
    $pattern = '(?ms)^<!--[ \t]+Unreleased[ \t]+-->[ \t]*\r?\n(.*?)(?=^<!--[ \t]+Unreleased[ \t]+-->|^##[ \t]+|\z)'
    $sections = [regex]::Matches($WikiText, $pattern)
    if ($sections.Count -ne 1) { throw 'В Wiki должен быть ровно один раздел Unreleased.' }
    $section = $sections[0]
    if ([regex]::IsMatch($WikiText.Substring(0, $section.Index), '(?m)^##[ \t]+')) {
        throw 'Маркер Unreleased должен находиться перед всеми разделами второго уровня.'
    }
    $body = [regex]::Replace($section.Groups[1].Value, '(?s)<!--.*?-->', '')
    $body = [regex]::Replace($body, '(?m)^#{3,6}[ \t]+[^\r\n]*', '').Trim()
    if (-not $body) { throw 'Раздел Unreleased в Wiki пуст.' }
    if ($WikiText.Substring($section.Index + $section.Length).Trim()) {
        throw 'Страница Unreleased не должна содержать разделы опубликованных версий.'
    }
    return $section.Groups[1].Value.Trim() + "`n"
}

# All publication documents are rendered before any file is written.
function Get-GlassChangelogPages {
    param([string]$BuildNumber, [string]$WikiText, [string]$IndexText, [string]$SidebarText)
    $release = Convert-GlassUnreleased -BuildNumber $BuildNumber -WikiText $WikiText
    $marker = '<!-- releases -->'
    foreach ($text in @($IndexText, $SidebarText)) {
        if ([regex]::Matches($text, [regex]::Escape($marker)).Count -ne 1) {
            throw 'Навигация журнала должна содержать ровно один маркер releases.'
        }
        if ($text.Contains("(Changelog-$BuildNumber)")) { throw 'Релиз уже указан в навигации Wiki.' }
    }
    $link = "[$BuildNumber](Changelog-$BuildNumber)"
    return @{
        "Changelog-$BuildNumber.md" = $release
        'Changelog-Unreleased.md' = "<!-- Unreleased -->`n"
        'Changelog.md' = $IndexText.Replace($marker, $marker + "`n- $link")
        '_Sidebar.md' = $SidebarText.Replace($marker, $marker + "`n  - $link")
    }
}
