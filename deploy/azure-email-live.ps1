<#
.SYNOPSIS
    Sends AM-Pay's client email (quotes, agreements, portal links) through the business mailbox.

.DESCRIPTION
    Copies the mailbox settings from the git-ignored src/AMPay.Web/appsettings.Local.json
    ("Email": { Host, Port, Username, Password, From, FromName }) - the password into Key Vault,
    the rest as plain settings - onto both the staff app and the client portal. Asks for the
    password hidden if it is not in the file. The password is never printed. SMS stays recorded
    only. Costs: a few Key Vault operations - cents.

    -Off  back to recording email only; the password stays in Key Vault.
#>
param(
    [string]$ResourceGroup = 'rg-ampay-staging',
    [string[]]$Apps = @('ampay-staging-o823r', 'ampay-portal-o823r'),
    [string]$Vault = 'kv-ampay-o823r',
    [switch]$Off
)

$ErrorActionPreference = 'Stop'
$cmd = Get-Command az.cmd -ErrorAction SilentlyContinue
$az = if ($cmd) { $cmd.Source } else { 'C:\Program Files\Microsoft SDKs\Azure\CLI2\wbin\az.cmd' }

# Through a file: az.cmd goes via cmd.exe, which mangles the parentheses in Key Vault references.
function Set-AppSettings([string]$App, [string[]]$Settings) {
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
    foreach ($app in $Apps) { & $az webapp config appsettings delete -g $ResourceGroup -n $app --setting-names Email__Host -o none }
    Write-Host 'Email is back to recorded-only on Azure. The password stays in Key Vault.'
    return
}

$local = $null
$localFile = Join-Path $PSScriptRoot '..\src\AMPay.Web\appsettings.Local.json'
if (Test-Path $localFile) { $local = Get-Content $localFile -Raw | ConvertFrom-Json }
$e = if ($local) { $local.Email } else { $null }
if (-not $e -or -not $e.Host -or -not $e.Username) { throw 'Put the "Email" section (Host, Port, Username, Password, From, FromName) in appsettings.Local.json first.' }

$pass = $e.Password
if (-not $pass) {
    $secure = Read-Host -Prompt "Password for $($e.Username)" -AsSecureString
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { $pass = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
}

$tmp = [IO.Path]::GetTempFileName()
try {
    [IO.File]::WriteAllText($tmp, $pass)
    & $az keyvault secret set --vault-name $Vault --name 'Email--Password' --file $tmp --query 'name' -o none
    Write-Host 'Stored Email--Password'
} finally {
    [IO.File]::Delete($tmp)
}

$port = if ($e.Port) { $e.Port } else { 587 }
$from = if ($e.From) { $e.From } else { $e.Username }
$settings = @(
    "Email__Host=$($e.Host)",
    "Email__Port=$port",
    "Email__Username=$($e.Username)",
    "Email__Password=@Microsoft.KeyVault(VaultName=$Vault;SecretName=Email--Password)",
    "Email__From=$from"
)
if ($e.FromName) { $settings += "Email__FromName=$($e.FromName)" }

foreach ($app in $Apps) {
    Set-AppSettings $app $settings
    Write-Host "Email settings applied to $app (it restarts by itself)."
}

Write-Host ''
Write-Host "AM-Pay now sends client email from $from through $($e.Host). SMS is still recorded only."
