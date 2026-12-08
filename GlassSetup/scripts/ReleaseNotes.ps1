# Pure release-note validation/formatting. No network, publication or Wiki writes.
# ASCII-only for Windows PowerShell 5.1 compatibility.
function Get-GlassReleaseNotes {
    param(
        [Parameter(Mandatory = $true)][string]$BuildNumber,
        [Parameter(Mandatory = $true)][string]$Summary,
        [Parameter(Mandatory = $true)][string]$WikiText,
        [string]$PreviousTag = '',
        [string]$Repository = 'musicstashall/GlassPlatform'
    )
    if ($BuildNumber -notmatch '^2\.0\.0\.\d{4,5}$') { throw 'Invalid release-note version.' }
    if ($Repository -ne 'musicstashall/GlassPlatform') { throw 'Unexpected release-note repository.' }
    if ($PreviousTag -and $PreviousTag -notmatch '^v\d+\.\d+\.\d+\.\d+$') { throw 'Invalid previous release tag.' }
    $Summary = $Summary.Trim()
    $points = [regex]::Matches($Summary, '(?m)^[-*][ \t]+\S')
    if ($Summary.Length -gt 3000 -or $points.Count -lt 2 -or $points.Count -gt 5) {
        throw 'Summary must contain 2..5 top-level bullet points and at most 3000 characters. Include important warnings here.'
    }
    $null = Convert-GlassUnreleased -BuildNumber $BuildNumber -WikiText $WikiText
    $notes = $Summary + "`n`n[Detailed changelog](https://github.com/$Repository/wiki/Changelog-$BuildNumber)"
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
    if ($BuildNumber -notmatch '^2\.0\.0\.\d{4,5}$') { throw 'Invalid changelog version.' }
    $versionPattern = '(?m)^##[ \t]+' + [regex]::Escape($BuildNumber) + '(?:[ \t]+-[ \t]+[^\r\n]+)?[ \t]*\r?$'
    if ([regex]::IsMatch($WikiText, $versionPattern)) { throw 'Version already exists in Wiki; inspect it manually.' }
    $pattern = '(?ms)^<!--[ \t]+Unreleased[ \t]+-->[ \t]*\r?\n(.*?)(?=^<!--[ \t]+Unreleased[ \t]+-->|^##[ \t]+|\z)'
    $sections = [regex]::Matches($WikiText, $pattern)
    if ($sections.Count -ne 1) { throw 'Wiki must contain exactly one Unreleased section.' }
    $section = $sections[0]
    if ([regex]::IsMatch($WikiText.Substring(0, $section.Index), '(?m)^##[ \t]+')) {
        throw 'Unreleased marker must precede all level-two sections.'
    }
    $body = [regex]::Replace($section.Groups[1].Value, '(?s)<!--.*?-->', '')
    $body = [regex]::Replace($body, '(?m)^#{3,6}[ \t]+[^\r\n]*', '').Trim()
    if (-not $body) { throw 'Wiki Unreleased section is empty.' }
    if ($WikiText.Substring($section.Index + $section.Length).Trim()) {
        throw 'Unreleased page must not contain historical sections.'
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
            throw 'Changelog navigation must contain exactly one releases marker.'
        }
        if ($text.Contains("(Changelog-$BuildNumber)")) { throw 'Release already listed in Wiki.' }
    }
    $link = "[$BuildNumber](Changelog-$BuildNumber)"
    return @{
        "Changelog-$BuildNumber.md" = $release
        'Changelog-Unreleased.md' = "<!-- Unreleased -->`n"
        'Changelog.md' = $IndexText.Replace($marker, $marker + "`n- $link")
        '_Sidebar.md' = $SidebarText.Replace($marker, $marker + "`n  - $link")
    }
}
