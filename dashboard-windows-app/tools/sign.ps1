# Signe des fichiers .exe avec le certificat de signature de code (Authenticode), s'il est configuré.
# Le certificat vient des secrets du dépôt (Settings > Secrets and variables > Actions) :
#   SIGN_CERT_PFX_BASE64 : le fichier .pfx encodé en base64
#   SIGN_CERT_PASSWORD   : son mot de passe
# Sans ces secrets, rien n'est signé et la compilation continue normalement.
param([Parameter(Mandatory)][string[]]$Files)

if (-not $env:SIGN_CERT_PFX_BASE64) {
    Write-Host "Pas de certificat de signature configuré : fichiers non signés ($($Files -join ', '))."
    exit 0
}

$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending | Select-Object -First 1
if (-not $signtool) { Write-Host '::error::signtool.exe introuvable'; exit 1 }

$pfx = Join-Path $env:RUNNER_TEMP 'signature.pfx'
try {
    [IO.File]::WriteAllBytes($pfx, [Convert]::FromBase64String($env:SIGN_CERT_PFX_BASE64))
    foreach ($f in $Files) {
        & $signtool.FullName sign /fd SHA256 /td SHA256 /tr http://timestamp.digicert.com /f $pfx /p $env:SIGN_CERT_PASSWORD $f
        if ($LASTEXITCODE) { Write-Host "::error::Signature impossible : $f"; exit 1 }
        & $signtool.FullName verify /pa $f
        if ($LASTEXITCODE) { Write-Host "::error::Signature invalide : $f"; exit 1 }
    }
}
finally { Remove-Item $pfx -Force -ErrorAction SilentlyContinue }
