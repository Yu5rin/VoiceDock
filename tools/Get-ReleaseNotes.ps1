# CHANGELOG.md から、指定した版の変更点だけを取り出す。
# リリース本文（.github/workflows/build.yml）に差し込むほか、PR で書き忘れに気づくためにも使う。
# 節が無い・空のときはエラーで止める。
param(
    # 例: v0.12.0。省略すると csproj の版
    [string]$Tag = "",
    [string]$Path = (Join-Path $PSScriptRoot "../CHANGELOG.md")
)
$ErrorActionPreference = "Stop"

if (-not $Tag) {
    [xml]$proj = Get-Content (Join-Path $PSScriptRoot "../src/VoiceDock/VoiceDock.csproj") -Raw -Encoding utf8
    $Tag = "v" + "$($proj.Project.PropertyGroup.Version)".Trim()
}

$inside = $false
$notes = foreach ($line in Get-Content $Path -Encoding utf8) {
    # 版の見出しは「## v0.12.0」。本文の見出しと混ざらないよう、変更の小見出しは ### 以下にする
    if ($line -match '^##\s') { $inside = $line.Trim() -eq "## $Tag"; continue }
    if ($inside) { $line }
}
$text = ($notes -join "`n").Trim()
if (-not $text) { throw "CHANGELOG.md に「## $Tag」の変更点がありません" }
$text
