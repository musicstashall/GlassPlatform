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
    $pattern = '(?ms)^##[ \t]+' + [regex]::Escape($BuildNumber) + '(?:[ \t]+-[ \t]+[^\r\n]+)?[ \t]*\r?\n(.*?)(?=^##[ \t]+|\z)'
    $sections = [regex]::Matches($WikiText, $pattern)
    if ($sections.Count -ne 1) { throw "Wiki Changelog must contain exactly one section for $BuildNumber." }
    $body = [regex]::Replace($sections[0].Groups[1].Value, '(?s)<!--.*?-->', '')
    $body = [regex]::Replace($body, '(?m)^#{3,6}[ \t]+[^\r\n]*', '').Trim()
    if (-not $body) { throw "Wiki Changelog section for $BuildNumber is empty." }
    $anchor = $BuildNumber.Replace('.', '')
    $notes = $Summary + "`n`n[Detailed changelog](https://github.com/$Repository/wiki/Changelog#$anchor)"
    if ($PreviousTag) {
        $notes += "`n`n[Full comparison](https://github.com/$Repository/compare/${PreviousTag}...v$BuildNumber)"
    }
    return $notes + "`n"
}
