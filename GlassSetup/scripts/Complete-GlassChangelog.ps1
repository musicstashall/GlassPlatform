#Requires -Version 5.1
# Finalize Wiki only after a public release. Safe to retry with the SAME revision.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$BuildNumber,
    [Parameter(Mandatory = $true)][string]$ExpectedWikiRevision
)
$ErrorActionPreference = 'Stop'
$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
if ($BuildNumber -notmatch '^2\.0\.0\.\d{4,5}$') { throw 'Некорректная версия.' }
if ($ExpectedWikiRevision -notmatch '^[a-f0-9]{40}$') { throw 'Ожидается полный SHA коммита Wiki.' }
. (Join-Path $PSScriptRoot 'ReleaseNotes.ps1')
function Git-Wiki([string[]]$Arguments) {
    $result = & git @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Ошибка Git для Wiki: $($Arguments -join ' ')" }
    return $result
}
$release = & gh api "repos/musicstashall/GlassPlatform/releases/tags/v$BuildNumber"
if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить опубликованный релиз.' }
$release = ($release -join "`n") | ConvertFrom-Json
if ($release.draft -or -not $release.published_at) { throw 'Релиз не опубликован; Wiki не изменена.' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
$work = Join-Path $root ('.claude\tmp\wiki-finalize-' + [guid]::NewGuid().ToString('N'))
$utf8 = [Text.UTF8Encoding]::new($false, $true)
try {
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    Git-Wiki @('clone','--quiet','https://github.com/musicstashall/GlassPlatform.wiki.git',$work) | Out-Host
    $head = (Git-Wiki @('-C',$work,'rev-parse','HEAD')).Trim()
    # Read the exact page checked before publication, not a possibly newer Unreleased.
    $old = (Git-Wiki @('-C',$work,'show',"${ExpectedWikiRevision}:Changelog-Unreleased.md")) -join "`n"
    $index = (Git-Wiki @('-C',$work,'show',"${ExpectedWikiRevision}:Changelog.md")) -join "`n"
    $sidebar = (Git-Wiki @('-C',$work,'show',"${ExpectedWikiRevision}:_Sidebar.md")) -join "`n"
    $pages = Get-GlassChangelogPages -BuildNumber $BuildNumber -WikiText $old -IndexText $index -SidebarText $sidebar
    $alreadyDone = $true
    foreach ($file in $pages.Keys) {
        $path = Join-Path $work $file
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { $alreadyDone = $false; continue }
        $current = [IO.File]::ReadAllText($path, $utf8)
        if ($current.Replace("`r`n", "`n").TrimEnd() -cne $pages[$file].Replace("`r`n", "`n").TrimEnd()) { $alreadyDone = $false }
    }
    if ($alreadyDone) { Write-Host 'Проверенные изменения уже сохранены в Wiki.'; return }
    if ($head -ne $ExpectedWikiRevision) {
        throw 'Wiki изменилась после проверки. Изменения не отправлены. Сверьте проверенную ревизию вручную; не подставляйте новый SHA без проверки.'
    }
    if (Test-Path -LiteralPath (Join-Path $work "Changelog-$BuildNumber.md")) { throw 'Страница версии уже существует; перезапись запрещена.' }
    foreach ($file in $pages.Keys) {
        [IO.File]::WriteAllText((Join-Path $work $file), $pages[$file], [Text.UTF8Encoding]::new($false))
        Git-Wiki @('-C',$work,'add','--',$file) | Out-Host
    }
    $name = (Git-Wiki @('-C',$root,'var','GIT_AUTHOR_IDENT')).Trim()
    if ($name -notmatch '^(.+) <([^>]+)> ') { throw 'Не удалось определить имя и адрес автора Git.' }
    Git-Wiki @('-C',$work,'-c',"user.name=$($Matches[1])",'-c',"user.email=$($Matches[2])",'commit','-m',"docs: publish changelog for $BuildNumber") | Out-Host
    # No force, pull/rebase or retry: a concurrent edit must reject the push.
    Git-Wiki @('-C',$work,'push','origin','HEAD') | Out-Host
    Write-Host "Wiki обновлена для версии $BuildNumber."
} finally {
    if (Test-Path -LiteralPath $work) {
        try { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Stop }
        catch { Write-Warning "Не удалось удалить временный клон Wiki: $work" }
    }
}
