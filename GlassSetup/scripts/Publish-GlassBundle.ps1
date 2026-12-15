#Requires -Version 5.1
# Publishes existing signed artifacts only. Never builds, signs or installs anything.
# UTF-8 with BOM for Windows PowerShell 5.1 compatibility.
[CmdletBinding()]
param(
    [string]$BuildNumber,
    [string]$PackageDirectory = '',
    [string]$TargetCommit = 'HEAD',
    [switch]$CheckOnly
)
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
# Resolve defaults at execution time, not during parameter binding.
if ([string]::IsNullOrWhiteSpace($PackageDirectory)) {
    $PackageDirectory = Join-Path $PSScriptRoot '..\..\Build\GlassSetup\Release'
}
# Git and gh emit UTF-8; preserve Cyrillic release notes in Windows PowerShell.
$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$repo = 'musicstashall/GlassPlatform'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).ProviderPath
$thumbprint = 'A801E5F5F430D6D19164C856F79B8EFD23F83EB8'
function Invoke-Gh([string[]]$Arguments) {
    $result = & gh @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Ошибка gh: $($Arguments -join ' ')" }
    return $result
}
function Invoke-Git([string[]]$Arguments) {
    $result = & git -C $root @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Ошибка git: $($Arguments -join ' ')" }
    return $result
}
function Get-ExistingRelease([string]$TagName) {
    # Drafts may return 404 from releases/tags; resolve their ID through the list.
    # Avoid embedded native-argument quotes, which Windows PowerShell 5.1 can strip.
    $rows = @(Invoke-Gh @('api','--paginate',"repos/$repo/releases?per_page=100",'--jq','.[] | [.id, .tag_name] | @tsv'))
    $ids = @($rows | ForEach-Object {
        $fields = $_ -split "`t", 2
        if ($fields.Count -eq 2 -and $fields[1] -ceq $TagName) {
            if ($fields[0] -notmatch '^\d+$') { throw 'GitHub вернул некорректный ID релиза.' }
            $fields[0]
        }
    })
    if ($ids.Count -gt 1) { throw 'Найдено несколько релизов для выбранного тега.' }
    if ($ids.Count -eq 0) { return $null }
    return ((Invoke-Gh @('api',"repos/$repo/releases/$($ids[0])")) -join "`n") | ConvertFrom-Json
}
function Send-ReleaseAsset([string]$Path, [long]$ReleaseId, [string]$ResponsePath) {
    $name = [IO.Path]::GetFileName($Path)
    $url = "https://uploads.github.com/repos/$repo/releases/$ReleaseId/assets?name=$([uri]::EscapeDataString($name))"
    # Keep credentials out of process arguments, console output and files.
    $token = (Invoke-Gh @('auth','token','--hostname','github.com')) -join ''
    if ($token -notmatch '^[A-Za-z0-9_]+$') { throw 'Некорректный формат токена GitHub.' }
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = (Get-Command curl.exe -ErrorAction Stop).Source
    # Windows paths cannot contain double quotes. Both paths here name files,
    # so neither can end in a backslash that would escape a closing quote.
    $start.Arguments = '--config - --progress-bar --show-error --fail --request POST --upload-file "{0}" --output "{1}" "{2}"' -f $Path, $ResponsePath, $url
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    # Inherit stderr: curl renders a live byte-based percentage directly in the
    # terminal, without PowerShell 5.1 treating stderr as terminating errors.
    $process = New-Object Diagnostics.Process
    $process.StartInfo = $start
    $started = $false
    try {
        $started = $process.Start()
        $process.StandardInput.WriteLine('header = "Authorization: Bearer ' + $token + '"')
        $process.StandardInput.WriteLine('header = "Content-Type: application/octet-stream"')
        $process.StandardInput.Close()
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw "Не удалось загрузить файл: $name (код curl: $($process.ExitCode))." }
        $asset = Get-Content -LiteralPath $ResponsePath -Raw | ConvertFrom-Json
        if ($asset.name -ne $name -or $asset.state -ne 'uploaded' -or $asset.size -ne (Get-Item -LiteralPath $Path).Length) {
            throw "Некорректный ответ при загрузке файла: $name"
        }
    } finally {
        # Do not leave an upload running if the caller is interrupted.
        if ($started -and -not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
        $token = $null
    }
}
if ($env:OS -ne 'Windows_NT') { throw 'Запустите скрипт в Windows: требуются проверка MSI и Authenticode.' }
Get-Command gh, git, powershell.exe, curl.exe -ErrorAction Stop | Out-Null
. (Join-Path $PSScriptRoot 'PublishVersion.ps1')
if ($PSBoundParameters.ContainsKey('BuildNumber')) {
    $BuildNumber = Resolve-GlassPublishVersion -Value $BuildNumber
} else {
    $BuildNumber = Read-GlassPublishCounter -Root $root
    if (-not $CheckOnly) {
        $answer = Read-Host "Версия комплекта [$BuildNumber]: Enter — принять, либо введите другой номер/версию (Ctrl+C — отмена)"
        if (-not [string]::IsNullOrWhiteSpace($answer)) {
            $BuildNumber = Resolve-GlassPublishVersion -Value $answer
        }
    }
}
Write-Host "Выбрана версия комплекта: $BuildNumber"
$tag = "v$BuildNumber"
$version = [version]$BuildNumber
$directory = (Resolve-Path -LiteralPath $PackageDirectory).ProviderPath
$signedFiles = @('Glass-x64.msi', 'Glass-x86.msi', 'GlassSettings-x64.msi', 'GlassSettings-x86.msi', 'GlassSetup.exe')
$symbolFiles = @('GlassSymbols-x64.zip', 'GlassSymbols-x86.zip')
$files = @($signedFiles) + @($symbolFiles)
$paths = @($files | ForEach-Object { Join-Path $directory $_ })
foreach ($path in $paths) {
    $item = Get-Item -LiteralPath $path
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Файл комплекта не является обычным файлом: $path" }
}
Invoke-Gh @('auth', 'status') | Out-Host
$sha = (Invoke-Git @('rev-parse', '--verify', "$TargetCommit^{commit}")).Trim()
if (Invoke-Git @('status', '--porcelain')) { throw 'Рабочее дерево Git должно быть чистым.' }
Invoke-Gh @('api', "repos/$repo/commits/$sha", '--jq', '.sha') | Out-Null
# A successful list query distinguishes absent releases/tags from network/auth errors.
$releases = (Invoke-Gh @('api', '--paginate', "repos/$repo/releases?per_page=100", '--jq', '.[].tag_name'))
$publishedReleases = (Invoke-Gh @('api', '--paginate', "repos/$repo/releases?per_page=100", '--jq', '.[] | select(.draft == false) | .tag_name'))
$tags = (Invoke-Gh @('api', '--paginate', "repos/$repo/git/matching-refs/tags/", '--jq', '.[].ref'))
$replacement = Get-ExistingRelease -TagName $tag
$replacementSnapshot = ''
if ($null -ne $replacement) {
    $replacementSnapshot = $replacement | ConvertTo-Json -Depth 100 -Compress
    Write-Warning "Существующий релиз: $($replacement.html_url); черновик=$($replacement.draft); файлов=$(@($replacement.assets).Count). Для замены потребуется подтвердить удаление."
}
$hasExistingTag = "refs/tags/$tag" -in @($tags)
if ($hasExistingTag) {
    $tagSha = (Invoke-Gh @('api',"repos/$repo/commits/$tag",'--jq','.sha')).Trim()
    if ($tagSha -ne $sha) { throw 'Существующий тег указывает на другой коммит. Теги не перемещаются и не удаляются; укажите правильный TargetCommit.' }
}
$previousTag = ''
$previousVersion = [version]'0.0.0.0'
$makeLatest = 'true'
foreach ($existing in @($releases)) {
    if ($existing -eq $tag) { continue }
    if ($existing -in @($publishedReleases) -and $existing -match '^v(\d+\.\d+\.\d+\.\d+)$' -and [version]$Matches[1] -gt $version) {
        $makeLatest = 'false'
    }
    if ($null -eq $replacement -and -not $hasExistingTag -and $existing -match '^v(\d+\.\d+\.\d+\.\d+)$' -and [version]$Matches[1] -ge $version) {
        throw "Новая версия должна быть новее существующего релиза $existing."
    }
    if ($existing -in @($publishedReleases) -and $existing -match '^v(\d+\.\d+\.\d+\.\d+)$' -and [version]$Matches[1] -lt $version -and [version]$Matches[1] -gt $previousVersion) {
        $previousVersion = [version]$Matches[1]
        $previousTag = $existing
    }
}
. (Join-Path $PSScriptRoot 'ReleaseNotes.ps1')
$utf8 = [Text.UTF8Encoding]::new($false, $true)

$tempRoot = Join-Path $root '.claude\tmp'
New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null
$work = Join-Path $tempRoot ('publish-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$created = $false
$published = $false
try {
    # Read the canonical Wiki via Git, including private-repository authentication.
    # Validation is read-only; Wiki finalization runs only after public release.
    $wikiDirectory = Join-Path $work 'wiki'
    Invoke-Git @('clone','--quiet','--depth','1','https://github.com/musicstashall/GlassPlatform.wiki.git',$wikiDirectory) | Out-Host
    $versionWikiPath = Join-Path $wikiDirectory "Changelog-$BuildNumber.md"
    $reuseWikiPage = Test-Path -LiteralPath $versionWikiPath -PathType Leaf
    if ($reuseWikiPage) {
        if ($null -eq $replacement -and -not $hasExistingTag) { throw 'Страница версии уже есть в Wiki, но соответствующего релиза/тега нет. Требуется ручная проверка.' }
        # Replacing a published release must not consume the next release's Unreleased.
        $wikiText = "<!-- Unreleased -->`n" + [IO.File]::ReadAllText($versionWikiPath, $utf8).TrimStart([char]0xFEFF)
    } else {
        $wikiPath = Join-Path $wikiDirectory 'Changelog-Unreleased.md'
        if (-not (Test-Path -LiteralPath $wikiPath -PathType Leaf)) { throw 'Страница Unreleased в Wiki отсутствует.' }
        $wikiText = [IO.File]::ReadAllText($wikiPath, $utf8).TrimStart([char]0xFEFF)
        $indexText = [IO.File]::ReadAllText((Join-Path $wikiDirectory 'Changelog.md'), $utf8)
        $sidebarText = [IO.File]::ReadAllText((Join-Path $wikiDirectory '_Sidebar.md'), $utf8)
        $null = Get-GlassChangelogPages -BuildNumber $BuildNumber -WikiText $wikiText -IndexText $indexText -SidebarText $sidebarText
    }
    $notes = Get-GlassReleaseNotes -BuildNumber $BuildNumber -WikiText $wikiText -PreviousTag $previousTag
    $wikiRevision = (Invoke-Git @('-C',$wikiDirectory,'rev-parse','HEAD')).Trim()
    Write-Host "Источник описания релиза в Wiki проверен на ревизии $wikiRevision"
    Write-Host "Восстановление после публикации: Complete-GlassChangelog.ps1 -BuildNumber $BuildNumber -ExpectedWikiRevision $wikiRevision"
    # Snapshot artifacts so a concurrent local rebuild cannot change uploaded bytes.
    foreach ($path in $paths) { Copy-Item -LiteralPath $path -Destination $work }
    $snapshotPaths = @($files | ForEach-Object { Join-Path $work $_ })
    $signedSnapshotPaths = @($signedFiles | ForEach-Object { Join-Path $work $_ })
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $root 'Shared\scripts\Invoke-GlassSign.ps1') -Mode Verify -Policy Require -Thumbprint $thumbprint -RequireFiles -Paths ($signedSnapshotPaths -join ';')
    if ($LASTEXITCODE -ne 0) { throw 'Проверка подписей не пройдена.' }
    $manifestPath = Join-Path $work 'version.json'
    # Isolate Windows Installer COM handles: process exit releases MSI locks before cleanup.
    # -File cannot marshal the Products array on Windows PowerShell 5.1. Use an
    # encoded command with escaped literals (also handles spaces/apostrophes in paths).
    $catalogScript = Join-Path $PSScriptRoot 'New-ReleaseCatalog.ps1'
    $catalogCommand = "& '{0}' -PackageDirectory '{1}' -ReleaseTag '{2}' -Products @('platform64','platform32','settings64','settings32') -IncludeSetup -IncludeSymbols -OutputPath '{3}'" -f $catalogScript.Replace("'", "''"), $work.Replace("'", "''"), $tag.Replace("'", "''"), $manifestPath.Replace("'", "''")
    $catalogCommand = '$ErrorActionPreference = "Stop"; ' + $catalogCommand
    $encodedCommand = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($catalogCommand))
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand $encodedCommand
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось сформировать каталог релиза.' }
    $catalog = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    foreach ($id in @('platform64','platform32','settings64','settings32')) {
        $product = @($catalog.products | Where-Object { $_.id -eq $id })
        if ($product.Count -ne 1 -or [version]$product[0].version -ne $version) { throw "Версия MSI не совпадает с версией комплекта: $id и $BuildNumber." }
    }
    foreach ($arch in @('x64','x86')) {
        $symAsset = $catalog.symbols.$arch
        if ($null -eq $symAsset -or [version]$symAsset.version -ne $version) {
            throw "Версия архива символов не совпадает с версией комплекта: $arch и $BuildNumber."
        }
    }
    $notesPath = Join-Path $work 'notes.md'
    [IO.File]::WriteAllText($notesPath, $notes, [Text.UTF8Encoding]::new($false))
    Write-Host $notes
    Write-Host "Репозиторий: $repo; тег: $tag; целевой коммит: $sha"
    $allFiles = @($files) + @('version.json')
    $hashes = @{}
    foreach ($file in $allFiles) { $hashes[$file] = (Get-FileHash -LiteralPath (Join-Path $work $file) -Algorithm SHA256).Hash }
    # Create and capture the draft in one request. Listing immediately afterwards
    # can return stale results, especially after deleting a release with the same tag.
    . (Join-Path $PSScriptRoot 'ReleaseCreation.ps1')
    $requestPath = Join-Path $work 'create-release.json'
    $request = @{
        tag_name = $tag
        target_commitish = $sha
        name = "GlassPlatform $BuildNumber"
        body = $notes
        draft = $true
        prerelease = $false
    } | ConvertTo-Json -Depth 10
    [IO.File]::WriteAllText($requestPath, $request, [Text.UTF8Encoding]::new($false))
    if ($CheckOnly) { Write-Host 'Проверки пройдены. Ничего не удалено, не загружено и не опубликовано.'; return }
    if ($null -ne $replacement) {
        Write-Warning "Будет УДАЛЁН релиз $tag (ID $($replacement.id)) и ВСЕ его файлы: $(@($replacement.assets).Count). Удаление необратимо. При последующем сбое релиз может остаться удалённым. Git-тег сохранится."
        $confirmDelete = Read-Host 'Удалить этот релиз со всеми файлами и опубликовать проверенный комплект? [y/N; Enter — отмена]'
        if ($confirmDelete.Trim() -ine 'y') { throw 'Замена отменена. Существующий релиз не изменён.' }
        $currentRelease = Get-ExistingRelease -TagName $tag
        if ($null -eq $currentRelease -or ($currentRelease | ConvertTo-Json -Depth 100 -Compress) -cne $replacementSnapshot) {
            throw 'Релиз изменился после проверки. Ничего не удалено; повторите запуск и проверку.'
        }
        Invoke-Gh @('api',"repos/$repo/releases/$($replacement.id)",'--method','DELETE') | Out-Host
        Write-Warning "Старый релиз удалён. При сбое создания или загрузки сначала проверьте GitHub. Удалённые файлы автоматически не восстанавливаются."
    }
    $createdResponse = Invoke-Gh @('api',"repos/$repo/releases",'--method','POST','--input',$requestPath)
    $created = $true
    $newRelease = Read-GlassCreatedRelease -Json ($createdResponse -join "`n") -TagName $tag -TargetCommit $sha
    $releaseId = [long]$newRelease.id
    Write-Host "Создан черновик релиза, ID: $releaseId"
    $responsePath = Join-Path $work 'upload-response.json'
    $uploadPaths = @($snapshotPaths) + @($manifestPath)
    # The catalog must be the last uploaded asset.
    for ($i = 0; $i -lt $uploadPaths.Count; $i++) {
        $uploadPath = $uploadPaths[$i]
        Write-Host ("Загрузка {0}/{1}: {2} ({3:N1} МиБ)" -f ($i + 1), $uploadPaths.Count, [IO.Path]::GetFileName($uploadPath), ((Get-Item -LiteralPath $uploadPath).Length / 1MB))
        Send-ReleaseAsset -Path $uploadPath -ReleaseId $releaseId -ResponsePath $responsePath
        Write-Host ("Загружено {0}/{1}" -f ($i + 1), $uploadPaths.Count)
    }
    $download = Join-Path $work 'download'
    New-Item -ItemType Directory -Path $download | Out-Null
    Write-Host 'Скачивание загруженных файлов для проверки SHA-256...'
    Invoke-Gh @('release','download',$tag,'--repo',$repo,'--dir',$download) | Out-Host
    foreach ($file in $allFiles) {
        $actual = (Get-FileHash -LiteralPath (Join-Path $download $file) -Algorithm SHA256).Hash
        if ($actual -ne $hashes[$file]) { throw "SHA-256 загруженного файла не совпадает: $file" }
    }
    Invoke-Gh @('release','edit',$tag,'--repo',$repo,'--draft=false',"--latest=$makeLatest") | Out-Host
    $published = $true
    Write-Host "Опубликовано: https://github.com/$repo/releases/tag/$tag"
    if ($reuseWikiPage) {
        Write-Host 'Существующая страница версии в Wiki сохранена; Unreleased не изменён.'
    } else {
        & (Join-Path $PSScriptRoot 'Complete-GlassChangelog.ps1') -BuildNumber $BuildNumber -ExpectedWikiRevision $wikiRevision
    }

} catch {
    if ($published) { Write-Warning "Релиз опубликован, но обновление Wiki не завершено. НЕ публикуйте повторно. Проверьте Wiki и выполните Complete-GlassChangelog.ps1 -BuildNumber $BuildNumber -ExpectedWikiRevision $wikiRevision." }
    elseif ($created) { Write-Warning "Публикация не завершена. Проверьте черновик/релиз $tag на GitHub. Ничего не будет удалено или перезаписано автоматически." }
    throw
} finally {
    try {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Stop
    } catch {
        # Cleanup must not turn a successful publication into a reported failure,
        # or mask the original error. Antivirus may briefly hold downloaded files.
        Write-Warning "Не удалось полностью удалить временный каталог: $work. $($_.Exception.Message)"
    }
}
