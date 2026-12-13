# Pure response validation; UTF-8 with BOM for Windows PowerShell 5.1.
function Read-GlassCreatedRelease {
    param([string]$Json, [string]$TagName, [string]$TargetCommit)
    $release = $Json | ConvertFrom-Json
    if ($null -eq $release -or $release -is [array]) { throw 'Некорректный ответ на создание релиза.' }
    foreach ($property in @('id','tag_name','target_commitish','draft')) {
        if ($null -eq $release.PSObject.Properties[$property]) { throw "В ответе на создание релиза отсутствует поле: $property" }
    }
    if ([string]$release.id -notmatch '^[1-9][0-9]*$' -or
        $release.tag_name -cne $TagName -or
        $release.target_commitish -cne $TargetCommit -or
        $release.draft -isnot [bool] -or -not $release.draft) {
        throw 'ID, тег, коммит или статус созданного черновика не соответствует запросу. Проверьте GitHub; файлы не загружены.'
    }
    # Also reject numeric overflow before this identifier can be used in an upload URL.
    $null = [long]::Parse([string]$release.id)
    return $release
}
