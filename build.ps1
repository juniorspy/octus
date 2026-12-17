[CmdletBinding()]
param([switch]$Test, [switch]$Live, [switch]$UI, [switch]$Bench, [switch]$Planner, [switch]$Codex, [switch]$Commands, [switch]$Apps, [switch]$Paint, [switch]$LocalSpeech,
    [switch]$Vision, [switch]$Explorer, [switch]$Task, [switch]$Spanish, [switch]$Open, [switch]$Draw, [switch]$Guide, [switch]$Board, [switch]$TestOnly, [switch]$Publish)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$bin = Join-Path $root 'bin'
[void][IO.Directory]::CreateDirectory($bin)
$framework = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = $env:OCTUS_CSC
if (!$compiler) {
    $locator = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $locator) {
        $compiler = & $locator -all -products '*' -property installationPath |
            ForEach-Object { Join-Path $_ 'MSBuild\Current\Bin\Roslyn\csc.exe' } |
            Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
}
if (!$compiler -or !(Test-Path -LiteralPath $compiler)) {
    throw 'Install Visual Studio Build Tools 2019 16.11 or later with Roslyn, or set OCTUS_CSC to csc.exe (C# 9).'
}
$refs = @('mscorlib', 'System', 'System.Core', 'System.Net.Http', 'System.Web.Extensions',
    'System.Security', 'System.Xml', 'System.Xaml', 'System.Drawing', 'System.Windows.Forms',
    'System.Runtime.WindowsRuntime', 'System.Runtime', 'System.Runtime.InteropServices.WindowsRuntime',
    'Microsoft.CSharp',
    'WPF\WindowsBase', 'WPF\PresentationCore', 'WPF\PresentationFramework',
    'WPF\UIAutomationClient', 'WPF\UIAutomationTypes', 'WPF\System.Speech')
$options = @('/nologo', '/noconfig', '/nostdlib+', '/optimize+', '/platform:x64', '/langversion:9.0',
    '/deterministic+', '/warn:4', '/warnaserror+', '/utf8output', '/codepage:65001')
$options += @($refs | ForEach-Object { '/reference:' + (Join-Path $framework ($_ + '.dll')) })
$options += @('Foundation','Storage','Globalization','Media','Graphics' | ForEach-Object {
    '/reference:' + (Join-Path $env:windir ("System32\WinMetadata\Windows." + $_ + ".winmd"))
})
$options += '/win32manifest:' + (Join-Path $root 'src\app.manifest')
$options += '/win32icon:' + (Join-Path $root 'src\Octus.ico')
$options += '/resource:' + (Join-Path $root 'src\Providers\whisper.py') + ',whisper.py'
$sources = @(Get-ChildItem -LiteralPath "$root\src" -Filter '*.cs' -File -Recurse | Sort-Object FullName | ForEach-Object { $_.FullName })
Get-ChildItem -LiteralPath "$root\src" -Filter '*.xaml' -File -Recurse | ForEach-Object {
    $options += '/resource:' + $_.FullName + ',' + $_.Name
}
if (!$TestOnly) {
    & $compiler @options /target:winexe "/out:$bin\Octus.exe" @sources
    if ($LASTEXITCODE -ne 0) { throw 'Application build failed.' }
    Write-Host "Built $bin\Octus.exe"
}
if ($Test -or $Live -or $UI -or $Bench -or $Planner -or $Codex -or $Commands -or $Apps -or $Paint -or $LocalSpeech -or $Vision -or $Explorer -or $Task -or $Spanish -or $Open -or $Draw -or $Guide -or $Board) {
    $testFiles = @(Get-ChildItem -LiteralPath "$root\tests" -Filter '*.cs' -File -Recurse | Sort-Object FullName | ForEach-Object { $_.FullName })
    & $compiler @options /define:OCTUS_TESTS /target:exe /main:Octus.Tests "/out:$bin\Octus.Tests.exe" @sources @testFiles
    if ($LASTEXITCODE -ne 0) { throw 'Test build failed.' }
    $flags = @()
    if ($Live) { $flags += '--live' }
    if ($UI) { $flags += '--ui' }
    if ($Bench) { $flags += '--bench' }
    if ($Planner) { $flags += '--planner' }
    if ($Codex) { $flags += '--codex' }
    if ($Commands) { $flags += '--commands' }
    if ($Apps) { $flags += '--apps' }
    if ($Paint) { $flags += '--paint' }
    if ($LocalSpeech) { $flags += '--local-speech' }
    if ($Vision) { $flags += '--vision' }
    if ($Explorer) { $flags += '--explorer' }
    if ($Task) { $flags += '--task' }
    if ($Spanish) { $flags += '--spanish' }
    if ($Open) { $flags += '--open' }
    if ($Draw) { $flags += '--draw' }
    if ($Guide) { $flags += '--guide' }
    if ($Board) { $flags += '--board' }
    Push-Location -LiteralPath $root
    try {
        & "$bin\Octus.Tests.exe" @flags
        if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    } finally { Pop-Location }
}
if ($Publish) {
    if ($TestOnly) { throw 'Remove -TestOnly when publishing.' }
    $files = @("$bin\Octus.exe", "$root\README.md", "$root\README.es.md", "$root\LICENSE")
    Compress-Archive -LiteralPath $files -DestinationPath "$bin\Octus-windows-x64.zip" -Force
}
