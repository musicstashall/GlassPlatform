# UTF-8 with BOM, compatible with Windows PowerShell 5.1. Never writes the build counter.
function Resolve-GlassPublishVersion {
    param([string]$Value)
    $valueText = $Value.Trim()
    if ($valueText -match '^\d{1,5}$') { $valueText = '2.0.0.{0:D4}' -f [int]$valueText }
    $match = [regex]::Match($valueText, '^2\.0\.0\.(\d{4,5})$')
    if (-not $match.Success -or [int]$match.Groups[1].Value -lt 1 -or [int]$match.Groups[1].Value -gt 65535) {
        throw 'Ожидается номер сборки от 1 до 65535 либо полная версия 2.0.0.NNNN.'
    }
    return '2.0.0.{0:D4}' -f [int]$match.Groups[1].Value
}
function Read-GlassPublishCounter {
    param([string]$Root)
    $path = Join-Path $Root 'Build\GlassBundleBuildNumber.txt'
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Файл счётчика комплекта отсутствует: $path. Укажите -BuildNumber для готового подписанного комплекта."
    }
    $text = [IO.File]::ReadAllText($path).Trim()
    if ($text -notmatch '^\d{1,5}$') { throw "Некорректный счётчик сборки комплекта: $path" }
    return Resolve-GlassPublishVersion -Value $text
}
