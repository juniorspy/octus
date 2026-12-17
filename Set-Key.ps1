[CmdletBinding()]
param(
    [ValidateSet('Soniox','OpenRouter')]
    [string]$Provider = 'Soniox'
)
$ErrorActionPreference = 'Stop'
$key = Read-Host "Paste your $Provider API key (hidden)" -AsSecureString
try {
    if ($key.Length -lt 8) { throw "Key is too short. Nothing was saved." }
    $folder = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Octus'
    [void][IO.Directory]::CreateDirectory($folder)
    $target = Join-Path $folder ($Provider.ToLowerInvariant() + '.key')
    $blob = ConvertFrom-SecureString -SecureString $key
    [IO.File]::WriteAllText($target, $blob, [Text.Encoding]::ASCII)
    Write-Host "$Provider key encrypted for the current Windows user. Octus can now use it."
} finally {
    $key.Dispose()
}
