<#
.SYNOPSIS
    Turns on Experian Normal Search (credit reports) on Azure staging.

.DESCRIPTION
    Copies the Experian username and password from the git-ignored
    src/AMPay.Web/appsettings.Local.json ("Experian": { "Username", "Password" }) into Key Vault, or
    asks for them hidden if they are not there, and points the app at them. Then switches
    Experian:Live on. The password is never printed. Costs: a few Key Vault operations - cents.

    -Url  the Normal Search address Experian gave (default: their UAT address).
    -Off  back to the Netcash risk report / stub; the credentials stay in Key Vault.
#>
param(
    [string]$Url,
    [string]$ResourceGroup = 'rg-ampay-staging',
    [string]$App = 'ampay-staging-o823r',
    [string]$Vault = 'kv-ampay-o823r',
    [switch]$Off
)

$ErrorActionPreference = 'Stop'
$cmd = Get-Command az.cmd -ErrorAction SilentlyContinue
$az = if ($cmd) { $cmd.Source } else { 'C:\Program Files\Microsoft SDKs\Azure\CLI2\wbin\az.cmd' }

# Through a file: az.cmd goes via cmd.exe, which mangles the parentheses in Key Vault references.
function Set-AppSettings([string[]]$Settings) {
    $file = [IO.Path]::GetTempFileName()
    try {
        ($Settings | ForEach-Object { $i = $_.IndexOf('='); @{ name = $_.Substring(0, $i); value = $_.Substring($i + 1); slotSetting = $false } }) |
            ConvertTo-Json | Set-Content -Path $file -Encoding utf8
        & $az webapp config appsettings set -g $ResourceGroup -n $App --settings "@$file" --query '[].name' -o none
    } finally {
        [IO.File]::Delete($file)
    }
}

if ($Off) {
    Set-AppSettings @('Experian__Live=false')
    Write-Host 'Experian is off on Azure. The credentials stay in Key Vault.'
    return
}

$local = $null
$localFile = Join-Path $PSScriptRoot '..\src\AMPay.Web\appsettings.Local.json'
if (Test-Path $localFile) { $local = Get-Content $localFile -Raw | ConvertFrom-Json }

function Read-Hidden([string]$Prompt) {
    $secure = Read-Host -Prompt $Prompt -AsSecureString
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr).Trim() }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
}

$user = if ($local -and $local.Experian) { $local.Experian.Username } else { $null }
if (-not $user) { $user = (Read-Host -Prompt 'Experian username').Trim() }
$pass = if ($local -and $local.Experian) { $local.Experian.Password } else { $null }
if (-not $pass) { $pass = Read-Hidden 'Experian password' }
if (-not $user -or -not $pass) { throw 'Both the Experian username and password are needed.' }
if (-not $Url -and $local -and $local.Experian -and $local.Experian.NormalSearchUrl) { $Url = $local.Experian.NormalSearchUrl }

$ref = { param($n) "@Microsoft.KeyVault(VaultName=$Vault;SecretName=$n)" }
$tmp = [IO.Path]::GetTempFileName()
try {
    foreach ($pair in @(@('Experian--Username', $user), @('Experian--Password', $pass))) {
        [IO.File]::WriteAllText($tmp, $pair[1])
        & $az keyvault secret set --vault-name $Vault --name $pair[0] --file $tmp --query 'name' -o none
        Write-Host "Stored $($pair[0])"
    }
} finally {
    [IO.File]::Delete($tmp)
}

$settings = @(
    "Experian__Username=$(& $ref 'Experian--Username')",
    "Experian__Password=$(& $ref 'Experian--Password')",
    'Experian__Live=true'
)
if ($Url) { $settings += "Experian__NormalSearchUrl=$Url" }
Set-AppSettings $settings

Write-Host ''
Write-Host "Experian Normal Search is LIVE on Azure staging (the app restarts by itself)."
Write-Host "Credit checks now go to Experian$(if ($Url) { " at $Url" } else { ' (UAT address)' })."
