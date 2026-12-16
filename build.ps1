[CmdletBinding()]
param(
    [ValidateSet('Local', 'Release', 'Test')]
    [string]$Distribution = 'Local',
    [string[]]$SigningCertificate,
    [string[]]$TrustedCertificate,
    [string]$TestRepository,
    [string]$TestVersion,
    [string]$TestPfx,
    [securestring]$TestPfxPassword,
    [string]$Configuration = 'Release',
    [switch]$SkipTests,
    [switch]$NoRestore
)

& (Join-Path $PSScriptRoot 'scripts\build-portable.ps1') @PSBoundParameters
exit $LASTEXITCODE
