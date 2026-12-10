<#
    Dashboard PC - Windows 11 (et Windows 10)
    ------------------------------------------
    Tableau de bord intelligent : surveille le PC en direct avec des graphiques, recherche
    automatiquement les problèmes courants de Windows et propose de les réparer.
    Met aussi à jour les logiciels (winget) et Windows (Windows Update).

    Principes :
      * L'analyse ne modifie rien. Aucune réparation sans confirmation (Non par défaut).
      * La fenêtre de confirmation liste les actions exactes qui seront faites.
      * Point de restauration Windows proposé avant chaque série de réparations.
      * Uniquement des outils officiels de Windows (DISM, SFC, netsh, pnputil, Defender,
        Windows Update, winget...). Aucun pilote, BIOS, firmware ni licence modifié.

    Lancement : double-cliquer sur « Lancer-Dashboard.bat ».
    Licence : MIT.
#>
[CmdletBinding()]
param(
    [switch]$TestMode,
    [string]$DataPath,
    [string]$CaptureDir   # tests : analyse, enregistre une image de chaque onglet puis ferme
)

Set-StrictMode -Off
$AppName    = 'Dashboard PC'
$AppVersion = '1.0.1'

if ($env:OS -ne 'Windows_NT') {
    Write-Error 'Cette application fonctionne uniquement sous Windows 10 et Windows 11.'
    return
}

# ---------------------------------------------------------------------------------------------
#  Droits administrateur (nécessaires pour les diagnostics et les réparations)
# ---------------------------------------------------------------------------------------------
function Test-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return ([Security.Principal.WindowsPrincipal]$id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not $TestMode -and -not (Test-Admin)) {
    $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
        $psExe = Join-Path $env:SystemRoot 'Sysnative\WindowsPowerShell\v1.0\powershell.exe'
    }
    try {
        Start-Process -FilePath $psExe -Verb RunAs -WindowStyle Hidden `
            -ArgumentList "-NoProfile -ExecutionPolicy Bypass -STA -File `"$PSCommandPath`"" -ErrorAction Stop
    } catch {
        Add-Type -AssemblyName PresentationFramework
        [void][System.Windows.MessageBox]::Show(
            "Le Dashboard PC a besoin des droits administrateur pour analyser et réparer Windows.`n`nRelancez-le et répondez « Oui » à la question de Windows.",
            $AppName, 'OK', 'Warning')
    }
    exit
}

# ---------------------------------------------------------------------------------------------
#  Dossiers et réglages
# ---------------------------------------------------------------------------------------------
if (-not $DataPath) { $DataPath = Join-Path $env:LOCALAPPDATA 'DashboardPC' }
if (-not (Test-Path -LiteralPath $DataPath)) { New-Item -ItemType Directory -Path $DataPath -Force | Out-Null }
$LogFile      = Join-Path $DataPath 'journal.log'
$SettingsFile = Join-Path $DataPath 'parametres.json'
$HistoryFile  = Join-Path $DataPath 'historique.json'

$CurrentVersionKey = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction SilentlyContinue
$Build   = [int]$CurrentVersionKey.CurrentBuildNumber
$IsWin11 = $Build -ge 22000

function Write-Log([string]$Message) {
    $line = '[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    try { Add-Content -LiteralPath $LogFile -Value $line -Encoding UTF8 } catch { }
    if ($script:TxtLog) {
        $script:TxtLog.AppendText($line + "`r`n")
        $script:TxtLog.ScrollToEnd()
    }
}

function Import-Settings {
    $s = [ordered]@{ AutoScan = $true; AutoPrompt = $true; RestorePoint = $true; AutoUpdates = $true }
    try {
        if (Test-Path -LiteralPath $SettingsFile) {
            $o = Get-Content -LiteralPath $SettingsFile -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($k in @($s.Keys)) { if ($null -ne $o.$k) { $s[$k] = [bool]$o.$k } }
        }
    } catch { }
    return $s
}
function Save-Settings {
    try { [pscustomobject]$script:Settings | ConvertTo-Json | Set-Content -LiteralPath $SettingsFile -Encoding UTF8 } catch { }
}
function Import-History {
    try {
        if (Test-Path -LiteralPath $HistoryFile) {
            $o = Get-Content -LiteralPath $HistoryFile -Raw -Encoding UTF8 | ConvertFrom-Json
            return @($o)
        }
    } catch { }
    return @()
}
$script:Settings = Import-Settings

# =============================================================================================
#  BIBLIOTHÈQUE DE DIAGNOSTIC ET DE RÉPARATION
#  Ce bloc est chargé dans la fenêtre ET dans chaque tâche d'arrière-plan (runspace), pour que
#  l'interface reste fluide pendant les analyses et les réparations longues.
#  Dans une tâche, $Sync (table partagée) reçoit l'état et les lignes du journal.
# =============================================================================================
$DiagLibrary = {
Set-StrictMode -Off

function Set-Status([string]$Text, [double]$Progress = -1) {
    if ($Sync) { $Sync.Status = $Text; $Sync.Status2 = ''; if ($Progress -ge 0) { $Sync.Progress = $Progress } }
}
function Add-Out([string]$Line) {
    if ($Sync -and $Line) { [void]$Sync.Lines.Add($Line) }
}
function Format-Size([double]$Bytes) {
    $inv = [Globalization.CultureInfo]::GetCultureInfo('fr-FR')
    if ($Bytes -ge 1TB) { return [string]::Format($inv, '{0:0.0} To', $Bytes / 1TB) }
    if ($Bytes -ge 1GB) { return [string]::Format($inv, '{0:0.0} Go', $Bytes / 1GB) }
    if ($Bytes -ge 1MB) { return [string]::Format($inv, '{0:0} Mo', $Bytes / 1MB) }
    return [string]::Format($inv, '{0:0} Ko', $Bytes / 1KB)
}

# Découpe une sortie de commande en lignes (fins de ligne, animations \r, codes couleur du terminal).
function Split-OutputLines($Output) {
    foreach ($item in @($Output)) {
        foreach ($part in @($item)) {
            foreach ($l in ([string]$part -split "`n")) {
                ($l.TrimEnd("`r") -replace "\x1b\[[0-9;?]*[ -/]*[@-~]", '' -split "`r")[-1].TrimEnd()
            }
        }
    }
}

# Lance un outil de Windows, recopie sa sortie dans le journal et renvoie son code de sortie.
function Invoke-Native([string]$File, [string[]]$Arguments, [switch]$Unicode) {
    $old = $null
    try { $old = [Console]::OutputEncoding } catch { }
    $code = -1
    try {
        if ($Unicode) { try { [Console]::OutputEncoding = [Text.Encoding]::Unicode } catch { } }
        Add-Out ('> ' + [IO.Path]::GetFileName($File) + ' ' + ($Arguments -join ' '))
        & $File @Arguments 2>&1 | ForEach-Object {
            foreach ($l in @(Split-OutputLines $_)) {
                $t = ([string]$l).Trim() -replace "`0", ''
                if ($t -match '\w') {
                    Add-Out ('  ' + $t)
                    if ($Sync) { $Sync.Status2 = $t }
                    $script:LastNativeLine = $t
                }
            }
        }
        $code = $LASTEXITCODE
    } catch {
        Add-Out ('  ERREUR : ' + $_.Exception.Message)
    } finally {
        if ($old) { try { [Console]::OutputEncoding = $old } catch { } }
    }
    Add-Out ('  code de sortie : ' + $code)
    return $code
}

function Get-FolderSize([string]$Path, [int]$MinAgeDays = 0) {
    if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return [double]0 }
    $cut = (Get-Date).AddDays(-$MinAgeDays)
    $sum = [double]0
    Get-ChildItem -LiteralPath $Path -Recurse -Force -File -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -lt $cut } | ForEach-Object { $sum += $_.Length }
    return $sum
}

function Remove-OldFiles([string]$Path, [int]$MinAgeDays) {
    if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return [double]0 }
    $cut = (Get-Date).AddDays(-$MinAgeDays)
    $freed = [double]0
    foreach ($f in @(Get-ChildItem -LiteralPath $Path -Recurse -Force -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -lt $cut })) {
        try { $len = $f.Length; Remove-Item -LiteralPath $f.FullName -Force -ErrorAction Stop; $freed += $len } catch { }
    }
    # dossiers devenus vides (les plus profonds d'abord)
    foreach ($d in @(Get-ChildItem -LiteralPath $Path -Recurse -Force -Directory -ErrorAction SilentlyContinue |
                     Sort-Object { $_.FullName.Length } -Descending)) {
        try {
            if ($d.LastWriteTime -lt $cut -and -not (Get-ChildItem -LiteralPath $d.FullName -Force -ErrorAction Stop | Select-Object -First 1)) {
                Remove-Item -LiteralPath $d.FullName -Force -ErrorAction Stop
            }
        } catch { }
    }
    return $freed
}

function Get-JunkLocations {
    $sd = $env:SystemDrive
    return @(
        [pscustomobject]@{ Name = 'Fichiers temporaires de votre compte'; Path = $env:TEMP; Age = 2 }
        [pscustomobject]@{ Name = 'Fichiers temporaires de Windows'; Path = (Join-Path $env:SystemRoot 'Temp'); Age = 2 }
        [pscustomobject]@{ Name = 'Cache de téléchargement de Windows Update'; Path = (Join-Path $env:SystemRoot 'SoftwareDistribution\Download'); Age = 0 }
        [pscustomobject]@{ Name = 'Rapports d''erreurs Windows'; Path = (Join-Path $env:ProgramData 'Microsoft\Windows\WER\ReportArchive'); Age = 0 }
        [pscustomobject]@{ Name = 'Rapports d''erreurs en attente'; Path = (Join-Path $env:ProgramData 'Microsoft\Windows\WER\ReportQueue'); Age = 0 }
        [pscustomobject]@{ Name = 'Corbeille'; Path = (Join-Path $sd '$Recycle.Bin'); Age = 0 }
    )
}

$script:IsClient = $true
try { $script:IsClient = ((Get-CimInstance Win32_OperatingSystem -ErrorAction Stop).ProductType -eq 1) } catch { }

# Niveaux : ok, info (conseil), warn (à surveiller), crit (problème important), na (non vérifiable / sans objet)
function New-Result([string]$Level, [string]$Detail, [string[]]$Fixes = @(), $Data = $null) {
    return [pscustomobject]@{ Level = $Level; Detail = $Detail; Fixes = @($Fixes); Data = $Data }
}
function Done([bool]$Ok, [string]$Message) { return @{ Ok = $Ok; Message = $Message } }

$Categories = @('Système', 'Disques', 'Sécurité', 'Réseau', 'Matériel', 'Mises à jour', 'Performances')

# ---------------------------------------------------------------------------------------------
#  Réparations et outils.
#  Run = script lancé en arrière-plan (reçoit $Data). Ui = action de la fenêtre (ouvrir, onglet...).
#  Actions = liste exacte affichée dans la fenêtre de confirmation.
# ---------------------------------------------------------------------------------------------
$Fixes = [ordered]@{}

$Fixes['dismsfc'] = @{
    Title = 'Réparer les fichiers de Windows (DISM + SFC)'; Minutes = 40; Tool = $true
    Actions = @(
        'DISM /Online /Cleanup-Image /RestoreHealth : répare l''image de Windows avec les fichiers officiels de Windows Update (10 à 30 minutes)',
        'sfc /scannow : vérifie et répare les fichiers système protégés (10 à 20 minutes)')
    Run = {
        param($Data)
        Set-Status 'DISM : réparation de l''image Windows (10 à 30 minutes)...'
        $c1 = Invoke-Native (Join-Path $env:SystemRoot 'System32\dism.exe') @('/Online', '/Cleanup-Image', '/RestoreHealth', '/NoRestart')
        Set-Status 'SFC : vérification des fichiers système (10 à 20 minutes)...'
        $script:LastNativeLine = ''
        $c2 = Invoke-Native (Join-Path $env:SystemRoot 'System32\sfc.exe') @('/scannow') -Unicode
        $last = $script:LastNativeLine
        $msg = 'DISM : {0} ; SFC : {1}' -f $(if ($c1 -eq 0) { 'réussi' } else { "code $c1" }), $(if ($last) { $last } else { "code $c2" })
        Done ($c1 -eq 0) ($msg + ' (détails : C:\Windows\Logs\CBS\CBS.log)')
    }
}

$Fixes['cleanup'] = @{
    Title = 'Nettoyer les fichiers inutiles'; Minutes = 3; Tool = $true; Irreversible = $true
    Actions = @(
        'Supprimer les fichiers temporaires de plus de 2 jours (votre compte et Windows)',
        'Vider la corbeille de tous les disques',
        'Vider le cache de téléchargement de Windows Update (les mises à jour installées ne sont pas touchées)',
        'Vider le cache d''Optimisation de la distribution et les anciens rapports d''erreurs Windows')
    Run = {
        param($Data)
        $freed = [double]0
        foreach ($loc in @(Get-JunkLocations)) {
            if ($loc.Name -eq 'Corbeille') { continue }
            Set-Status ('Nettoyage : ' + $loc.Name)
            if ($loc.Path -like '*SoftwareDistribution*') {
                $wu = Get-Service wuauserv -ErrorAction SilentlyContinue
                $wasRunning = $wu -and $wu.Status -eq 'Running'
                try { Stop-Service wuauserv -Force -ErrorAction Stop } catch { }
                $f = Remove-OldFiles $loc.Path 0
                if ($wasRunning) { try { Start-Service wuauserv -ErrorAction Stop } catch { } }
            } else {
                $f = Remove-OldFiles $loc.Path $loc.Age
            }
            Add-Out ('  {0} : {1} libérés' -f $loc.Name, (Format-Size $f))
            $freed += $f
        }
        Set-Status 'Nettoyage : corbeille'
        $rb = Get-FolderSize (Join-Path $env:SystemDrive '$Recycle.Bin')
        try { Clear-RecycleBin -Force -ErrorAction Stop; $freed += $rb; Add-Out ('  Corbeille : {0} libérés' -f (Format-Size $rb)) } catch { Add-Out '  Corbeille déjà vide.' }
        if (Get-Command Delete-DeliveryOptimizationCache -ErrorAction SilentlyContinue) {
            Set-Status 'Nettoyage : cache d''Optimisation de la distribution'
            try { Delete-DeliveryOptimizationCache -Force -ErrorAction Stop; Add-Out '  Cache d''Optimisation de la distribution vidé.' } catch { }
        }
        Done $true ('{0} libérés.' -f (Format-Size $freed))
    }
}

$Fixes['restart'] = @{ Title = 'Redémarrer l''ordinateur'; Ui = 'restart' }
$Fixes['backup'] = @{ Title = 'Ouvrir la sauvegarde Windows'; Ui = 'open'; Target = 'ms-settings:backup' }
$Fixes['opensecurity'] = @{ Title = 'Ouvrir Sécurité Windows'; Ui = 'open'; Target = 'windowsdefender:' }
$Fixes['gotoupdates'] = @{ Title = 'Voir les mises à jour'; Ui = 'tab'; Target = '2' }
$Fixes['netsettings'] = @{ Title = 'Ouvrir les paramètres réseau'; Ui = 'open'; Target = 'ms-settings:network-status' }
$Fixes['devmgmt'] = @{ Title = 'Ouvrir le Gestionnaire de périphériques'; Ui = 'open'; Target = 'devmgmt.msc' }
$Fixes['memtest'] = @{ Title = 'Tester la mémoire (Diagnostic de la mémoire Windows)'; Ui = 'open'; Target = 'mdsched.exe' }
$Fixes['startupapps'] = @{ Title = 'Gérer les applications au démarrage'; Ui = 'open'; Target = 'ms-settings:startupapps' }
$Fixes['taskmgr'] = @{ Title = 'Ouvrir le Gestionnaire des tâches'; Ui = 'open'; Target = 'taskmgr.exe' }
$Fixes['storage'] = @{ Title = 'Ouvrir les paramètres de stockage'; Ui = 'open'; Target = 'ms-settings:storagesense' }

$Fixes['chkdsk'] = @{
    Title = 'Réparer le système de fichiers (chkdsk)'; Minutes = 2; Reboot = $true
    Actions = @(
        'Disque système : marquer le disque pour une vérification complète (chkdsk) au prochain redémarrage (fsutil dirty set)',
        'Autres disques : Repair-Volume -OfflineScanAndFix (le disque est indisponible quelques instants)')
    Run = {
        param($Data)
        $sys = $env:SystemDrive.Substring(0, 1)
        $letters = @($Data | Where-Object { $_ })
        if (-not $letters.Count) { $letters = @($sys) }
        $msgs = @(); $ok = $true
        foreach ($l in $letters) {
            Set-Status ("Disque ${l}: réparation du système de fichiers...")
            if ($l -eq $sys) {
                $c = Invoke-Native (Join-Path $env:SystemRoot 'System32\fsutil.exe') @('dirty', 'set', "${l}:")
                if ($c -eq 0) { $msgs += "${l}: vérifié au prochain redémarrage" } else { $ok = $false; $msgs += "${l}: échec (code $c)" }
            } else {
                try { $r = Repair-Volume -DriveLetter $l -OfflineScanAndFix -ErrorAction Stop; $msgs += "${l}: $r" } catch { $ok = $false; $msgs += "${l}: $($_.Exception.Message)" }
            }
        }
        Done $ok ($msgs -join ' ; ')
    }
}

$Fixes['services'] = @{
    Title = 'Redémarrer les services Windows arrêtés'; Minutes = 1
    Actions = @(
        'Démarrer les services essentiels arrêtés listés dans le problème',
        'Si un service est « Désactivé », remettre son démarrage d''origine (Automatique, ou Manuel pour Windows Update et BITS)')
    Run = {
        param($Data)
        $manual = @('wuauserv', 'BITS', 'W32Time')
        $msgs = @(); $ok = $true
        foreach ($n in @($Data)) {
            Set-Status ('Service : ' + $n)
            try {
                $svc = Get-Service -Name $n -ErrorAction Stop
                if ([string]$svc.StartType -eq 'Disabled') {
                    $t = if ($manual -contains $n) { 'Manual' } else { 'Automatic' }
                    Set-Service -Name $n -StartupType $t -ErrorAction Stop
                    Add-Out ("  $n : démarrage remis sur $t")
                }
                if ($manual -notcontains $n) { Start-Service -Name $n -ErrorAction Stop }
                $msgs += "$n OK"
            } catch { $ok = $false; $msgs += "$n : $($_.Exception.Message)" }
        }
        Done $ok ($msgs -join ' ; ')
    }
}

$Fixes['firewall'] = @{
    Title = 'Réactiver le pare-feu Windows'; Minutes = 1
    Actions = @('Activer le pare-feu Windows Defender pour les réseaux privés, publics et de domaine (Set-NetFirewallProfile -Enabled True)')
    Run = {
        param($Data)
        Set-NetFirewallProfile -Profile Domain, Private, Public -Enabled True -ErrorAction Stop
        Done $true 'Pare-feu activé sur tous les profils.'
    }
}

$Fixes['defrtp'] = @{
    Title = 'Réactiver la protection en temps réel de Microsoft Defender'; Minutes = 1
    Actions = @('Set-MpPreference -DisableRealtimeMonitoring $false (si Windows refuse, Sécurité Windows s''ouvre pour l''activer vous-même)')
    Run = {
        param($Data)
        try { Set-MpPreference -DisableRealtimeMonitoring $false -ErrorAction Stop } catch { Add-Out ('  ' + $_.Exception.Message) }
        Start-Sleep -Seconds 2
        $st = Get-MpComputerStatus -ErrorAction SilentlyContinue
        if ($st -and $st.RealTimeProtectionEnabled) { return (Done $true 'Protection en temps réel activée.') }
        try { Start-Process 'windowsdefender://threat/' } catch { }
        Done $false 'Windows a refusé (protection contre les falsifications ou autre antivirus). Activez « Protection en temps réel » dans la fenêtre Sécurité Windows qui vient de s''ouvrir.'
    }
}

$Fixes['defsig'] = @{
    Title = 'Mettre à jour les définitions de Microsoft Defender'; Minutes = 2; Tool = $true
    Actions = @('Update-MpSignature : télécharge les dernières définitions de virus depuis Microsoft')
    Run = {
        param($Data)
        Set-Status 'Mise à jour des définitions de virus...'
        Update-MpSignature -ErrorAction Stop
        $v = (Get-MpComputerStatus -ErrorAction SilentlyContinue).AntivirusSignatureVersion
        Done $true ('Définitions à jour (version {0}).' -f $v)
    }
}

$Fixes['defscan'] = @{
    Title = 'Analyse rapide antivirus (Microsoft Defender)'; Minutes = 10; Tool = $true
    Actions = @('Start-MpScan -ScanType QuickScan : analyse rapide des emplacements sensibles (5 à 15 minutes). Une menace trouvée est traitée par Defender comme d''habitude.')
    Run = {
        param($Data)
        Set-Status 'Analyse rapide Microsoft Defender (5 à 15 minutes)...'
        $since = Get-Date
        Start-MpScan -ScanType QuickScan -ErrorAction Stop
        $t = @(Get-MpThreatDetection -ErrorAction SilentlyContinue | Where-Object { $_.InitialDetectionTime -ge $since })
        if ($t.Count) { return (Done $false ('{0} menace(s) détectée(s) : ouvrez Sécurité Windows > Historique de protection.' -f $t.Count)) }
        Done $true 'Aucune menace détectée.'
    }
}

$Fixes['flushdns'] = @{
    Title = 'Vider le cache DNS'; Minutes = 1; Tool = $true
    Actions = @('ipconfig /flushdns : efface les adresses Internet mémorisées (sans risque)')
    Run = {
        param($Data)
        $c = Invoke-Native (Join-Path $env:SystemRoot 'System32\ipconfig.exe') @('/flushdns')
        try { Clear-DnsClientCache -ErrorAction Stop } catch { }
        Done ($c -eq 0) 'Cache DNS vidé.'
    }
}

$Fixes['netreset'] = @{
    Title = 'Réinitialiser la configuration réseau'; Minutes = 1; Reboot = $true; Tool = $true
    Actions = @(
        'ipconfig /flushdns : vide le cache DNS',
        'netsh winsock reset : répare la pile réseau (Winsock)',
        'netsh int ip reset : remet les réglages TCP/IP par défaut (une adresse IP fixe éventuelle devra être ressaisie)')
    Run = {
        param($Data)
        $sys = Join-Path $env:SystemRoot 'System32'
        [void](Invoke-Native (Join-Path $sys 'ipconfig.exe') @('/flushdns'))
        $a = Invoke-Native (Join-Path $sys 'netsh.exe') @('winsock', 'reset')
        $b = Invoke-Native (Join-Path $sys 'netsh.exe') @('int', 'ip', 'reset')
        Done (($a -eq 0) -and ($b -eq 0)) 'Réseau réinitialisé : redémarrez le PC pour terminer.'
    }
}

$Fixes['timesync'] = @{
    Title = 'Synchroniser l''horloge'; Minutes = 1; Tool = $true
    Actions = @(
        'Démarrer le service Temps Windows (W32Time)',
        'w32tm /resync /force ; en cas d''échec, utiliser le serveur officiel time.windows.com')
    Run = {
        param($Data)
        $sys = Join-Path $env:SystemRoot 'System32'
        $s = Get-Service W32Time -ErrorAction Stop
        if ([string]$s.StartType -eq 'Disabled') { Set-Service W32Time -StartupType Manual }
        if ($s.Status -ne 'Running') { Start-Service W32Time -ErrorAction Stop; Start-Sleep -Seconds 2 }
        $c = Invoke-Native (Join-Path $sys 'w32tm.exe') @('/resync', '/force')
        if ($c -ne 0) {
            [void](Invoke-Native (Join-Path $sys 'w32tm.exe') @('/config', '/manualpeerlist:time.windows.com,0x9', '/syncfromflags:manual', '/update'))
            Start-Sleep -Seconds 2
            $c = Invoke-Native (Join-Path $sys 'w32tm.exe') @('/resync', '/force')
        }
        Done ($c -eq 0) $(if ($c -eq 0) { 'Horloge synchronisée.' } else { "Synchronisation impossible (code $c)." })
    }
}

$Fixes['devices'] = @{
    Title = 'Relancer les périphériques en erreur'; Minutes = 1
    Actions = @(
        'pnputil /scan-devices : recherche les changements de matériel et réinstalle les pilotes manquants déjà présents dans Windows',
        'pnputil /restart-device : redémarre chaque périphérique en erreur (l''écran ou le son peuvent se couper une seconde)')
    Run = {
        param($Data)
        $pnp = Join-Path $env:SystemRoot 'System32\pnputil.exe'
        Set-Status 'Recherche des changements de matériel...'
        [void](Invoke-Native $pnp @('/scan-devices'))
        if ($Build -ge 19041 -or [Environment]::OSVersion.Version.Build -ge 19041) {
            foreach ($id in @($Data)) {
                Set-Status ('Redémarrage du périphérique : ' + $id)
                [void](Invoke-Native $pnp @('/restart-device', $id))
            }
        }
        Start-Sleep -Seconds 2
        $still = @(Get-CimInstance Win32_PnPEntity -ErrorAction SilentlyContinue | Where-Object { @($Data) -contains $_.PNPDeviceID -and $_.ConfigManagerErrorCode -notin 0, 22 })
        if ($still.Count) { return (Done $false ('{0} périphérique(s) toujours en erreur : cherchez un pilote dans l''onglet Mises à jour (Windows Update) ou sur le site du fabricant.' -f $still.Count)) }
        Done $true 'Périphériques relancés.'
    }
}

$Fixes['restorepoint'] = @{
    Title = 'Créer un point de restauration'; Minutes = 1; Tool = $true
    Actions = @('Activer la protection du système sur le disque Windows si besoin, puis créer un point de restauration (Checkpoint-Computer)')
    Run = {
        param($Data)
        Set-Status 'Création du point de restauration Windows...'
        $key = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
        $old = (Get-ItemProperty -LiteralPath $key -Name 'SystemRestorePointCreationFrequency' -ErrorAction SilentlyContinue).SystemRestorePointCreationFrequency
        try {
            # Windows limite à un point par 24 h : la limite est levée le temps de la création.
            Set-ItemProperty -LiteralPath $key -Name 'SystemRestorePointCreationFrequency' -Value 0 -Type DWord -ErrorAction SilentlyContinue
            if (@($Data) -notcontains 'auto') { Enable-ComputerRestore -Drive ($env:SystemDrive + '\') -ErrorAction Stop }
            Checkpoint-Computer -Description 'Dashboard PC - avant réparation' -RestorePointType MODIFY_SETTINGS -ErrorAction Stop -WarningAction Stop
            Done $true 'Point de restauration créé.'
        } catch {
            Done $false ('Point de restauration impossible : ' + $_.Exception.Message)
        } finally {
            if ($null -ne $old) { Set-ItemProperty -LiteralPath $key -Name 'SystemRestorePointCreationFrequency' -Value $old -Type DWord -ErrorAction SilentlyContinue }
            else { Remove-ItemProperty -LiteralPath $key -Name 'SystemRestorePointCreationFrequency' -ErrorAction SilentlyContinue }
        }
    }
}

$Fixes['spooler'] = @{
    Title = 'Débloquer la file d''impression'; Minutes = 1; Tool = $true
    Actions = @(
        'Arrêter le service Spouleur d''impression',
        'Supprimer les documents bloqués dans C:\Windows\System32\spool\PRINTERS (ils devront être réimprimés)',
        'Redémarrer le service Spouleur d''impression')
    Run = {
        param($Data)
        Stop-Service Spooler -Force -ErrorAction Stop
        $dir = Join-Path $env:SystemRoot 'System32\spool\PRINTERS'
        $n = 0
        foreach ($f in @(Get-ChildItem -LiteralPath $dir -File -Force -ErrorAction SilentlyContinue)) {
            try { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction Stop; $n++ } catch { }
        }
        Start-Service Spooler -ErrorAction Stop
        Done $true ('{0} fichier(s) d''impression supprimé(s), spouleur redémarré.' -f $n)
    }
}

$Fixes['wureset'] = @{
    Title = 'Réparer Windows Update'; Minutes = 2; Tool = $true
    Actions = @(
        'Arrêter les services Windows Update, BITS et Services de chiffrement',
        'Renommer les dossiers SoftwareDistribution et catroot2 en « .old-date » (rien n''est supprimé ; l''historique affiché des mises à jour repart de zéro)',
        'Redémarrer ces services ; Windows recrée des dossiers propres')
    Run = {
        param($Data)
        $svcs = @('wuauserv', 'BITS', 'CryptSvc')
        foreach ($s in $svcs) { Set-Status ('Arrêt : ' + $s); try { Stop-Service $s -Force -ErrorAction Stop } catch { Add-Out ("  $s : " + $_.Exception.Message) } }
        Start-Sleep -Seconds 2
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $msgs = @()
        foreach ($p in @((Join-Path $env:SystemRoot 'SoftwareDistribution'), (Join-Path $env:SystemRoot 'System32\catroot2'))) {
            if (Test-Path -LiteralPath $p) {
                try { Rename-Item -LiteralPath $p -NewName ((Split-Path $p -Leaf) + '.old-' + $stamp) -ErrorAction Stop; $msgs += ((Split-Path $p -Leaf) + ' renommé') }
                catch { $msgs += ((Split-Path $p -Leaf) + ' : ' + $_.Exception.Message) }
            }
        }
        foreach ($s in $svcs) { Set-Status ('Démarrage : ' + $s); try { Start-Service $s -ErrorAction Stop } catch { } }
        Done $true ($msgs -join ' ; ')
    }
}

$Fixes['explorer'] = @{
    Title = 'Redémarrer l''Explorateur Windows'; Minutes = 1; Tool = $true
    Actions = @('Fermer puis relancer explorer.exe (barre des tâches et bureau) : utile si la barre des tâches ou le menu Démarrer ne répondent plus. Les fenêtres de l''Explorateur ouvertes seront fermées.')
    Run = {
        param($Data)
        Get-Process explorer -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 3
        if (-not (Get-Process explorer -ErrorAction SilentlyContinue)) { Start-Process (Join-Path $env:SystemRoot 'explorer.exe') }
        Done $true 'Explorateur relancé.'
    }
}

$Fixes['storereset'] = @{
    Title = 'Réinitialiser le cache du Microsoft Store'; Minutes = 1; Tool = $true
    Actions = @('wsreset.exe : vide le cache du Microsoft Store (vos applications et achats ne sont pas touchés). Le Store s''ouvre ensuite.')
    Run = {
        param($Data)
        Start-Process (Join-Path $env:SystemRoot 'System32\wsreset.exe') -Wait -ErrorAction Stop
        Done $true 'Cache du Microsoft Store vidé.'
    }
}

$Fixes['hosts'] = @{
    Title = 'Remettre le fichier hosts d''origine'; Minutes = 1; Irreversible = $false
    Actions = @(
        'Sauvegarder C:\Windows\System32\drivers\etc\hosts sous le nom « hosts.sauvegarde-date »',
        'Remettre le contenu d''origine de Windows (aucune redirection de site)')
    Run = {
        param($Data)
        $h = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
        $bak = $h + '.sauvegarde-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
        Copy-Item -LiteralPath $h -Destination $bak -Force -ErrorAction Stop
        $default = @(
            '# Copyright (c) 1993-2009 Microsoft Corp.', '#',
            '# This is a sample HOSTS file used by Microsoft TCP/IP for Windows.', '#',
            '# localhost name resolution is handled within DNS itself.',
            '#	127.0.0.1       localhost', '#	::1             localhost')
        Set-Content -LiteralPath $h -Value $default -Encoding ASCII -ErrorAction Stop
        Done $true ('Fichier hosts remis d''origine (sauvegarde : {0}).' -f $bak)
    }
}

$Fixes['uac'] = @{
    Title = 'Réactiver le Contrôle de compte d''utilisateur (UAC)'; Minutes = 1; Reboot = $true
    Actions = @('Remettre EnableLUA = 1 dans HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System (réglage par défaut de Windows, redémarrage nécessaire)')
    Run = {
        param($Data)
        Set-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' -Name 'EnableLUA' -Value 1 -Type DWord -ErrorAction Stop
        Done $true 'UAC réactivé : redémarrez le PC.'
    }
}

# ---------------------------------------------------------------------------------------------
#  Vérifications (lecture seule : aucune ne modifie le PC).
#  Le premier élément de Fixes est la réparation recommandée.
# ---------------------------------------------------------------------------------------------
$Checks = @(
    @{ Id = 'image'; Cat = 'Système'; Title = 'Intégrité de Windows'; Test = {
        $h = [string](Repair-WindowsImage -Online -CheckHealth -ErrorAction Stop).ImageHealthState
        if ($h -eq 'Healthy') { return (New-Result 'ok' 'L''image de Windows est saine (DISM /CheckHealth). En cas de bug inexpliqué, l''outil « Réparer les fichiers de Windows » fait une vérification complète.') }
        if ($h -eq 'Repairable') { return (New-Result 'crit' 'Des composants de Windows sont endommagés mais réparables : lancez la réparation DISM + SFC.' @('dismsfc')) }
        New-Result 'crit' ("État de l'image Windows : $h. Tentez la réparation DISM + SFC ; si elle échoue, utilisez Paramètres > Système > Récupération > « Résoudre les problèmes avec Windows Update ».") @('dismsfc')
    } }

    @{ Id = 'reboot'; Cat = 'Système'; Title = 'Redémarrage en attente'; Test = {
        $r = @()
        if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') { $r += 'composants Windows' }
        if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') { $r += 'Windows Update' }
        $boot = (Get-CimInstance Win32_OperatingSystem -ErrorAction Stop).LastBootUpTime
        $days = [int]((Get-Date) - $boot).TotalDays
        if ($r.Count) { return (New-Result 'warn' ('Un redémarrage est nécessaire pour terminer une installation ({0}). Tant qu''il n''est pas fait, d''autres mises à jour ou réparations peuvent échouer.' -f ($r -join ', ')) @('restart')) }
        if ($days -ge 7) { return (New-Result 'info' ('Le PC n''a pas redémarré depuis {0} jours (« Arrêter » ne remet pas Windows à zéro quand le démarrage rapide est actif). Un redémarrage libère la mémoire et termine les mises à jour.' -f $days) @('restart')) }
        New-Result 'ok' ('Aucun redémarrage en attente. Dernier démarrage il y a {0} jour(s).' -f $days)
    } }

    @{ Id = 'space'; Cat = 'Disques'; Title = 'Espace disque'; Test = {
        $sys = $env:SystemDrive
        $level = 'ok'; $lines = @()
        foreach ($d in @(Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' -ErrorAction Stop)) {
            if (-not $d.Size) { continue }
            $pct = 100 * $d.FreeSpace / $d.Size
            $lines += ('{0} {1:0} % libre ({2} sur {3})' -f $d.DeviceID, $pct, (Format-Size $d.FreeSpace), (Format-Size $d.Size))
            if ($d.DeviceID -eq $sys) {
                if ($pct -lt 5 -or $d.FreeSpace -lt 5GB) { $level = 'crit' }
                elseif (($pct -lt 12 -or $d.FreeSpace -lt 15GB) -and $level -ne 'crit') { $level = 'warn' }
            } elseif ($pct -lt 5 -and $level -eq 'ok') { $level = 'info' }
        }
        $txt = $lines -join ' · '
        switch ($level) {
            'crit' { New-Result 'crit' ("Le disque Windows est presque plein : Windows ralentit et les mises à jour échouent. $txt") @('cleanup', 'storage') }
            'warn' { New-Result 'warn' ("Le disque Windows commence à manquer de place. $txt") @('cleanup', 'storage') }
            'info' { New-Result 'info' ("Un disque de données est presque plein. $txt") @('storage') }
            default { New-Result 'ok' $txt }
        }
    } }

    @{ Id = 'junk'; Cat = 'Disques'; Title = 'Fichiers inutiles'; Test = {
        $total = [double]0; $parts = @()
        foreach ($loc in @(Get-JunkLocations)) {
            $s = Get-FolderSize $loc.Path $loc.Age
            if ($s -ge 50MB) { $parts += ('{0} : {1}' -f $loc.Name, (Format-Size $s)) }
            $total += $s
        }
        $detail = ('{0} récupérables. {1}' -f (Format-Size $total), ($parts -join ' · '))
        if ($total -ge 5GB) { return (New-Result 'warn' $detail @('cleanup') $total) }
        if ($total -ge 1GB) { return (New-Result 'info' $detail @('cleanup') $total) }
        New-Result 'ok' ('Peu de fichiers inutiles ({0}).' -f (Format-Size $total)) @() $total
    } }

    @{ Id = 'diskhealth'; Cat = 'Disques'; Title = 'Santé des disques'; Test = {
        $disks = @(Get-PhysicalDisk -ErrorAction Stop)
        $level = 'ok'; $lines = @()
        foreach ($d in $disks) {
            $hs = [string]$d.HealthStatus
            $line = '{0} ({1}) : {2}' -f $d.FriendlyName, $d.MediaType, $(switch ($hs) { 'Healthy' { 'bon état' } 'Warning' { 'avertissement' } 'Unhealthy' { 'défaillant' } default { $hs } })
            try {
                $rc = $d | Get-StorageReliabilityCounter -ErrorAction Stop
                if ($null -ne $rc.Wear -and $rc.Wear -gt 0) { $line += (', usure {0} %' -f $rc.Wear); if ($rc.Wear -ge 90 -and $level -eq 'ok') { $level = 'warn' } }
                if ($rc.Temperature) { $line += (', {0} °C' -f $rc.Temperature) }
            } catch { }
            if ($hs -eq 'Unhealthy') { $level = 'crit' } elseif ($hs -eq 'Warning' -and $level -ne 'crit') { $level = 'warn' }
            $lines += $line
        }
        $txt = $lines -join ' · '
        if ($level -eq 'crit') { return (New-Result 'crit' ("Un disque signale une défaillance : sauvegardez vos fichiers MAINTENANT et prévoyez son remplacement. $txt") @('backup')) }
        if ($level -eq 'warn') { return (New-Result 'warn' ("Un disque montre des signes d'usure : faites une sauvegarde de vos fichiers. $txt") @('backup')) }
        New-Result 'ok' $txt
    } }

    @{ Id = 'volume'; Cat = 'Disques'; Title = 'Système de fichiers'; Test = {
        $bad = @()
        foreach ($v in @(Get-Volume -ErrorAction Stop | Where-Object { $_.DriveLetter -and [string]$_.DriveType -eq 'Fixed' })) {
            $hs = [string]$v.HealthStatus
            if ($hs -and $hs -ne 'Healthy' -and $hs -ne '0') { $bad += [pscustomobject]@{ L = [string]$v.DriveLetter; S = $hs } }
        }
        if ($bad.Count) { return (New-Result 'warn' ('Erreurs du système de fichiers à corriger : {0}.' -f (($bad | ForEach-Object { "$($_.L): $($_.S)" }) -join ', ')) @('chkdsk') @($bad | ForEach-Object { $_.L })) }
        New-Result 'ok' 'Aucune erreur signalée sur les disques (NTFS).'
    } }

    @{ Id = 'services'; Cat = 'Système'; Title = 'Services essentiels de Windows'; Test = {
        $expected = [ordered]@{
            Winmgmt = 'Infrastructure de gestion Windows'; EventLog = 'Journal d''événements'; Dnscache = 'Client DNS'
            Dhcp = 'Client DHCP'; nsi = 'Service Interface Store réseau'; mpssvc = 'Pare-feu Windows Defender'
            BFE = 'Moteur de filtrage de base'; CryptSvc = 'Services de chiffrement'; Schedule = 'Planificateur de tâches'
            LanmanWorkstation = 'Station de travail'; Power = 'Alimentation'; PlugPlay = 'Plug-and-Play'
            ProfSvc = 'Service de profil utilisateur'; SENS = 'Notification d''événements système'
        }
        if ($script:IsClient) {
            $expected['Audiosrv'] = 'Audio Windows'; $expected['AudioEndpointBuilder'] = 'Générateur de points de terminaison audio'
            $expected['Themes'] = 'Thèmes'
        }
        $bad = @(); $names = @()
        foreach ($n in $expected.Keys) {
            $s = Get-Service -Name $n -ErrorAction SilentlyContinue
            if ($s -and $s.Status -ne 'Running') { $bad += ('{0} ({1})' -f $expected[$n], $(if ([string]$s.StartType -eq 'Disabled') { 'désactivé' } else { 'arrêté' })); $names += $n }
        }
        foreach ($n in @('wuauserv', 'BITS')) {
            $s = Get-Service -Name $n -ErrorAction SilentlyContinue
            if ($s -and [string]$s.StartType -eq 'Disabled') { $bad += ('{0} (désactivé : plus aucune mise à jour)' -f $(if ($n -eq 'wuauserv') { 'Windows Update' } else { 'Service de transfert intelligent (BITS)' })); $names += $n }
        }
        if ($bad.Count) { return (New-Result 'crit' ('Service(s) arrêté(s) : {0}.' -f ($bad -join ', ')) @('services') $names) }
        New-Result 'ok' ('Les {0} services essentiels vérifiés fonctionnent.' -f ($expected.Count + 2))
    } }

    @{ Id = 'firewall'; Cat = 'Sécurité'; Title = 'Pare-feu'; Test = {
        $off = @(Get-NetFirewallProfile -ErrorAction Stop | Where-Object { [string]$_.Enabled -ne 'True' } | ForEach-Object { [string]$_.Name })
        if (-not $off.Count) { return (New-Result 'ok' 'Le pare-feu Windows est actif sur tous les réseaux.') }
        $other = @(Get-CimInstance -Namespace root/SecurityCenter2 -ClassName FirewallProduct -ErrorAction SilentlyContinue)
        if ($other.Count) { return (New-Result 'info' ('Pare-feu Windows désactivé ({0}), mais un autre pare-feu est installé : {1}.' -f ($off -join ', '), (($other | ForEach-Object { $_.displayName }) -join ', '))) }
        New-Result 'crit' ('Le pare-feu est DÉSACTIVÉ pour : {0}. Votre PC est exposé sur le réseau.' -f ($off -join ', ')) @('firewall')
    } }

    @{ Id = 'antivirus'; Cat = 'Sécurité'; Title = 'Antivirus'; Test = {
        $av = @(Get-CimInstance -Namespace root/SecurityCenter2 -ClassName AntiVirusProduct -ErrorAction SilentlyContinue)
        $mp = Get-MpComputerStatus -ErrorAction SilentlyContinue
        $active = @($av | Where-Object { ('{0:X6}' -f [int]$_.productState).Substring(2, 2) -in '10', '11' })
        $third = @($active | Where-Object { $_.displayName -notmatch 'Defender' })
        if ($third.Count) {
            $old = @($third | Where-Object { ('{0:X6}' -f [int]$_.productState).Substring(4, 2) -ne '00' })
            if ($old.Count) { return (New-Result 'warn' ('Antivirus {0} : définitions pas à jour. Ouvrez-le pour le mettre à jour.' -f $old[0].displayName) @('opensecurity')) }
            return (New-Result 'ok' ('Protégé par {0}.' -f (($third | ForEach-Object { $_.displayName }) -join ', ')))
        }
        if (-not $mp) {
            if ($av.Count) { return (New-Result 'crit' 'Aucun antivirus actif : votre PC n''est pas protégé.' @('opensecurity')) }
            return (New-Result 'na' 'État de l''antivirus non disponible sur ce système.')
        }
        if (-not $mp.RealTimeProtectionEnabled -or -not $mp.AntivirusEnabled) { return (New-Result 'crit' 'La protection en temps réel de Microsoft Defender est DÉSACTIVÉE : votre PC n''est pas protégé.' @('defrtp', 'opensecurity')) }
        if ($mp.AntivirusSignatureAge -ge 3) { return (New-Result 'warn' ('Les définitions de virus de Microsoft Defender ont {0} jours.' -f $mp.AntivirusSignatureAge) @('defsig')) }
        if ($mp.QuickScanAge -ge 14 -and $mp.QuickScanAge -lt 4000) { return (New-Result 'info' ('Microsoft Defender est actif et à jour, mais aucune analyse rapide depuis {0} jours.' -f $mp.QuickScanAge) @('defscan')) }
        New-Result 'ok' ('Microsoft Defender actif, définitions à jour ({0}).' -f $mp.AntivirusSignatureVersion)
    } }

    @{ Id = 'uac'; Cat = 'Sécurité'; Title = 'Contrôle de compte d''utilisateur (UAC)'; Test = {
        $v = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' -Name EnableLUA -ErrorAction SilentlyContinue).EnableLUA
        if ($null -ne $v -and [int]$v -eq 0) { return (New-Result 'warn' 'L''UAC est désactivé : n''importe quel programme peut modifier Windows sans vous demander. Les applications du Store peuvent aussi ne plus s''ouvrir.' @('uac')) }
        New-Result 'ok' 'L''UAC est actif : Windows demande votre accord avant les changements importants.'
    } }

    @{ Id = 'hosts'; Cat = 'Sécurité'; Title = 'Fichier hosts (redirections de sites)'; Test = {
        $h = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
        $lines = @(Get-Content -LiteralPath $h -ErrorAction Stop | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') -and $_ -notmatch '^\S+\s+localhost(\s|$)' })
        if (-not $lines.Count) { return (New-Result 'ok' 'Aucune redirection de site.') }
        $sus = @($lines | Where-Object { $_ -match 'microsoft|windowsupdate|windows\.com|google|bing|defender|avast|norton|kaspersky|mcafee|bitdefender|eset|malwarebytes' })
        $show = (@($lines | Select-Object -First 4) -join ' | ')
        if ($sus.Count) { return (New-Result 'warn' ("$($lines.Count) redirection(s), dont certaines bloquent des sites de sécurité ou de mises à jour (signe possible de logiciel malveillant ou d'« activateur ») : $show") @('hosts') $lines) }
        New-Result 'info' ("$($lines.Count) redirection(s) ajoutée(s) (souvent un bloqueur de publicités ou un logiciel de développement) : $show") @('hosts') $lines
    } }

    @{ Id = 'network'; Cat = 'Réseau'; Title = 'Connexion Internet'; Test = {
        $up = @([Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() | Where-Object {
            $_.OperationalStatus -eq 'Up' -and $_.NetworkInterfaceType -ne 'Loopback' -and $_.NetworkInterfaceType -ne 'Tunnel' })
        if (-not $up.Count) { return (New-Result 'crit' 'Aucune connexion réseau active (câble débranché, Wi-Fi ou mode Avion ?).' @('netsettings', 'netreset')) }
        $dnsOk = $false
        try { $dnsOk = @([Net.Dns]::GetHostAddresses('www.msftconnecttest.com')).Count -gt 0 } catch { }
        $httpOk = $false
        $sw = [Diagnostics.Stopwatch]::StartNew()
        try {
            $req = [Net.WebRequest]::Create('http://www.msftconnecttest.com/connecttest.txt')
            $req.Timeout = 6000
            $resp = $req.GetResponse()
            $txt = (New-Object IO.StreamReader($resp.GetResponseStream())).ReadToEnd()
            $resp.Close()
            $httpOk = $txt -like 'Microsoft Connect Test*'
        } catch { }
        $ms = $sw.ElapsedMilliseconds
        if (-not $dnsOk) {
            $ipOk = $false
            try { $ipOk = ((New-Object Net.NetworkInformation.Ping).Send('1.1.1.1', 2000).Status -eq 'Success') } catch { }
            if ($ipOk) { return (New-Result 'warn' 'Internet répond, mais les noms de sites ne sont pas trouvés (problème DNS).' @('flushdns', 'netreset')) }
            return (New-Result 'crit' 'Pas d''accès à Internet. Vérifiez la box ou le Wi-Fi, puis essayez les réparations réseau.' @('flushdns', 'netreset', 'netsettings'))
        }
        if (-not $httpOk) { return (New-Result 'warn' 'Connecté au réseau, mais le test Internet de Microsoft échoue (portail Wi-Fi à valider, proxy ou pare-feu).' @('flushdns', 'netreset')) }
        if ($ms -gt 2500) { return (New-Result 'info' ('Internet fonctionne mais répond lentement ({0} ms).' -f $ms) @('flushdns')) }
        New-Result 'ok' ('Internet fonctionne (réponse en {0} ms).' -f $ms)
    } }

    @{ Id = 'clock'; Cat = 'Réseau'; Title = 'Heure de Windows'; Test = {
        try {
            $req = [Net.WebRequest]::Create('http://www.msftconnecttest.com/connecttest.txt')
            $req.Timeout = 6000; $req.Method = 'HEAD'
            $resp = $req.GetResponse(); $d = $resp.Headers['Date']; $resp.Close()
        } catch { return (New-Result 'na' 'Impossible de comparer l''heure (pas d''Internet).') }
        if (-not $d) { return (New-Result 'na' 'Impossible de comparer l''heure.') }
        $net = [DateTime]::Parse($d, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal)
        $skew = [int][Math]::Abs(([DateTime]::UtcNow - $net).TotalSeconds)
        if ($skew -gt 120) { return (New-Result 'warn' ('L''horloge a {0} minute(s) d''écart : les sites sécurisés, Windows Update et le Store peuvent échouer.' -f [int]($skew / 60)) @('timesync')) }
        New-Result 'ok' ('Horloge à l''heure (écart {0} s).' -f $skew)
    } }

    @{ Id = 'devices'; Cat = 'Matériel'; Title = 'Périphériques et pilotes'; Test = {
        $codes = @{ 1 = 'mal configuré'; 3 = 'pilote endommagé'; 10 = 'ne peut pas démarrer'; 12 = 'conflit de ressources'; 18 = 'à réinstaller'; 19 = 'configuration endommagée'; 28 = 'pilote non installé'; 31 = 'ne fonctionne pas correctement'; 39 = 'pilote introuvable ou endommagé'; 43 = 'arrêté après un problème'; 48 = 'pilote bloqué'; 52 = 'signature du pilote invalide' }
        $bad = @(Get-CimInstance Win32_PnPEntity -ErrorAction Stop | Where-Object { $_.ConfigManagerErrorCode -and $_.ConfigManagerErrorCode -notin 0, 22, 24, 45 })
        if (-not $bad.Count) { return (New-Result 'ok' 'Tous les périphériques fonctionnent.') }
        $list = @($bad | Select-Object -First 5 | ForEach-Object {
            $n = if ($_.Name) { $_.Name } else { $_.PNPDeviceID }
            $c = [int]$_.ConfigManagerErrorCode
            '{0} ({1})' -f $n, $(if ($codes.ContainsKey($c)) { $codes[$c] } else { "code $c" }) })
        New-Result 'warn' ('{0} périphérique(s) en erreur : {1}. Les pilotes manquants sont souvent proposés dans l''onglet Mises à jour (Windows Update).' -f $bad.Count, ($list -join ', ')) @('devices', 'gotoupdates', 'devmgmt') @($bad | ForEach-Object { $_.PNPDeviceID })
    } }

    @{ Id = 'crashes'; Cat = 'Matériel'; Title = 'Écrans bleus et arrêts brutaux (14 jours)'; Test = {
        $ev = @(Get-WinEvent -FilterHashtable @{ LogName = 'System'; Id = 41, 1001, 6008; StartTime = (Get-Date).AddDays(-14) } -ErrorAction SilentlyContinue)
        $bsod = @($ev | Where-Object { $_.Id -eq 1001 -and $_.ProviderName -eq 'Microsoft-Windows-WER-SystemErrorReporting' }).Count
        $k41 = @($ev | Where-Object { $_.Id -eq 41 -and $_.ProviderName -eq 'Microsoft-Windows-Kernel-Power' }).Count
        $u = @($ev | Where-Object { $_.Id -eq 6008 }).Count
        $brutal = [Math]::Max($k41, $u)
        if ($bsod -ge 2) { return (New-Result 'crit' ('{0} écrans bleus en 14 jours. Causes fréquentes : pilote (graphique surtout), mémoire, fichiers Windows endommagés, surchauffe.' -f $bsod) @('dismsfc', 'gotoupdates', 'memtest')) }
        if ($bsod -eq 1) { return (New-Result 'warn' 'Un écran bleu en 14 jours. S''il se répète, réparez Windows et mettez à jour les pilotes.' @('dismsfc', 'gotoupdates', 'memtest')) }
        if ($brutal -ge 3) { return (New-Result 'warn' ('{0} arrêts brutaux en 14 jours (coupure de courant, bouton maintenu, surchauffe ou alimentation fatiguée).' -f $brutal) @('dismsfc', 'memtest')) }
        if ($brutal -ge 1) { return (New-Result 'info' ('{0} arrêt(s) brutal(aux) en 14 jours (coupure de courant ou bouton maintenu ?).' -f $brutal)) }
        New-Result 'ok' 'Aucun écran bleu ni arrêt brutal.'
    } }

    @{ Id = 'appcrash'; Cat = 'Performances'; Title = 'Logiciels qui plantent (7 jours)'; Test = {
        $ev = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Application Error'; Id = 1000; StartTime = (Get-Date).AddDays(-7) } -MaxEvents 500 -ErrorAction SilentlyContinue)
        if ($ev.Count -lt 5) { return (New-Result 'ok' ('{0} plantage(s) de logiciel en 7 jours.' -f $ev.Count)) }
        $top = @($ev | ForEach-Object { [string]$_.Properties[0].Value } | Group-Object | Sort-Object Count -Descending | Select-Object -First 3 | ForEach-Object { '{0} ({1} fois)' -f $_.Name, $_.Count })
        New-Result 'info' ('{0} plantages en 7 jours, surtout : {1}. Une mise à jour de ces logiciels corrige souvent le problème.' -f $ev.Count, ($top -join ', ')) @('gotoupdates')
    } }

    @{ Id = 'winupdate'; Cat = 'Mises à jour'; Title = 'Windows Update'; Test = {
        $au = New-Object -ComObject Microsoft.Update.AutoUpdate
        $last = $au.Results.LastInstallationSuccessDate
        if (-not $last -or ([datetime]$last).Year -lt 2000) { return (New-Result 'info' 'Date de la dernière mise à jour inconnue. Vérifiez les mises à jour Windows.' @('gotoupdates')) }
        $days = [int]([DateTime]::UtcNow - [datetime]$last).TotalDays
        if ($days -ge 60) { return (New-Result 'warn' ('Aucune mise à jour Windows installée depuis {0} jours : des failles de sécurité ne sont peut-être pas corrigées.' -f $days) @('gotoupdates', 'wureset')) }
        if ($days -ge 35) { return (New-Result 'info' ('Dernière mise à jour Windows il y a {0} jours.' -f $days) @('gotoupdates')) }
        New-Result 'ok' ('Dernière mise à jour Windows installée il y a {0} jour(s).' -f $days)
    } }

    @{ Id = 'restore'; Cat = 'Système'; Title = 'Points de restauration'; Test = {
        if (-not (Get-Command Get-ComputerRestorePoint -ErrorAction SilentlyContinue)) { return (New-Result 'na' 'Non disponible sur cette édition de Windows.') }
        if (-not $script:IsClient) { return (New-Result 'na' 'Non disponible sur Windows Server.') }
        try { $rp = @(Get-ComputerRestorePoint -ErrorAction Stop) } catch { return (New-Result 'na' ('Points de restauration non disponibles : ' + $_.Exception.Message)) }
        if (-not $rp.Count) { return (New-Result 'warn' 'Aucun point de restauration : en cas de problème après une mise à jour ou une installation, impossible de revenir en arrière.' @('restorepoint')) }
        $lastRp = ($rp | ForEach-Object { [Management.ManagementDateTimeConverter]::ToDateTime($_.CreationTime) } | Sort-Object -Descending | Select-Object -First 1)
        $days = [int]((Get-Date) - $lastRp).TotalDays
        if ($days -gt 30) { return (New-Result 'info' ('Dernier point de restauration il y a {0} jours.' -f $days) @('restorepoint')) }
        New-Result 'ok' ('{0} point(s) de restauration, le dernier il y a {1} jour(s).' -f $rp.Count, $days)
    } }

    @{ Id = 'spooler'; Cat = 'Matériel'; Title = 'File d''impression'; Test = {
        $dir = Join-Path $env:SystemRoot 'System32\spool\PRINTERS'
        $old = @(Get-ChildItem -LiteralPath $dir -File -Force -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -lt (Get-Date).AddHours(-2) })
        $s = Get-Service Spooler -ErrorAction SilentlyContinue
        if ($s -and $s.Status -ne 'Running' -and [string]$s.StartType -ne 'Disabled') { return (New-Result 'warn' 'Le service d''impression est arrêté : impossible d''imprimer.' @('spooler')) }
        if ($old.Count) { return (New-Result 'warn' ('{0} document(s) bloqué(s) dans la file d''impression depuis plus de 2 heures.' -f $old.Count) @('spooler')) }
        New-Result 'ok' 'Aucune impression bloquée.'
    } }

    @{ Id = 'startup'; Cat = 'Performances'; Title = 'Programmes au démarrage'; Test = {
        $n = 0
        $sources = @(
            @('HKCU:\Software\Microsoft\Windows\CurrentVersion\Run', 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'),
            @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run', 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'),
            @('HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run', 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32'))
        foreach ($s in $sources) {
            $k = Get-Item -LiteralPath $s[0] -ErrorAction SilentlyContinue
            if (-not $k) { continue }
            $ap = Get-ItemProperty -LiteralPath $s[1] -ErrorAction SilentlyContinue
            foreach ($name in $k.GetValueNames()) {
                if (-not $name) { continue }
                $b = $null; if ($ap) { $b = $ap.$name }
                if ($b -is [byte[]] -and $b.Length -and ($b[0] -band 1)) { continue }   # désactivé dans le Gestionnaire des tâches
                $n++
            }
        }
        foreach ($f in @([Environment]::GetFolderPath('Startup'), [Environment]::GetFolderPath('CommonStartup'))) {
            if ($f) { $n += @(Get-ChildItem -LiteralPath $f -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -ne 'desktop.ini' }).Count }
        }
        if ($n -ge 15) { return (New-Result 'info' ('{0} programmes se lancent avec Windows : le démarrage est ralenti. Désactivez ceux dont vous n''avez pas besoin tout de suite.' -f $n) @('startupapps')) }
        New-Result 'ok' ('{0} programme(s) au démarrage.' -f $n)
    } }

    @{ Id = 'memory'; Cat = 'Performances'; Title = 'Mémoire vive'; Test = {
        $os = Get-CimInstance Win32_OperatingSystem -ErrorAction Stop
        $total = [double]$os.TotalVisibleMemorySize * 1KB
        $used = 100 - 100 * $os.FreePhysicalMemory / $os.TotalVisibleMemorySize
        $top = @(Get-Process -ErrorAction SilentlyContinue | Sort-Object WorkingSet64 -Descending | Select-Object -First 3 | ForEach-Object { '{0} ({1})' -f $_.ProcessName, (Format-Size $_.WorkingSet64) })
        $txt = ('{0:0} % utilisés sur {1}. Plus gros consommateurs : {2}.' -f $used, (Format-Size $total), ($top -join ', '))
        if ($used -ge 92) { return (New-Result 'warn' ("Mémoire presque pleine : le PC ralentit. $txt") @('taskmgr')) }
        if ($total -lt 7.5GB) { return (New-Result 'info' ("Peu de mémoire pour Windows 11 (8 Go ou plus conseillés). $txt") @('taskmgr')) }
        New-Result 'ok' $txt
    } }

    @{ Id = 'battery'; Cat = 'Matériel'; Title = 'Batterie'; Test = {
        if (-not @(Get-CimInstance Win32_Battery -ErrorAction SilentlyContinue).Count) { return (New-Result 'na' 'Pas de batterie (PC de bureau).') }
        $f = Join-Path $env:TEMP ('dashboard-batterie-{0}.xml' -f [guid]::NewGuid().ToString('N'))
        try {
            & (Join-Path $env:SystemRoot 'System32\powercfg.exe') /batteryreport /xml /output $f 2>&1 | Out-Null
            [xml]$x = Get-Content -LiteralPath $f -Raw -ErrorAction Stop
            $b = @($x.BatteryReport.Batteries.Battery)[0]
            $design = [double]$b.DesignCapacity; $full = [double]$b.FullChargeCapacity
            if ($design -le 0) { return (New-Result 'na' 'Capacité de la batterie non communiquée.') }
            $pct = [int](100 * $full / $design)
            $txt = ('Capacité : {0} % de la capacité d''origine{1}.' -f [Math]::Min(100, $pct), $(if ($b.CycleCount) { ", $($b.CycleCount) cycles" } else { '' }))
            if ($pct -lt 60) { return (New-Result 'warn' ("Batterie très usée. $txt Pensez à la faire remplacer.")) }
            if ($pct -lt 80) { return (New-Result 'info' ("Batterie un peu usée. $txt")) }
            New-Result 'ok' $txt
        } finally { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue }
    } }
)

function Invoke-Scan {
    $i = 0
    foreach ($c in $Checks) {
        Set-Status ('Analyse : ' + $c.Title) ($i / $Checks.Count)
        $i++
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $r = $null
        try { $r = @(& $c.Test) | Where-Object { $_ -and $_.PSObject.Properties['Level'] } | Select-Object -Last 1 }
        catch { $r = New-Result 'na' ('Vérification impossible : ' + $_.Exception.Message) }
        if (-not $r) { $r = New-Result 'na' 'Vérification sans résultat.' }
        Add-Out ('  {0} : {1} ({2} ms)' -f $c.Title, $r.Level, $sw.ElapsedMilliseconds)
        [pscustomobject]@{ Id = $c.Id; Cat = $c.Cat; Title = $c.Title; Level = $r.Level; Detail = $r.Detail; Fixes = @($r.Fixes); Data = $r.Data }
    }
    Set-Status 'Analyse terminée' 1
}

function Invoke-Fix([string]$Id, $Data) {
    $f = $Fixes[$Id]
    Set-Status $f.Title
    Add-Out ('Réparation : ' + $f.Title)
    $r = $null
    try { $r = @(& $f.Run $Data) | Where-Object { $_ -is [hashtable] -and $_.ContainsKey('Ok') } | Select-Object -Last 1 }
    catch { $r = Done $false $_.Exception.Message }
    if (-not $r) { $r = Done $true 'Terminé.' }
    Add-Out ('  => {0} : {1}' -f $(if ($r.Ok) { 'OK' } else { 'ÉCHEC' }), $r.Message)
    [pscustomobject]@{ Id = $Id; Title = $f.Title; Ok = [bool]$r.Ok; Message = [string]$r.Message; Reboot = [bool]($f.Reboot -and $r.Ok) }
}

# Score de santé sur 100 : chaque problème retire des points selon sa gravité.
function Get-HealthScore($Results) {
    $score = 100
    foreach ($r in @($Results)) {
        switch ($r.Level) { 'crit' { $score -= 18 } 'warn' { $score -= 8 } 'info' { $score -= 2 } }
    }
    return [int][Math]::Max(0, [Math]::Min(100, $score))
}

# ---------------------------------------------------------------------------------------------
#  Mises à jour : Windows Update (API officielle) et logiciels (winget)
# ---------------------------------------------------------------------------------------------
function Find-WindowsUpdates {
    Set-Status 'Windows Update : recherche des mises à jour (une à plusieurs minutes)...'
    $session = New-Object -ComObject Microsoft.Update.Session
    $session.ClientApplicationID = 'Dashboard PC'
    $res = $session.CreateUpdateSearcher().Search('IsInstalled=0 and IsHidden=0')
    foreach ($u in $res.Updates) {
        [pscustomobject]@{
            Id = [string]$u.Identity.UpdateID; Title = [string]$u.Title
            Kb = (@($u.KBArticleIDs) | ForEach-Object { 'KB' + $_ }) -join ', '
            Size = [double]$u.MaxDownloadSize; Driver = ([int]$u.Type -eq 2); Optional = [bool]$u.BrowseOnly
        }
    }
}

function Install-WindowsUpdates([string[]]$Ids) {
    $session = New-Object -ComObject Microsoft.Update.Session
    $session.ClientApplicationID = 'Dashboard PC'
    Set-Status 'Windows Update : préparation...'
    $res = $session.CreateUpdateSearcher().Search('IsInstalled=0 and IsHidden=0')
    $todo = @($res.Updates | Where-Object { $Ids -contains [string]$_.Identity.UpdateID })
    $i = 0
    foreach ($u in $todo) {
        $i++
        $title = [string]$u.Title
        $coll = New-Object -ComObject Microsoft.Update.UpdateColl
        if (-not $u.EulaAccepted) { $u.AcceptEula() }
        [void]$coll.Add($u)
        $code = 4; $reboot = $false
        try {
            Set-Status ('Téléchargement ({0}/{1}) : {2}' -f $i, $todo.Count, $title) (($i - 1) / $todo.Count)
            $dl = $session.CreateUpdateDownloader(); $dl.Updates = $coll; [void]$dl.Download()
            Set-Status ('Installation ({0}/{1}) : {2}' -f $i, $todo.Count, $title) (($i - 0.5) / $todo.Count)
            $inst = $session.CreateUpdateInstaller(); $inst.Updates = $coll
            $r = $inst.Install()
            $code = [int]$r.GetUpdateResult(0).ResultCode
            $reboot = [bool]$r.RebootRequired
        } catch { Add-Out ('  ' + $title + ' : ' + $_.Exception.Message) }
        Add-Out ('  {0} : {1}' -f $title, $(switch ($code) { 2 { 'installée' } 3 { 'installée avec des erreurs' } 5 { 'annulée' } default { 'échec' } }))
        [pscustomobject]@{ Id = [string]$u.Identity.UpdateID; Title = $title; Ok = ($code -eq 2 -or $code -eq 3); Reboot = $reboot }
    }
}

# Sécurité : le script tourne en administrateur. winget.exe n'est lancé que depuis
# « Program Files\WindowsApps » (protégé), jamais depuis le PATH ni %LOCALAPPDATA%\Microsoft\WindowsApps,
# que n'importe quel programme de l'utilisateur peut modifier sans droits administrateur.
function Get-WingetPath {
    $root = [IO.Path]::GetFullPath((Join-Path $env:ProgramFiles 'WindowsApps')).TrimEnd('\') + '\'
    $candidates = @()
    try {
        $candidates += @(Get-AppxPackage -Name 'Microsoft.DesktopAppInstaller' -ErrorAction Stop |
            Where-Object { $_.InstallLocation } | ForEach-Object { Join-Path $_.InstallLocation 'winget.exe' })
    } catch { }
    $candidates += @(Get-ChildItem -Path (Join-Path $root 'Microsoft.DesktopAppInstaller_*_x64__8wekyb3d8bbwe\winget.exe') -ErrorAction SilentlyContinue |
        ForEach-Object FullName)
    $ok = @($candidates | ForEach-Object { [IO.Path]::GetFullPath($_) } |
        Where-Object { $_.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $_ -PathType Leaf) } |
        Sort-Object -Descending -Unique)
    if ($ok.Count) { return $ok[0] }
    return $null
}

function Find-WingetUpdates([string]$Winget) {
    Set-Status 'winget : recherche des mises à jour des logiciels...'
    try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
    & $Winget upgrade --accept-source-agreements --disable-interactivity 2>&1 | ForEach-Object { [string]$_ }
}

function Install-WingetUpdates([string]$Winget, $Packages) {
    $i = 0; $all = @($Packages)
    foreach ($p in $all) {
        $i++
        Set-Status ('Mise à jour ({0}/{1}) : {2}' -f $i, $all.Count, $p.Name) (($i - 1) / $all.Count)
        $code = Invoke-Native $Winget @('upgrade', '--id', $p.Id, '--exact', '--silent', '--accept-package-agreements', '--accept-source-agreements', '--disable-interactivity')
        [pscustomobject]@{ Id = $p.Id; Name = $p.Name; Ok = ($code -eq 0); Code = $code }
    }
}

# Lit le tableau affiché par « winget upgrade » (Nom, Id, Version, Disponible, Source), quelle que soit la langue.
function ConvertFrom-WingetTable($Lines) {
    $lines = @(Split-OutputLines $Lines)
    $sep = -1
    for ($i = 1; $i -lt $lines.Count; $i++) { if ($lines[$i] -match '^\s*-{10,}\s*$') { $sep = $i; break } }
    if ($sep -lt 1) { return $null }
    $head = $lines[$sep - 1].TrimEnd()
    $starts = @(0) + @([regex]::Matches($head, '(?<=\s)\S') | ForEach-Object { $_.Index })
    if ($starts.Count -lt 4) { return $null }
    $res = New-Object System.Collections.Generic.List[object]
    for ($i = $sep + 1; $i -lt $lines.Count; $i++) {
        $l = $lines[$i]
        if ([string]::IsNullOrWhiteSpace($l) -or $l.Length -le $starts[2]) { break }
        $col = @()
        for ($k = 0; $k -lt $starts.Count; $k++) {
            $a = $starts[$k]
            if ($a -ge $l.Length) { $col += ''; continue }
            $len = if ($k + 1 -lt $starts.Count) { [Math]::Min($starts[$k + 1], $l.Length) - $a } else { $l.Length - $a }
            $col += $l.Substring($a, $len).Trim()
        }
        if (-not $col[1] -or -not $col[3]) { continue }
        $res.Add([pscustomobject]@{
            Name = $col[0]; Id = $col[1]; Version = $col[2]; Available = $col[3]
            Source = $(if ($col.Count -gt 4) { $col[4] } else { '' })
            Truncated = ($col[1] -match '…' -or $col[1].EndsWith('...'))
        })
    }
    return , $res.ToArray()
}
}   # fin de $DiagLibrary

# Chargement de la bibliothèque dans la fenêtre (sans $Sync : rien n'est envoyé aux tâches).
. $DiagLibrary

# ---------------------------------------------------------------------------------------------
#  Interface (WPF, intégrée à Windows)
# ---------------------------------------------------------------------------------------------
$XamlText = @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="Dashboard PC" Width="1240" Height="840" MinWidth="980" MinHeight="660"
        WindowStartupLocation="CenterScreen" Background="#0E1116" Foreground="#E6E9EF"
        FontFamily="Segoe UI" FontSize="13" UseLayoutRounding="True" TextOptions.TextFormattingMode="Display">
  <Window.Resources>
    <SolidColorBrush x:Key="Muted" Color="#97A1B3"/>
    <Style x:Key="Card" TargetType="Border">
      <Setter Property="Background" Value="#161A22"/>
      <Setter Property="BorderBrush" Value="#242B39"/>
      <Setter Property="BorderThickness" Value="1"/>
      <Setter Property="CornerRadius" Value="12"/>
      <Setter Property="Padding" Value="18"/>
      <Setter Property="Margin" Value="8"/>
    </Style>
    <Style x:Key="H2" TargetType="TextBlock">
      <Setter Property="FontSize" Value="15"/>
      <Setter Property="FontWeight" Value="SemiBold"/>
      <Setter Property="Margin" Value="0,0,0,10"/>
    </Style>
    <Style x:Key="Label" TargetType="TextBlock">
      <Setter Property="FontSize" Value="12"/>
      <Setter Property="Foreground" Value="#97A1B3"/>
    </Style>
    <Style x:Key="Para" TargetType="TextBlock">
      <Setter Property="TextWrapping" Value="Wrap"/>
      <Setter Property="Foreground" Value="#C3CAD6"/>
      <Setter Property="Margin" Value="0,0,0,8"/>
      <Setter Property="LineHeight" Value="20"/>
    </Style>
    <Style x:Key="GaugeVal" TargetType="TextBlock">
      <Setter Property="FontSize" Value="22"/>
      <Setter Property="FontWeight" Value="SemiBold"/>
      <Setter Property="HorizontalAlignment" Value="Center"/>
      <Setter Property="VerticalAlignment" Value="Center"/>
    </Style>
    <Style x:Key="GaugeLbl" TargetType="TextBlock">
      <Setter Property="FontSize" Value="12"/>
      <Setter Property="Foreground" Value="#97A1B3"/>
      <Setter Property="HorizontalAlignment" Value="Center"/>
      <Setter Property="TextAlignment" Value="Center"/>
      <Setter Property="TextWrapping" Value="Wrap"/>
      <Setter Property="Margin" Value="0,8,0,0"/>
    </Style>
    <Style x:Key="Track" TargetType="Ellipse">
      <Setter Property="Stroke" Value="#232A38"/>
    </Style>
    <Style TargetType="Button">
      <Setter Property="Foreground" Value="White"/>
      <Setter Property="Background" Value="#252C3B"/>
      <Setter Property="Padding" Value="14,8"/>
      <Setter Property="Margin" Value="0,0,8,8"/>
      <Setter Property="FontSize" Value="13"/>
      <Setter Property="Cursor" Value="Hand"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="Button">
            <Border x:Name="b" Background="{TemplateBinding Background}" CornerRadius="8" Padding="{TemplateBinding Padding}">
              <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="b" Property="Opacity" Value="0.85"/></Trigger>
              <Trigger Property="IsPressed" Value="True"><Setter TargetName="b" Property="Opacity" Value="0.7"/></Trigger>
              <Trigger Property="IsEnabled" Value="False"><Setter TargetName="b" Property="Opacity" Value="0.4"/></Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style x:Key="Accent" TargetType="Button" BasedOn="{StaticResource {x:Type Button}}">
      <Setter Property="Background" Value="#2F6FED"/>
      <Setter Property="FontWeight" Value="SemiBold"/>
      <Setter Property="Padding" Value="20,10"/>
    </Style>
    <Style x:Key="Danger" TargetType="Button" BasedOn="{StaticResource {x:Type Button}}">
      <Setter Property="Background" Value="#C2410C"/>
      <Setter Property="FontWeight" Value="SemiBold"/>
      <Setter Property="Padding" Value="20,10"/>
    </Style>
    <Style x:Key="Small" TargetType="Button" BasedOn="{StaticResource {x:Type Button}}">
      <Setter Property="Padding" Value="10,5"/>
      <Setter Property="FontSize" Value="12"/>
      <Setter Property="Margin" Value="0,6,6,0"/>
    </Style>
    <ControlTemplate x:Key="ThumbTpl" TargetType="Thumb">
      <Border x:Name="T" Background="#3A4356" CornerRadius="4" Margin="2"/>
      <ControlTemplate.Triggers>
        <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="T" Property="Background" Value="#566078"/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate>
    <Style TargetType="ScrollBar">
      <Setter Property="Width" Value="10"/>
      <Setter Property="MinWidth" Value="10"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="ScrollBar">
            <Track x:Name="PART_Track" IsDirectionReversed="True">
              <Track.Thumb><Thumb Template="{StaticResource ThumbTpl}"/></Track.Thumb>
            </Track>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
      <Style.Triggers>
        <Trigger Property="Orientation" Value="Horizontal">
          <Setter Property="Width" Value="Auto"/>
          <Setter Property="MinWidth" Value="0"/>
          <Setter Property="Height" Value="10"/>
          <Setter Property="MinHeight" Value="10"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="ScrollBar">
                <Track x:Name="PART_Track">
                  <Track.Thumb><Thumb Template="{StaticResource ThumbTpl}"/></Track.Thumb>
                </Track>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Trigger>
      </Style.Triggers>
    </Style>
    <Style TargetType="CheckBox">
      <Setter Property="Foreground" Value="#E6E9EF"/>
      <Setter Property="Cursor" Value="Hand"/>
      <Setter Property="VerticalContentAlignment" Value="Center"/>
    </Style>
    <Style TargetType="ProgressBar">
      <Setter Property="Height" Value="6"/>
      <Setter Property="Background" Value="#262D3B"/>
      <Setter Property="Foreground" Value="#2F6FED"/>
      <Setter Property="BorderThickness" Value="0"/>
      <Setter Property="Maximum" Value="100"/>
    </Style>
    <Style TargetType="TabItem">
      <Setter Property="Foreground" Value="#AEB6C6"/>
      <Setter Property="FontSize" Value="14"/>
      <Setter Property="Cursor" Value="Hand"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="TabItem">
            <Border x:Name="Bd" Padding="16,9" Margin="0,0,6,0" CornerRadius="8" Background="Transparent">
              <ContentPresenter ContentSource="Header" HorizontalAlignment="Center"/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Bd" Property="Background" Value="#1B2130"/></Trigger>
              <Trigger Property="IsSelected" Value="True">
                <Setter TargetName="Bd" Property="Background" Value="#22345A"/>
                <Setter Property="Foreground" Value="White"/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
  </Window.Resources>

  <Grid>
    <Grid.RowDefinitions>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="*"/>
      <RowDefinition Height="Auto"/>
    </Grid.RowDefinitions>

    <!-- En-tête -->
    <Border Grid.Row="0" Padding="24,16,24,6">
      <DockPanel>
        <StackPanel DockPanel.Dock="Right" Orientation="Horizontal" VerticalAlignment="Center">
          <Border x:Name="HeadBadge" VerticalAlignment="Center" Background="#1B2130" CornerRadius="10" Padding="12,5" Margin="0,0,10,0">
            <TextBlock x:Name="TxtHeadScore" Foreground="#97A1B3" FontSize="12" Text="Santé : analyse en attente"/>
          </Border>
          <Border VerticalAlignment="Center" Background="#14301F" CornerRadius="10" Padding="12,5">
            <TextBlock x:Name="TxtVersion" Foreground="#5BD48A" FontSize="12"/>
          </Border>
        </StackPanel>
        <StackPanel Orientation="Horizontal">
          <Grid Width="34" Height="34" Margin="0,0,12,0" VerticalAlignment="Center">
            <Ellipse Fill="#2F6FED"/>
            <Path Data="M7,22 L12,15 L16,19 L22,10 L27,14" Stroke="White" StrokeThickness="2.4" StrokeLineJoin="Round" StrokeStartLineCap="Round" StrokeEndLineCap="Round"/>
          </Grid>
          <StackPanel>
            <TextBlock Text="Dashboard PC" FontSize="22" FontWeight="Bold"/>
            <TextBlock x:Name="TxtSubtitle" Style="{StaticResource Label}" Text="Surveillance, diagnostic et réparation de Windows"/>
          </StackPanel>
        </StackPanel>
      </DockPanel>
    </Border>

    <TabControl x:Name="Tabs" Grid.Row="1" Background="Transparent" BorderThickness="0" Padding="0" Margin="16,6,16,0">

      <!-- ===================== TABLEAU DE BORD ===================== -->
      <TabItem Header="Tableau de bord">
        <ScrollViewer VerticalScrollBarVisibility="Auto">
          <Grid Margin="0,6,0,8">
            <Grid.ColumnDefinitions>
              <ColumnDefinition Width="*"/><ColumnDefinition Width="*"/><ColumnDefinition Width="*"/><ColumnDefinition Width="*"/>
            </Grid.ColumnDefinitions>
            <Grid.RowDefinitions>
              <RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/>
            </Grid.RowDefinitions>

            <!-- Score de santé -->
            <Border Grid.Row="0" Grid.Column="0" Grid.ColumnSpan="2" Style="{StaticResource Card}">
              <Grid>
                <Grid.ColumnDefinitions><ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                <Grid Width="168" Height="168" VerticalAlignment="Center">
                  <Ellipse Style="{StaticResource Track}" StrokeThickness="16"/>
                  <Path x:Name="ArcScore" StrokeThickness="16" StrokeStartLineCap="Round" StrokeEndLineCap="Round" Stroke="#3A4356"/>
                  <StackPanel VerticalAlignment="Center" HorizontalAlignment="Center">
                    <TextBlock x:Name="TxtScore" Text="--" FontSize="46" FontWeight="Bold" HorizontalAlignment="Center"/>
                    <TextBlock Text="sur 100" Style="{StaticResource Label}" HorizontalAlignment="Center"/>
                  </StackPanel>
                </Grid>
                <StackPanel Grid.Column="1" Margin="22,0,0,0" VerticalAlignment="Center">
                  <TextBlock Text="Santé du PC" Style="{StaticResource Label}"/>
                  <TextBlock x:Name="TxtScoreLabel" Text="Analyse en attente" FontSize="20" FontWeight="SemiBold" Margin="0,2,0,6"/>
                  <TextBlock x:Name="TxtScoreDetail" Style="{StaticResource Para}" Text="L'analyse vérifie Windows, les disques, la sécurité, le réseau et le matériel sans rien modifier."/>
                  <WrapPanel Margin="0,0,0,10">
                    <Border Background="#3A1618" CornerRadius="8" Padding="10,4" Margin="0,0,6,6"><TextBlock x:Name="TxtNCrit" Foreground="#F87171" Text="0 critique"/></Border>
                    <Border Background="#33290F" CornerRadius="8" Padding="10,4" Margin="0,0,6,6"><TextBlock x:Name="TxtNWarn" Foreground="#FBBF24" Text="0 à surveiller"/></Border>
                    <Border Background="#172440" CornerRadius="8" Padding="10,4" Margin="0,0,6,6"><TextBlock x:Name="TxtNInfo" Foreground="#7FB0FF" Text="0 conseil"/></Border>
                    <Border Background="#14301F" CornerRadius="8" Padding="10,4" Margin="0,0,6,6"><TextBlock x:Name="TxtNOk" Foreground="#5BD48A" Text="0 OK"/></Border>
                  </WrapPanel>
                  <WrapPanel>
                    <Button x:Name="BtnDashScan" Style="{StaticResource Accent}" Content="Analyser maintenant"/>
                    <Button x:Name="BtnDashFix" Style="{StaticResource Danger}" Content="Réparer les problèmes..." IsEnabled="False"/>
                  </WrapPanel>
                  <TextBlock x:Name="TxtLastScan" Style="{StaticResource Label}" Text="Aucune analyse pour le moment."/>
                </StackPanel>
              </Grid>
            </Border>

            <!-- Jauges -->
            <Border Grid.Row="0" Grid.Column="2" Grid.ColumnSpan="2" Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Utilisation en direct" Style="{StaticResource H2}"/>
                <UniformGrid Columns="4">
                  <StackPanel>
                    <Grid Width="96" Height="96">
                      <Ellipse Style="{StaticResource Track}" StrokeThickness="10"/>
                      <Path x:Name="ArcCpu" StrokeThickness="10" StrokeStartLineCap="Round" StrokeEndLineCap="Round" Stroke="#3B82F6"/>
                      <TextBlock x:Name="TxtCpu" Style="{StaticResource GaugeVal}" Text="--"/>
                    </Grid>
                    <TextBlock x:Name="LblCpu" Style="{StaticResource GaugeLbl}" Text="Processeur"/>
                  </StackPanel>
                  <StackPanel>
                    <Grid Width="96" Height="96">
                      <Ellipse Style="{StaticResource Track}" StrokeThickness="10"/>
                      <Path x:Name="ArcRam" StrokeThickness="10" StrokeStartLineCap="Round" StrokeEndLineCap="Round" Stroke="#A78BFA"/>
                      <TextBlock x:Name="TxtRam" Style="{StaticResource GaugeVal}" Text="--"/>
                    </Grid>
                    <TextBlock x:Name="LblRam" Style="{StaticResource GaugeLbl}" Text="Mémoire"/>
                  </StackPanel>
                  <StackPanel>
                    <Grid Width="96" Height="96">
                      <Ellipse Style="{StaticResource Track}" StrokeThickness="10"/>
                      <Path x:Name="ArcGpu" StrokeThickness="10" StrokeStartLineCap="Round" StrokeEndLineCap="Round" Stroke="#34D399"/>
                      <TextBlock x:Name="TxtGpu" Style="{StaticResource GaugeVal}" Text="--"/>
                    </Grid>
                    <TextBlock x:Name="LblGpu" Style="{StaticResource GaugeLbl}" Text="Carte graphique"/>
                  </StackPanel>
                  <StackPanel>
                    <Grid Width="96" Height="96">
                      <Ellipse Style="{StaticResource Track}" StrokeThickness="10"/>
                      <Path x:Name="ArcDisk" StrokeThickness="10" StrokeStartLineCap="Round" StrokeEndLineCap="Round" Stroke="#F59E0B"/>
                      <TextBlock x:Name="TxtDisk" Style="{StaticResource GaugeVal}" Text="--"/>
                    </Grid>
                    <TextBlock x:Name="LblDisk" Style="{StaticResource GaugeLbl}" Text="Disque Windows"/>
                  </StackPanel>
                </UniformGrid>
                <TextBlock x:Name="TxtTemps" Style="{StaticResource Label}" Margin="0,14,0,0" TextWrapping="Wrap" Text=""/>
              </StackPanel>
            </Border>

            <!-- Graphique d'activité -->
            <Border Grid.Row="1" Grid.Column="0" Grid.ColumnSpan="3" Style="{StaticResource Card}">
              <StackPanel>
                <DockPanel Margin="0,0,0,10">
                  <StackPanel DockPanel.Dock="Right" Orientation="Horizontal" VerticalAlignment="Center">
                    <Rectangle Width="14" Height="3" Fill="#3B82F6" Margin="0,0,6,0"/><TextBlock Text="Processeur" Style="{StaticResource Label}" Margin="0,0,14,0"/>
                    <Rectangle Width="14" Height="3" Fill="#A78BFA" Margin="0,0,6,0"/><TextBlock Text="Mémoire" Style="{StaticResource Label}" Margin="0,0,14,0"/>
                    <Rectangle Width="14" Height="3" Fill="#34D399" Margin="0,0,6,0"/><TextBlock Text="Carte graphique" Style="{StaticResource Label}"/>
                  </StackPanel>
                  <TextBlock Text="Activité des 2 dernières minutes" Style="{StaticResource H2}" Margin="0"/>
                </DockPanel>
                <Grid Height="190">
                  <Grid.ColumnDefinitions><ColumnDefinition Width="36"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                  <Grid Grid.Column="0">
                    <TextBlock Text="100 %" Style="{StaticResource Label}" FontSize="10" VerticalAlignment="Top" Margin="0,-6,0,0"/>
                    <TextBlock Text="50 %" Style="{StaticResource Label}" FontSize="10" VerticalAlignment="Center"/>
                    <TextBlock Text="0 %" Style="{StaticResource Label}" FontSize="10" VerticalAlignment="Bottom" Margin="0,0,0,-6"/>
                  </Grid>
                  <Grid Grid.Column="1">
                    <Grid.RowDefinitions><RowDefinition/><RowDefinition/><RowDefinition/><RowDefinition/></Grid.RowDefinitions>
                    <Border Grid.Row="0" BorderBrush="#232A38" BorderThickness="0,1,0,0"/>
                    <Border Grid.Row="1" BorderBrush="#232A38" BorderThickness="0,1,0,0"/>
                    <Border Grid.Row="2" BorderBrush="#232A38" BorderThickness="0,1,0,0"/>
                    <Border Grid.Row="3" BorderBrush="#232A38" BorderThickness="0,1,0,1"/>
                    <Canvas x:Name="CvLive" Grid.RowSpan="4" ClipToBounds="True">
                      <Polygon x:Name="PgCpu" Fill="#263B82F6"/>
                      <Polyline x:Name="PlRam" Stroke="#A78BFA" StrokeThickness="2" StrokeLineJoin="Round"/>
                      <Polyline x:Name="PlGpu" Stroke="#34D399" StrokeThickness="2" StrokeLineJoin="Round"/>
                      <Polyline x:Name="PlCpu" Stroke="#3B82F6" StrokeThickness="2.4" StrokeLineJoin="Round"/>
                    </Canvas>
                  </Grid>
                </Grid>
              </StackPanel>
            </Border>

            <!-- Réseau -->
            <Border Grid.Row="1" Grid.Column="3" Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Réseau" Style="{StaticResource H2}"/>
                <UniformGrid Columns="2" Margin="0,0,0,8">
                  <StackPanel>
                    <TextBlock Text="↓ Réception" Style="{StaticResource Label}" Foreground="#38BDF8"/>
                    <TextBlock x:Name="TxtNetDown" Text="--" FontSize="18" FontWeight="SemiBold"/>
                  </StackPanel>
                  <StackPanel>
                    <TextBlock Text="↑ Envoi" Style="{StaticResource Label}" Foreground="#F472B6"/>
                    <TextBlock x:Name="TxtNetUp" Text="--" FontSize="18" FontWeight="SemiBold"/>
                  </StackPanel>
                </UniformGrid>
                <Border Height="118" BorderBrush="#232A38" BorderThickness="0,0,0,1">
                  <Canvas x:Name="CvNet" ClipToBounds="True">
                    <Polygon x:Name="PgDown" Fill="#2638BDF8"/>
                    <Polyline x:Name="PlDown" Stroke="#38BDF8" StrokeThickness="2" StrokeLineJoin="Round"/>
                    <Polyline x:Name="PlUp" Stroke="#F472B6" StrokeThickness="2" StrokeLineJoin="Round"/>
                  </Canvas>
                </Border>
                <TextBlock x:Name="TxtNetScale" Style="{StaticResource Label}" FontSize="10" Margin="0,4,0,0"/>
              </StackPanel>
            </Border>

            <!-- Disques -->
            <Border Grid.Row="2" Grid.Column="0" Grid.ColumnSpan="2" Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Disques" Style="{StaticResource H2}"/>
                <StackPanel x:Name="DiskPanel"/>
              </StackPanel>
            </Border>

            <!-- Problèmes par catégorie -->
            <Border Grid.Row="2" Grid.Column="2" Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Résultats par catégorie" Style="{StaticResource H2}"/>
                <StackPanel x:Name="CatPanel">
                  <TextBlock Style="{StaticResource Label}" Text="Lancez une analyse pour voir les résultats."/>
                </StackPanel>
              </StackPanel>
            </Border>

            <!-- Mises à jour -->
            <Border Grid.Row="2" Grid.Column="3" Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Mises à jour" Style="{StaticResource H2}"/>
                <DockPanel Margin="0,0,0,8">
                  <TextBlock x:Name="TxtUpdSoftN" DockPanel.Dock="Right" Text="?" FontSize="20" FontWeight="SemiBold"/>
                  <TextBlock Text="Logiciels (winget)" Foreground="#C3CAD6" VerticalAlignment="Center"/>
                </DockPanel>
                <DockPanel Margin="0,0,0,8">
                  <TextBlock x:Name="TxtUpdWinN" DockPanel.Dock="Right" Text="?" FontSize="20" FontWeight="SemiBold"/>
                  <TextBlock Text="Windows Update" Foreground="#C3CAD6" VerticalAlignment="Center"/>
                </DockPanel>
                <TextBlock x:Name="TxtUpdState" Style="{StaticResource Label}" TextWrapping="Wrap" Margin="0,0,0,8" Text="Pas encore recherché."/>
                <Button x:Name="BtnDashUpdates" Content="Voir et installer" HorizontalAlignment="Left"/>
              </StackPanel>
            </Border>

            <!-- Historique -->
            <Border Grid.Row="3" Grid.Column="0" Grid.ColumnSpan="2" Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Évolution du score de santé" Style="{StaticResource H2}"/>
                <Border Height="130" BorderBrush="#232A38" BorderThickness="0,0,0,1">
                  <Grid x:Name="HistPanel"/>
                </Border>
                <DockPanel Margin="0,4,0,0">
                  <TextBlock x:Name="TxtHistLast" DockPanel.Dock="Right" Style="{StaticResource Label}" FontSize="10"/>
                  <TextBlock x:Name="TxtHistFirst" Style="{StaticResource Label}" FontSize="10" Text="Aucune analyse enregistrée."/>
                </DockPanel>
              </StackPanel>
            </Border>

            <!-- Système -->
            <Border Grid.Row="3" Grid.Column="2" Grid.ColumnSpan="2" Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Ce PC" Style="{StaticResource H2}"/>
                <Grid x:Name="InfoGrid">
                  <Grid.ColumnDefinitions><ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                </Grid>
              </StackPanel>
            </Border>
          </Grid>
        </ScrollViewer>
      </TabItem>

      <!-- ===================== DIAGNOSTIC ===================== -->
      <TabItem Header="Diagnostic et réparation">
        <Grid>
          <Grid.RowDefinitions><RowDefinition Height="Auto"/><RowDefinition Height="*"/></Grid.RowDefinitions>
          <Border Grid.Row="0" Style="{StaticResource Card}">
            <StackPanel>
              <TextBlock Style="{StaticResource Para}" Text="L'analyse vérifie une vingtaine de points de Windows sans rien modifier. Pour chaque problème, cochez la réparation proposée : une fenêtre récapitule les actions exactes et attend votre accord. La réparation recommandée est déjà indiquée."/>
              <WrapPanel>
                <Button x:Name="BtnScan" Style="{StaticResource Accent}" Content="Lancer l'analyse"/>
                <Button x:Name="BtnFixSel" Style="{StaticResource Danger}" Content="Réparer la sélection (0)"/>
                <Button x:Name="BtnRecommend" Content="Cocher les réparations recommandées"/>
                <Button x:Name="BtnNone" Content="Tout décocher"/>
              </WrapPanel>
              <WrapPanel Margin="0,4,0,0">
                <CheckBox x:Name="ChkRestore" Content="Créer un point de restauration avant de réparer" Margin="0,0,22,6"/>
                <CheckBox x:Name="ChkAutoScan" Content="Analyse automatique au démarrage puis toutes les heures" Margin="0,0,22,6"/>
                <CheckBox x:Name="ChkAutoPrompt" Content="Proposer la réparation dès qu'un problème est trouvé" Margin="0,0,22,6"/>
              </WrapPanel>
              <ProgressBar x:Name="PbScan" Margin="0,8,0,0" Value="0"/>
              <TextBlock x:Name="TxtScanStatus" Style="{StaticResource Label}" Margin="0,6,0,0" Text="Prêt."/>
            </StackPanel>
          </Border>
          <ScrollViewer Grid.Row="1" VerticalScrollBarVisibility="Auto">
            <StackPanel Margin="8,0,8,8">
              <StackPanel x:Name="DiagPanel"/>
              <TextBlock Text="Boîte à outils de réparation" Style="{StaticResource H2}" Margin="4,16,0,4"/>
              <TextBlock Style="{StaticResource Label}" Margin="4,0,0,8" TextWrapping="Wrap" Text="Outils officiels de Windows disponibles à tout moment, même si l'analyse ne trouve rien. Chacun demande confirmation."/>
              <WrapPanel x:Name="ToolsPanel"/>
            </StackPanel>
          </ScrollViewer>
        </Grid>
      </TabItem>

      <!-- ===================== MISES À JOUR ===================== -->
      <TabItem Header="Mises à jour">
        <ScrollViewer VerticalScrollBarVisibility="Auto">
          <StackPanel Margin="0,0,0,8">
            <Border Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Logiciels (winget, l'outil officiel de Microsoft)" Style="{StaticResource H2}"/>
                <TextBlock Style="{StaticResource Para}" Text="Navigateurs, lecteurs, lanceurs de jeux, outils... Les fichiers viennent des sources officielles des éditeurs. Fermez un logiciel avant de le mettre à jour."/>
                <WrapPanel>
                  <Button x:Name="BtnWgScan" Style="{StaticResource Accent}" Content="Rechercher"/>
                  <Button x:Name="BtnWgUpdate" Style="{StaticResource Danger}" Content="Mettre à jour la sélection (0)"/>
                  <Button x:Name="BtnWgAll" Content="Tout cocher"/>
                  <Button x:Name="BtnWgNone" Content="Tout décocher"/>
                </WrapPanel>
                <TextBlock x:Name="TxtWgMsg" Style="{StaticResource Label}" TextWrapping="Wrap" Margin="0,4,0,8"/>
                <StackPanel x:Name="WgPanel"/>
              </StackPanel>
            </Border>
            <Border Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Windows Update (Windows, sécurité, pilotes)" Style="{StaticResource H2}"/>
                <TextBlock Style="{StaticResource Para}" Text="Mêmes mises à jour que dans Paramètres > Windows Update, y compris les pilotes publiés par les fabricants. Les mises à jour « facultatives » ne sont utiles qu'en cas de problème."/>
                <WrapPanel>
                  <Button x:Name="BtnWuScan" Style="{StaticResource Accent}" Content="Rechercher"/>
                  <Button x:Name="BtnWuInstall" Style="{StaticResource Danger}" Content="Installer la sélection (0)"/>
                  <Button x:Name="BtnWuAll" Content="Cocher les importantes"/>
                  <Button x:Name="BtnWuNone" Content="Tout décocher"/>
                  <Button x:Name="BtnWuSettings" Content="Ouvrir Windows Update"/>
                </WrapPanel>
                <TextBlock x:Name="TxtWuMsg" Style="{StaticResource Label}" TextWrapping="Wrap" Margin="0,4,0,8"/>
                <StackPanel x:Name="WuPanel"/>
              </StackPanel>
            </Border>
            <Border Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Applications du Microsoft Store et antivirus" Style="{StaticResource H2}"/>
                <WrapPanel>
                  <Button x:Name="BtnStoreUpd" Content="Ouvrir les mises à jour du Microsoft Store"/>
                  <Button x:Name="BtnDefSig" Content="Mettre à jour les définitions de Microsoft Defender"/>
                </WrapPanel>
                <CheckBox x:Name="ChkAutoUpd" Content="Rechercher les mises à jour automatiquement au démarrage (rien n'est installé sans votre accord)" Margin="0,6,0,0"/>
              </StackPanel>
            </Border>
          </StackPanel>
        </ScrollViewer>
      </TabItem>

      <!-- ===================== JOURNAL ===================== -->
      <TabItem Header="Journal">
        <Grid>
          <Grid.RowDefinitions><RowDefinition Height="Auto"/><RowDefinition Height="*"/></Grid.RowDefinitions>
          <WrapPanel Margin="8,8,8,0">
            <Button x:Name="BtnReport" Style="{StaticResource Accent}" Content="Créer un rapport (page web)"/>
            <Button x:Name="BtnOpenData" Content="Ouvrir le dossier des journaux"/>
            <Button x:Name="BtnCbs" Content="Ouvrir le journal de réparation Windows (CBS)"/>
          </WrapPanel>
          <TextBox x:Name="TxtLog" Grid.Row="1" Margin="8" IsReadOnly="True" TextWrapping="Wrap" VerticalScrollBarVisibility="Auto"
                   Background="#0A0C10" Foreground="#8FA0B8" BorderBrush="#242B39" FontFamily="Consolas" FontSize="11.5" Padding="8"/>
        </Grid>
      </TabItem>

      <!-- ===================== À PROPOS ===================== -->
      <TabItem Header="À propos">
        <ScrollViewer VerticalScrollBarVisibility="Auto">
          <StackPanel>
            <Border Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Ce que fait le Dashboard PC" Style="{StaticResource H2}"/>
                <TextBlock Style="{StaticResource Para}" Text="Il surveille le processeur, la mémoire, la carte graphique, les disques et le réseau en direct, analyse une vingtaine de points de Windows (intégrité des fichiers, espace disque, santé des disques, services, pare-feu, antivirus, réseau, heure, pilotes, écrans bleus, mises à jour...) et calcule un score de santé."/>
                <TextBlock Style="{StaticResource Para}" Text="Pour chaque problème, il propose une réparation avec les outils officiels de Windows : DISM, SFC, chkdsk, netsh, ipconfig, w32tm, pnputil, Microsoft Defender, Windows Update et winget."/>
              </StackPanel>
            </Border>
            <Border Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Rien sans votre accord" Style="{StaticResource H2}"/>
                <TextBlock Style="{StaticResource Para}" Text="- L'analyse est en lecture seule : elle ne modifie rien, même lorsqu'elle est automatique."/>
                <TextBlock Style="{StaticResource Para}" Text="- Chaque réparation affiche d'abord la liste exacte des actions et attend votre « Oui » (« Non » est le choix par défaut)."/>
                <TextBlock Style="{StaticResource Para}" Text="- Un point de restauration Windows est créé avant les réparations (option cochée par défaut)."/>
                <TextBlock Style="{StaticResource Para}" Text="- Tout est noté dans le journal (onglet Journal et fichier journal.log)."/>
              </StackPanel>
            </Border>
            <Border Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Ce qu'il ne fera jamais" Style="{StaticResource H2}"/>
                <TextBlock Style="{StaticResource Para}" Text="- Aucun « nettoyeur de registre », aucune désactivation de Windows Update, de Defender ou du pare-feu, aucune astuce sans effet prouvé."/>
                <TextBlock Style="{StaticResource Para}" Text="- Aucun pilote, BIOS ou firmware modifié directement : les pilotes viennent uniquement de Windows Update."/>
                <TextBlock Style="{StaticResource Para}" Text="- Aucun contournement d'activation ou de licence. Aucune donnée personnelle envoyée sur Internet, aucune publicité, aucun compte."/>
                <TextBlock Style="{StaticResource Para}" Text="Seules connexions : le test Internet officiel de Microsoft (msftconnecttest.com), Windows Update, winget et Microsoft Defender."/>
              </StackPanel>
            </Border>
            <Border Style="{StaticResource Card}">
              <StackPanel>
                <TextBlock Text="Mentions légales" Style="{StaticResource H2}"/>
                <TextBlock Style="{StaticResource Para}" Text="Application indépendante, gratuite et open source (licence MIT), fournie sans garantie. Elle n'est ni affiliée, ni approuvée par Microsoft. Windows, Microsoft Defender et Microsoft Store sont des marques de Microsoft Corporation."/>
                <TextBlock x:Name="TxtDataPath" Style="{StaticResource Para}"/>
              </StackPanel>
            </Border>
          </StackPanel>
        </ScrollViewer>
      </TabItem>
    </TabControl>

    <!-- Barre d'état -->
    <Border Grid.Row="2" Padding="24,8,24,12" Background="#0B0E13" BorderBrush="#1B2130" BorderThickness="0,1,0,0">
      <DockPanel>
        <TextBlock x:Name="TxtClock" DockPanel.Dock="Right" Style="{StaticResource Label}" VerticalAlignment="Center"/>
        <ProgressBar x:Name="PbTask" DockPanel.Dock="Right" Width="160" Margin="0,0,16,0" VerticalAlignment="Center" Visibility="Collapsed"/>
        <TextBlock x:Name="TxtTask" Style="{StaticResource Label}" VerticalAlignment="Center" TextTrimming="CharacterEllipsis" Text="Prêt."/>
      </DockPanel>
    </Border>

    <!-- Écran d'attente (réparations et installations) -->
    <Grid x:Name="Overlay" Grid.RowSpan="3" Background="#E00E1116" Visibility="Collapsed">
      <Border Style="{StaticResource Card}" HorizontalAlignment="Center" VerticalAlignment="Center" Padding="32,26" Width="520">
        <StackPanel>
          <TextBlock x:Name="TxtBusyTitle" FontSize="16" FontWeight="SemiBold" TextAlignment="Center" TextWrapping="Wrap"/>
          <ProgressBar x:Name="PbBusy" IsIndeterminate="True" Margin="0,16,0,0"/>
          <TextBlock x:Name="TxtBusy" Margin="0,14,0,0" TextAlignment="Center" TextWrapping="Wrap" Foreground="#C3CAD6"/>
          <TextBlock x:Name="TxtBusy2" Margin="0,8,0,0" TextAlignment="Center" TextWrapping="Wrap" Foreground="#6B7590" FontFamily="Consolas" FontSize="11"/>
          <TextBlock x:Name="TxtBusyTime" Margin="0,10,0,0" TextAlignment="Center" Foreground="#97A1B3" FontSize="12"/>
        </StackPanel>
      </Border>
    </Grid>
  </Grid>
</Window>
'@

# En mode test, on s'arrête ici : bibliothèque, vérifications, réparations et interface sont chargées.
if ($TestMode) { return }

if ($Build -lt 10240) {
    Add-Type -AssemblyName PresentationFramework
    [void][System.Windows.MessageBox]::Show('Cette application nécessite Windows 10 ou Windows 11.', $AppName, 'OK', 'Error')
    exit
}

Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

try {
    [xml]$XamlXml = $XamlText
    $Window = [Windows.Markup.XamlReader]::Load((New-Object System.Xml.XmlNodeReader $XamlXml))
    foreach ($node in $XamlXml.SelectNodes('//*')) {
        $n = $node.GetAttribute('Name', 'http://schemas.microsoft.com/winfx/2006/xaml')
        if ($n) { Set-Variable -Name $n -Value $Window.FindName($n) -Scope Script }
    }

    $BrushConv = New-Object System.Windows.Media.BrushConverter
    function Br([string]$Hex) { return $BrushConv.ConvertFromString($Hex) }
    function Th([double]$l, [double]$t, [double]$r, [double]$b) { return [System.Windows.Thickness]::new($l, $t, $r, $b) }
    $Inv = [Globalization.CultureInfo]::InvariantCulture

    $LevelInfo = @{
        crit = @{ Label = 'Critique';       Fg = '#F87171'; Bg = '#3A1618'; Icon = '!' }
        warn = @{ Label = 'À surveiller';   Fg = '#FBBF24'; Bg = '#33290F'; Icon = '!' }
        info = @{ Label = 'Conseil';        Fg = '#7FB0FF'; Bg = '#172440'; Icon = 'i' }
        ok   = @{ Label = 'OK';             Fg = '#5BD48A'; Bg = '#14301F'; Icon = '✓' }
        na   = @{ Label = 'Non vérifiable'; Fg = '#97A1B3'; Bg = '#1B2130'; Icon = '–' }
    }
    $LevelOrder = @{ crit = 0; warn = 1; info = 2; na = 3; ok = 4 }

    function New-Text([string]$Text, [string]$Color = '#E6E9EF', [double]$Size = 13, [switch]$Bold, $Margin = $null) {
        $tb = New-Object System.Windows.Controls.TextBlock
        $tb.Text = $Text; $tb.Foreground = (Br $Color); $tb.FontSize = $Size
        $tb.TextWrapping = [System.Windows.TextWrapping]::Wrap
        if ($Bold) { $tb.FontWeight = [System.Windows.FontWeights]::SemiBold }
        if ($Margin) { $tb.Margin = $Margin }
        return $tb
    }
    function New-Badge([string]$Text, [string]$Fg, [string]$Bg) {
        $b = New-Object System.Windows.Controls.Border
        $b.Background = (Br $Bg); $b.CornerRadius = [System.Windows.CornerRadius]::new(6)
        $b.Padding = (Th 8 2 8 2); $b.Margin = (Th 0 0 6 0); $b.VerticalAlignment = 'Center'
        $b.Child = (New-Text $Text $Fg 11.5)
        return $b
    }
    function New-Card {
        $b = New-Object System.Windows.Controls.Border
        $b.Background = (Br '#161A22'); $b.BorderBrush = (Br '#242B39'); $b.BorderThickness = (Th 1 1 1 1)
        $b.CornerRadius = [System.Windows.CornerRadius]::new(10); $b.Padding = (Th 14 12 14 12); $b.Margin = (Th 0 0 0 8)
        return $b
    }
    # Barre horizontale (graphique) : deux colonnes proportionnelles, sans calcul de taille.
    function New-Bar([double]$Value, [double]$Max, [string]$Color, [double]$Height = 10) {
        $g = New-Object System.Windows.Controls.Grid
        $g.Height = $Height
        $v = [Math]::Max(0, [Math]::Min($Max, $Value))
        $c1 = New-Object System.Windows.Controls.ColumnDefinition; $c1.Width = [System.Windows.GridLength]::new([Math]::Max(0.0001, $v), 'Star')
        $c2 = New-Object System.Windows.Controls.ColumnDefinition; $c2.Width = [System.Windows.GridLength]::new([Math]::Max(0.0001, $Max - $v), 'Star')
        $g.ColumnDefinitions.Add($c1); $g.ColumnDefinitions.Add($c2)
        $bg = New-Object System.Windows.Controls.Border
        $bg.Background = (Br '#232A38'); $bg.CornerRadius = [System.Windows.CornerRadius]::new($Height / 2)
        [System.Windows.Controls.Grid]::SetColumnSpan($bg, 2); [void]$g.Children.Add($bg)
        if ($v -gt 0) {
            $fg = New-Object System.Windows.Controls.Border
            $fg.Background = (Br $Color); $fg.CornerRadius = [System.Windows.CornerRadius]::new($Height / 2)
            [void]$g.Children.Add($fg)
        }
        return $g
    }

    function Show-Info([string]$Text, [string]$Icon = 'Information') {
        [void][System.Windows.MessageBox]::Show($Window, $Text, $AppName, [System.Windows.MessageBoxButton]::OK, [System.Windows.MessageBoxImage]$Icon)
    }
    function Confirm-Action([string]$Text, [string]$Icon = 'Question') {
        $r = [System.Windows.MessageBox]::Show($Window, $Text, $AppName, [System.Windows.MessageBoxButton]::YesNo,
            [System.Windows.MessageBoxImage]$Icon, [System.Windows.MessageBoxResult]::No)
        return ($r -eq [System.Windows.MessageBoxResult]::Yes)
    }
    function Format-Bullets([object[]]$Names, [int]$Max = 20) {
        $lines = @($Names | ForEach-Object { '   - ' + $_ })
        if ($lines.Count -gt $Max) { $lines = @($lines[0..($Max - 2)]) + ('   ... et {0} autre(s)' -f ($lines.Count - $Max + 1)) }
        return ($lines -join "`n")
    }
    function Open-Target([string]$Target) {
        try { Start-Process $Target -ErrorAction Stop; Write-Log ('Ouverture : ' + $Target) }
        catch { Write-Log ('Impossible d''ouvrir : ' + $Target) }
    }
    function Request-Restart([string]$Text) {
        if (Confirm-Action ($Text + "`n`nRedémarrer l'ordinateur maintenant ?`n(Enregistrez d'abord votre travail en cours.)")) {
            Write-Log 'Redémarrage demandé.'
            try { Restart-Computer -ErrorAction Stop } catch { Show-Info ('Redémarrage impossible : ' + $_.Exception.Message) 'Warning' }
        }
    }

    # ------------------------- Graphiques -------------------------
    # Anneau de progression : arc de cercle calculé (0 à 100 %), départ en haut, sens horaire.
    function Set-Ring($Path, [double]$Value, [double]$Size, [double]$Thick, [string]$Color = $null) {
        $v = [Math]::Max(0, [Math]::Min(100, $Value)) / 100
        $r = ($Size - $Thick) / 2; $c = $Size / 2
        if ($Color) { $Path.Stroke = (Br $Color) }
        if ($v -le 0.002) { $Path.Data = $null; return }
        if ($v -ge 0.999) { $Path.Data = [System.Windows.Media.EllipseGeometry]::new([System.Windows.Point]::new($c, $c), $r, $r); return }
        $a = 2 * [Math]::PI * $v - [Math]::PI / 2
        $x = $c + $r * [Math]::Cos($a); $y = $c + $r * [Math]::Sin($a)
        $large = if ($v -gt 0.5) { 1 } else { 0 }
        $d = [string]::Format($Inv, 'M {0:0.###},{1:0.###} A {2:0.###},{2:0.###} 0 {3} 1 {4:0.###},{5:0.###}', $c, ($c - $r), $r, $large, $x, $y)
        $Path.Data = [System.Windows.Media.Geometry]::Parse($d)
    }
    function Get-UsageColor([double]$v, [string]$Normal) {
        if ($v -ge 90) { return '#F87171' }
        if ($v -ge 75) { return '#FBBF24' }
        return $Normal
    }
    function Get-ScoreColor([int]$s) {
        if ($s -ge 85) { return '#5BD48A' }
        if ($s -ge 60) { return '#FBBF24' }
        return '#F87171'
    }
    # Courbe : valeurs -> points du Canvas (la plus récente à droite).
    function Set-Line($Polyline, $Values, [double]$Max, [double]$W, [double]$H, [int]$Slots, $Polygon = $null) {
        $pc = New-Object System.Windows.Media.PointCollection
        $vals = @($Values)
        $n = $vals.Count
        if ($n -lt 1 -or $W -le 0) { $Polyline.Points = $pc; if ($Polygon) { $Polygon.Points = New-Object System.Windows.Media.PointCollection }; return }
        $step = $W / [Math]::Max(1, $Slots - 1)
        $x0 = $W - ($n - 1) * $step
        for ($i = 0; $i -lt $n; $i++) {
            $v = [Math]::Max(0, [Math]::Min($Max, [double]$vals[$i]))
            $pc.Add([System.Windows.Point]::new($x0 + $i * $step, $H - 1 - ($H - 2) * $v / $Max))
        }
        $Polyline.Points = $pc
        if ($Polygon) {
            $pg = New-Object System.Windows.Media.PointCollection
            foreach ($p in $pc) { $pg.Add($p) }
            $pg.Add([System.Windows.Point]::new($W, $H)); $pg.Add([System.Windows.Point]::new($x0, $H))
            $Polygon.Points = $pg
        }
    }
    function Format-Rate([double]$BytesPerSec) {
        $bits = $BytesPerSec * 8
        if ($bits -ge 1e9) { return [string]::Format($Inv, '{0:0.0} Gbit/s', $bits / 1e9) }
        if ($bits -ge 1e6) { return [string]::Format($Inv, '{0:0.0} Mbit/s', $bits / 1e6) }
        return [string]::Format($Inv, '{0:0} kbit/s', $bits / 1e3)
    }

    # ------------------------- Tâches d'arrière-plan -------------------------
    # Une seule tâche à la fois (file d'attente) : jamais deux réparations en même temps.
    $script:LibText = $DiagLibrary.ToString()
    $script:Queue = New-Object System.Collections.Generic.List[object]
    $script:Task = $null

    function Start-UiTask([string]$Name, [string]$Script, $TaskArgs, [scriptblock]$OnDone, [switch]$Modal, [string]$Key = '') {
        if ($Key) {
            if (($script:Task -and $script:Task.Def.Key -eq $Key) -or @($script:Queue | Where-Object { $_.Key -eq $Key }).Count) { return }
        }
        $def = [pscustomobject]@{ Name = $Name; Script = $Script; Args = $TaskArgs; OnDone = $OnDone; Modal = [bool]$Modal; Key = $Key }
        # Une action demandée (réparation, installation) passe avant les recherches automatiques.
        if ($Modal) { $script:Queue.Insert(0, $def) } else { $script:Queue.Add($def) }
        if ($script:Task) {
            Write-Log ('En attente : {0} (après « {1} »)' -f $Name, $script:Task.Def.Name)
            if ($Modal) { Show-Info ("« {0} » démarrera dès que « {1} » sera terminé." -f $Name, $script:Task.Def.Name) }
        }
        Start-NextTask
    }

    function Start-NextTask {
        if ($script:Task -or $script:Queue.Count -eq 0) { return }
        $t = $script:Queue[0]; $script:Queue.RemoveAt(0)
        $sync = [hashtable]::Synchronized(@{ Status = $t.Name; Status2 = ''; Progress = -1
                Lines = [System.Collections.ArrayList]::Synchronized((New-Object System.Collections.ArrayList)) })
        $rs = [runspacefactory]::CreateRunspace()
        $rs.Open()
        $rs.SessionStateProxy.SetVariable('Sync', $sync)
        $rs.SessionStateProxy.SetVariable('TaskArgs', $t.Args)
        $rs.SessionStateProxy.SetVariable('Build', $Build)
        $ps = [powershell]::Create()
        $ps.Runspace = $rs
        [void]$ps.AddScript($script:LibText + "`r`n" + $t.Script)
        $script:Task = @{ Def = $t; Sync = $sync; Rs = $rs; Ps = $ps; Handle = $ps.BeginInvoke(); Start = Get-Date; Read = 0 }
        Write-Log ('Début : ' + $t.Name)
        if ($t.Modal) {
            $TxtBusyTitle.Text = $t.Name; $TxtBusy.Text = ''; $TxtBusy2.Text = ''; $TxtBusyTime.Text = ''
            $Overlay.Visibility = 'Visible'
        }
        $TxtTask.Text = $t.Name; $PbTask.Visibility = 'Visible'; $PbTask.IsIndeterminate = $true
    }

    function Watch-Task {
        $t = $script:Task
        if (-not $t) { if ($script:Queue.Count) { Start-NextTask }; return }
        $lines = $t.Sync.Lines
        while ($t.Read -lt $lines.Count) { Write-Log ('   ' + $lines[$t.Read]); $t.Read++ }
        $el = (Get-Date) - $t.Start
        $elTxt = '{0:00}:{1:00}' -f [int][Math]::Floor($el.TotalMinutes), $el.Seconds
        $p = [double]$t.Sync.Progress
        if ($p -ge 0) { $PbTask.IsIndeterminate = $false; $PbTask.Value = 100 * $p } else { $PbTask.IsIndeterminate = $true }
        $TxtTask.Text = ('{0} - {1}   ({2})' -f $t.Def.Name, $t.Sync.Status, $elTxt)
        if ($t.Def.Modal) {
            $TxtBusy.Text = [string]$t.Sync.Status
            $s2 = [string]$t.Sync.Status2
            if ($s2.Length -gt 140) { $s2 = $s2.Substring(0, 137) + '...' }
            $TxtBusy2.Text = $s2
            $TxtBusyTime.Text = ('Temps écoulé : {0}  ·  Ne fermez pas la fenêtre. Les détails sont dans l''onglet Journal.' -f $elTxt)
        }
        if ($t.Def.Key -eq 'scan') {
            if ($p -ge 0) { $PbScan.Value = 100 * $p }
            $TxtScanStatus.Text = [string]$t.Sync.Status
        }
        if (-not $t.Handle.IsCompleted) { return }

        $out = @(); $err = $null
        try { $out = @($t.Ps.EndInvoke($t.Handle)) } catch { $err = $_.Exception.Message }
        while ($t.Read -lt $lines.Count) { Write-Log ('   ' + $lines[$t.Read]); $t.Read++ }
        if ($err) { Write-Log ('ERREUR : ' + $err) }
        try { $t.Ps.Dispose(); $t.Rs.Dispose() } catch { }
        $script:Task = $null
        if ($t.Def.Modal) { $Overlay.Visibility = 'Collapsed' }
        $PbTask.Visibility = 'Collapsed'; $TxtTask.Text = 'Prêt.'
        Write-Log ('Fin : {0} ({1})' -f $t.Def.Name, $elTxt)
        if ($t.Def.OnDone) {
            try { & $t.Def.OnDone $out $err } catch { Write-Log ('ERREUR interface : ' + $_.Exception.Message) }
        }
        Start-NextTask
    }

    # ------------------------- Diagnostic -------------------------
    $script:Results = @()
    $script:FixBoxes = New-Object System.Collections.Generic.List[object]
    $script:LastPrompted = ''

    function Update-FixCount {
        $n = @($script:FixBoxes | Where-Object { $_.IsChecked -eq $true }).Count
        $BtnFixSel.Content = 'Réparer la sélection ({0})' -f $n
        $BtnFixSel.IsEnabled = ($n -gt 0)
    }

    function Get-RecommendedFix($r) {
        foreach ($f in @($r.Fixes)) { if ($Fixes.Contains($f) -and $Fixes[$f].Run) { return $f } }
        return $null
    }

    function Build-DiagList {
        $DiagPanel.Children.Clear(); $script:FixBoxes.Clear()
        $sorted = @($script:Results | Sort-Object { $LevelOrder[$_.Level] }, Cat)
        foreach ($r in $sorted) {
            $li = $LevelInfo[$r.Level]; if (-not $li) { $li = $LevelInfo['na'] }
            $card = New-Card
            $grid = New-Object System.Windows.Controls.Grid
            $c0 = New-Object System.Windows.Controls.ColumnDefinition; $c0.Width = [System.Windows.GridLength]::new(46)
            $c1 = New-Object System.Windows.Controls.ColumnDefinition
            $grid.ColumnDefinitions.Add($c0); $grid.ColumnDefinitions.Add($c1)

            $icon = New-Object System.Windows.Controls.Border
            $icon.Width = 32; $icon.Height = 32; $icon.CornerRadius = [System.Windows.CornerRadius]::new(16)
            $icon.Background = (Br $li.Bg); $icon.VerticalAlignment = 'Top'; $icon.HorizontalAlignment = 'Left'
            $it = New-Text $li.Icon $li.Fg 16 -Bold
            $it.HorizontalAlignment = 'Center'; $it.VerticalAlignment = 'Center'
            $icon.Child = $it
            [void]$grid.Children.Add($icon)

            $sp = New-Object System.Windows.Controls.StackPanel
            [System.Windows.Controls.Grid]::SetColumn($sp, 1)
            $head = New-Object System.Windows.Controls.WrapPanel
            $title = New-Text $r.Title '#E6E9EF' 14 -Bold; $title.Margin = (Th 0 0 10 0); $title.VerticalAlignment = 'Center'
            [void]$head.Children.Add($title)
            [void]$head.Children.Add((New-Badge $li.Label $li.Fg $li.Bg))
            [void]$head.Children.Add((New-Badge $r.Cat '#97A1B3' '#1B2130'))
            [void]$sp.Children.Add($head)
            [void]$sp.Children.Add((New-Text $r.Detail '#AEB6C6' 12.5 -Margin (Th 0 6 0 0)))

            if ($r.Level -ne 'ok' -and $r.Level -ne 'na' -and @($r.Fixes).Count) {
                $rec = Get-RecommendedFix $r
                $fx = New-Object System.Windows.Controls.WrapPanel
                $fx.Margin = (Th 0 6 0 0)
                foreach ($fid in @($r.Fixes)) {
                    if (-not $Fixes.Contains($fid)) { continue }
                    $f = $Fixes[$fid]
                    if ($f.Run) {
                        $cb = New-Object System.Windows.Controls.CheckBox
                        $label = $f.Title
                        if ($fid -eq $rec) { $label += '  (recommandé)' }
                        if ($f.Reboot) { $label += '  · redémarrage' }
                        $cb.Content = $label; $cb.Margin = (Th 0 6 18 0)
                        $cb.Tag = [pscustomobject]@{ Id = $fid; Data = $r.Data; Check = $r.Title; Level = $r.Level; Recommended = ($fid -eq $rec) }
                        $cb.ToolTip = ($f.Actions -join "`n")
                        $cb.Add_Click({ Update-FixCount })
                        $script:FixBoxes.Add($cb)
                        [void]$fx.Children.Add($cb)
                    } else {
                        $b = New-Object System.Windows.Controls.Button
                        $b.Style = $Window.FindResource('Small')
                        $b.Content = $f.Title; $b.Tag = $fid
                        $b.Add_Click({ Invoke-UiFix ([string]$this.Tag) })
                        [void]$fx.Children.Add($b)
                    }
                }
                [void]$sp.Children.Add($fx)
            }
            [void]$grid.Children.Add($sp)
            $card.Child = $grid
            [void]$DiagPanel.Children.Add($card)
        }
        Update-FixCount
    }

    function Invoke-UiFix([string]$Id) {
        $f = $Fixes[$Id]
        switch ($f.Ui) {
            'open'    { Open-Target $f.Target }
            'tab'     { $Tabs.SelectedIndex = [int]$f.Target; if ($Id -eq 'gotoupdates') { Start-UpdateScans } }
            'restart' { Request-Restart 'Un redémarrage termine les installations en attente et libère la mémoire.' }
        }
    }

    function Build-Tools {
        $ToolsPanel.Children.Clear()
        foreach ($id in @($Fixes.Keys)) {
            $f = $Fixes[$id]
            if (-not $f.Tool) { continue }
            $b = New-Object System.Windows.Controls.Button
            $sp = New-Object System.Windows.Controls.StackPanel
            [void]$sp.Children.Add((New-Text $f.Title '#E6E9EF' 13 -Bold))
            $sub = '~{0} min' -f $f.Minutes
            if ($f.Reboot) { $sub += ' · redémarrage' }
            [void]$sp.Children.Add((New-Text $sub '#97A1B3' 11))
            $b.Content = $sp; $b.Tag = $id; $b.Width = 260; $b.HorizontalContentAlignment = 'Left'
            $b.Padding = (Th 14 10 14 10)
            $b.ToolTip = ($f.Actions -join "`n")
            $b.Add_Click({ Invoke-Repairs @([pscustomobject]@{ Id = [string]$this.Tag; Data = $null; Check = 'Boîte à outils' }) '' })
            [void]$ToolsPanel.Children.Add($b)
        }
    }

    # Regroupe les réparations, affiche la liste exacte des actions, demande « Oui », puis lance.
    function Invoke-Repairs($Items, [string]$Intro) {
        $byId = [ordered]@{}
        foreach ($it in @($Items)) {
            if (-not $byId.Contains($it.Id)) { $byId[$it.Id] = New-Object System.Collections.Generic.List[object] }
            foreach ($d in @($it.Data)) { if ($null -ne $d -and -not $byId[$it.Id].Contains($d)) { $byId[$it.Id].Add($d) } }
        }
        if (-not $byId.Count) { Show-Info 'Aucune réparation n''est cochée.'; return }
        $text = @()
        if ($Intro) { $text += $Intro; $text += '' }
        $text += 'Voici exactement ce qui va être fait :'
        $minutes = 0; $reboot = $false; $irrev = $false
        foreach ($id in $byId.Keys) {
            $f = $Fixes[$id]
            $minutes += [int]$f.Minutes
            if ($f.Reboot) { $reboot = $true }
            if ($f.Irreversible) { $irrev = $true }
            $text += ''
            $text += ('■ ' + $f.Title + $(if ($f.Reboot) { '  (redémarrage nécessaire)' } else { '' }))
            foreach ($a in $f.Actions) { $text += ('     - ' + $a) }
            if ($id -eq 'services' -or $id -eq 'chkdsk') { $text += ('     Concerné : ' + (@($byId[$id]) -join ', ')) }
            if ($id -eq 'devices') { $text += ('     {0} périphérique(s) concerné(s)' -f $byId[$id].Count) }
        }
        $text += ''
        $wantRp = ($ChkRestore.IsChecked -eq $true) -and $script:IsClient -and -not $byId.Contains('restorepoint')
        if ($wantRp) { $text += 'Un point de restauration Windows sera créé d''abord.' }
        if ($irrev) { $text += 'Les fichiers supprimés par le nettoyage ne peuvent pas être récupérés.' }
        $text += ('Durée estimée : jusqu''à {0} minute(s). Vous pouvez continuer à utiliser le PC.' -f [Math]::Max(1, $minutes))
        $text += ''
        $text += 'Lancer ces réparations ?'
        if (-not (Confirm-Action ($text -join "`n") 'Warning')) { Write-Log 'Réparation annulée : non confirmée.'; return }

        $list = New-Object System.Collections.Generic.List[object]
        if ($wantRp) { $list.Add(@{ Id = 'restorepoint'; Data = 'auto' }) }
        foreach ($id in $byId.Keys) { $list.Add(@{ Id = $id; Data = @($byId[$id]) }) }
        Write-Log ('Réparations confirmées : ' + (($list | ForEach-Object { $_.Id }) -join ', '))
        Start-UiTask 'Réparation en cours' 'foreach ($x in $TaskArgs) { Invoke-Fix $x.Id $x.Data }' $list.ToArray() -Modal -OnDone {
            param($out, $err)
            $res = @($out | Where-Object { $_.PSObject.Properties['Ok'] })
            $lines = @($res | ForEach-Object { '{0} {1} : {2}' -f $(if ($_.Ok) { '✔' } else { '✖' }), $_.Title, $_.Message })
            $okN = @($res | Where-Object { $_.Ok }).Count
            $summary = ('{0} réparation(s) réussie(s) sur {1}.' -f $okN, $res.Count) + "`n`n" + ($lines -join "`n")
            if ($err) { $summary += "`n`nErreur : $err" }
            Update-Disks
            if (@($res | Where-Object { $_.Reboot }).Count) { Request-Restart ($summary + "`n`nCertaines réparations se terminent au redémarrage.") }
            else { Show-Info $summary $(if ($okN -eq $res.Count) { 'Information' } else { 'Warning' }) }
            Start-Scan
        }
    }

    function Get-ProblemItems([switch]$IncludeInfo) {
        $items = @()
        foreach ($r in @($script:Results)) {
            if ($r.Level -eq 'crit' -or $r.Level -eq 'warn' -or ($IncludeInfo -and $r.Level -eq 'info')) {
                $f = Get-RecommendedFix $r
                if ($f) { $items += [pscustomobject]@{ Id = $f; Data = $r.Data; Check = $r.Title; Level = $r.Level } }
            }
        }
        return $items
    }

    function Select-Recommended {
        foreach ($cb in $script:FixBoxes) { $cb.IsChecked = ($cb.Tag.Recommended -and ($cb.Tag.Level -eq 'crit' -or $cb.Tag.Level -eq 'warn')) }
        Update-FixCount
    }

    function Start-Scan([switch]$Auto) {
        $BtnScan.IsEnabled = $false; $BtnDashScan.IsEnabled = $false
        $PbScan.Value = 0; $TxtScanStatus.Text = 'Analyse en cours...'
        Start-UiTask 'Analyse du PC' 'Invoke-Scan' $null -Key 'scan' -OnDone {
            param($out, $err)
            $BtnScan.IsEnabled = $true; $BtnDashScan.IsEnabled = $true
            $script:Results = @($out | Where-Object { $_.PSObject.Properties['Level'] })
            $script:LastScan = Get-Date
            $PbScan.Value = 100
            $TxtScanStatus.Text = ('Analyse terminée à {0:HH:mm} : {1} point(s) vérifié(s).' -f $script:LastScan, $script:Results.Count)
            Build-DiagList
            Update-ScoreView
            Add-HistoryPoint
            $probs = @(Get-ProblemItems)
            if ($probs.Count -and $ChkAutoPrompt.IsChecked -eq $true -and -not $CaptureDir) {
                $sig = (@($probs | ForEach-Object { $_.Check }) | Sort-Object) -join '|'
                if ($sig -ne $script:LastPrompted) {
                    $script:LastPrompted = $sig
                    $names = @($script:Results | Where-Object { $_.Level -eq 'crit' -or $_.Level -eq 'warn' } | ForEach-Object { '{0} ({1})' -f $_.Title, $LevelInfo[$_.Level].Label })
                    Invoke-Repairs $probs ("L'analyse a trouvé {0} problème(s) :`n{1}" -f $names.Count, (Format-Bullets $names 10))
                }
            }
        }
    }

    function Update-ScoreView {
        $res = @($script:Results)
        $score = Get-HealthScore $res
        $col = Get-ScoreColor $score
        Set-Ring $ArcScore $score 168 16 $col
        $TxtScore.Text = [string]$score; $TxtScore.Foreground = (Br $col)
        $nc = @($res | Where-Object { $_.Level -eq 'crit' }).Count
        $nw = @($res | Where-Object { $_.Level -eq 'warn' }).Count
        $ni = @($res | Where-Object { $_.Level -eq 'info' }).Count
        $no = @($res | Where-Object { $_.Level -eq 'ok' }).Count
        $TxtNCrit.Text = '{0} critique(s)' -f $nc; $TxtNWarn.Text = '{0} à surveiller' -f $nw
        $TxtNInfo.Text = '{0} conseil(s)' -f $ni; $TxtNOk.Text = '{0} OK' -f $no
        if ($nc) { $TxtScoreLabel.Text = 'Des problèmes importants sont à réparer' }
        elseif ($nw) { $TxtScoreLabel.Text = 'Quelques points à surveiller' }
        elseif ($ni) { $TxtScoreLabel.Text = 'Bon état, quelques conseils' }
        else { $TxtScoreLabel.Text = 'Excellent état' }
        $TxtScoreLabel.Foreground = (Br $col)
        $top = @($res | Where-Object { $_.Level -eq 'crit' -or $_.Level -eq 'warn' } | Sort-Object { $LevelOrder[$_.Level] } | Select-Object -First 3 | ForEach-Object { $_.Title })
        $TxtScoreDetail.Text = $(if ($top.Count) { 'À traiter : ' + ($top -join ', ') + '.' } else { 'Aucun problème important détecté.' })
        $BtnDashFix.IsEnabled = (@(Get-ProblemItems).Count -gt 0)
        $TxtLastScan.Text = ('Dernière analyse : {0:dd/MM/yyyy HH:mm}' -f $script:LastScan)
        $TxtHeadScore.Text = 'Santé : {0}/100' -f $score; $TxtHeadScore.Foreground = (Br $col)

        # Résultats par catégorie : barre empilée (OK / conseils / à surveiller / critiques)
        $CatPanel.Children.Clear()
        foreach ($cat in $Categories) {
            $items = @($res | Where-Object { $_.Cat -eq $cat -and $_.Level -ne 'na' })
            if (-not $items.Count) { continue }
            $bad = @($items | Where-Object { $_.Level -eq 'crit' -or $_.Level -eq 'warn' }).Count
            $dp = New-Object System.Windows.Controls.DockPanel
            $dp.Margin = (Th 0 0 0 2)
            $cnt = New-Text $(if ($bad) { "$bad problème(s)" } else { 'OK' }) $(if ($bad) { '#FBBF24' } else { '#5BD48A' }) 11.5
            [System.Windows.Controls.DockPanel]::SetDock($cnt, 'Right'); [void]$dp.Children.Add($cnt)
            [void]$dp.Children.Add((New-Text $cat '#C3CAD6' 12.5))
            [void]$CatPanel.Children.Add($dp)
            $g = New-Object System.Windows.Controls.Grid
            $g.Height = 8; $g.Margin = (Th 0 0 0 10)
            $k = 0
            foreach ($lv in @('ok', 'info', 'warn', 'crit')) {
                $n = @($items | Where-Object { $_.Level -eq $lv }).Count
                if (-not $n) { continue }
                $cd = New-Object System.Windows.Controls.ColumnDefinition; $cd.Width = [System.Windows.GridLength]::new($n, 'Star')
                $g.ColumnDefinitions.Add($cd)
                $seg = New-Object System.Windows.Controls.Border
                $seg.Background = (Br $LevelInfo[$lv].Fg); $seg.Margin = (Th 0 0 2 0); $seg.CornerRadius = [System.Windows.CornerRadius]::new(3)
                $seg.ToolTip = '{0} : {1}' -f $LevelInfo[$lv].Label, $n
                [System.Windows.Controls.Grid]::SetColumn($seg, $k); [void]$g.Children.Add($seg)
                $k++
            }
            [void]$CatPanel.Children.Add($g)
        }
    }

    # ------------------------- Historique du score -------------------------
    $script:History = @(Import-History)
    function Add-HistoryPoint {
        $res = @($script:Results)
        $script:History = @($script:History) + [pscustomobject]@{
            Date = (Get-Date).ToString('s'); Score = (Get-HealthScore $res)
            Crit = @($res | Where-Object { $_.Level -eq 'crit' }).Count; Warn = @($res | Where-Object { $_.Level -eq 'warn' }).Count }
        if ($script:History.Count -gt 30) { $script:History = @($script:History | Select-Object -Last 30) }
        if (-not $CaptureDir) { try { ConvertTo-Json @($script:History) | Set-Content -LiteralPath $HistoryFile -Encoding UTF8 } catch { } }
        Update-HistoryChart
    }
    function Update-HistoryChart {
        $HistPanel.Children.Clear(); $HistPanel.ColumnDefinitions.Clear()
        $h = @($script:History)
        if (-not $h.Count) { return }
        $slots = [Math]::Max(12, $h.Count)
        for ($i = 0; $i -lt $slots; $i++) {
            $cd = New-Object System.Windows.Controls.ColumnDefinition; $HistPanel.ColumnDefinitions.Add($cd)
        }
        $off = $slots - $h.Count
        for ($i = 0; $i -lt $h.Count; $i++) {
            $s = [int]$h[$i].Score
            $bar = New-Object System.Windows.Controls.Border
            $bar.VerticalAlignment = 'Bottom'; $bar.Margin = (Th 3 0 3 0)
            $bar.Height = [Math]::Max(4, 124 * $s / 100)
            $bar.Background = (Br (Get-ScoreColor $s)); $bar.CornerRadius = [System.Windows.CornerRadius]::new(4, 4, 0, 0)
            $d = [datetime]::Parse([string]$h[$i].Date, $Inv)
            $bar.ToolTip = ('{0:dd/MM HH:mm} : {1}/100' -f $d, $s)
            [System.Windows.Controls.Grid]::SetColumn($bar, $off + $i)
            [void]$HistPanel.Children.Add($bar)
        }
        $TxtHistFirst.Text = ('{0:dd/MM/yyyy}' -f [datetime]::Parse([string]$h[0].Date, $Inv))
        $TxtHistLast.Text = ('{0:dd/MM/yyyy HH:mm} · {1} analyse(s)' -f [datetime]::Parse([string]$h[-1].Date, $Inv), $h.Count)
    }

    # ------------------------- Disques et informations -------------------------
    function Update-Disks {
        $DiskPanel.Children.Clear()
        foreach ($d in @(Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' -ErrorAction SilentlyContinue)) {
            if (-not $d.Size) { continue }
            $used = 100 * ($d.Size - $d.FreeSpace) / $d.Size
            $col = Get-UsageColor $used '#3B82F6'
            $dp = New-Object System.Windows.Controls.DockPanel
            $dp.Margin = (Th 0 0 0 4)
            $right = New-Text ('{0} libres sur {1}' -f (Format-Size $d.FreeSpace), (Format-Size $d.Size)) '#97A1B3' 12
            [System.Windows.Controls.DockPanel]::SetDock($right, 'Right'); [void]$dp.Children.Add($right)
            $name = '{0}  {1}' -f $d.DeviceID, $(if ($d.VolumeName) { $d.VolumeName } elseif ($d.DeviceID -eq $env:SystemDrive) { 'Windows' } else { '' })
            [void]$dp.Children.Add((New-Text $name '#E6E9EF' 13 -Bold))
            [void]$DiskPanel.Children.Add($dp)
            $bar = New-Bar $used 100 $col 12
            $bar.Margin = (Th 0 0 0 14)
            $bar.ToolTip = ('{0:0} % utilisés' -f $used)
            [void]$DiskPanel.Children.Add($bar)
            if ($d.DeviceID -eq $env:SystemDrive) {
                Set-Ring $ArcDisk $used 96 10 (Get-UsageColor $used '#F59E0B')
                $TxtDisk.Text = '{0:0} %' -f $used
                $LblDisk.Text = "Disque $($d.DeviceID)`n$(Format-Size $d.FreeSpace) libres"
            }
        }
    }

    function Add-InfoRow([string]$Key, [string]$Value) {
        $row = $InfoGrid.RowDefinitions.Count
        $InfoGrid.RowDefinitions.Add((New-Object System.Windows.Controls.RowDefinition))
        $k = New-Text $Key '#97A1B3' 12.5 -Margin (Th 0 0 16 7)
        $v = New-Text $Value '#E6E9EF' 12.5 -Margin (Th 0 0 0 7)
        [System.Windows.Controls.Grid]::SetRow($k, $row); [System.Windows.Controls.Grid]::SetRow($v, $row)
        [System.Windows.Controls.Grid]::SetColumn($v, 1)
        [void]$InfoGrid.Children.Add($k); [void]$InfoGrid.Children.Add($v)
    }

    function Build-Info {
        $os = Get-CimInstance Win32_OperatingSystem -ErrorAction SilentlyContinue
        $cpu = @(Get-CimInstance Win32_Processor -ErrorAction SilentlyContinue)[0]
        $gpus = @(Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue | Where-Object { $_.Name -notmatch 'Basic Display|Remote|Mirror|Virtual' } | ForEach-Object { $_.Name })
        $board = Get-CimInstance Win32_ComputerSystem -ErrorAction SilentlyContinue
        $disp = [string]$CurrentVersionKey.DisplayVersion
        $osName = [string]$os.Caption
        if ($IsWin11) { $osName = $osName -replace 'Windows 10', 'Windows 11' }
        Add-InfoRow 'Système' ('{0} {1} (build {2}.{3})' -f $osName, $disp, $Build, $CurrentVersionKey.UBR)
        if ($cpu) { Add-InfoRow 'Processeur' ('{0} · {1} cœurs / {2} threads' -f ($cpu.Name -replace '\s+', ' ').Trim(), $cpu.NumberOfCores, $cpu.NumberOfLogicalProcessors) }
        if ($os) { Add-InfoRow 'Mémoire' (Format-Size ([double]$os.TotalVisibleMemorySize * 1KB)) }
        if ($gpus.Count) { Add-InfoRow 'Carte graphique' ($gpus -join ' · ') }
        if ($board) { Add-InfoRow 'Modèle' ('{0} {1}' -f $board.Manufacturer, $board.Model) }
        if ($os) {
            $up = (Get-Date) - $os.LastBootUpTime
            Add-InfoRow 'Allumé depuis' ('{0} j {1} h {2} min' -f $up.Days, $up.Hours, $up.Minutes)
        }
        $script:RamTotal = if ($os) { [double]$os.TotalVisibleMemorySize * 1KB } else { 0 }
    }

    # ------------------------- Mises à jour -------------------------
    $script:WgBoxes = New-Object System.Collections.Generic.List[object]
    $script:WuBoxes = New-Object System.Collections.Generic.List[object]
    $script:WgList = $null; $script:WuList = $null

    function Update-UpdCounts {
        $n = @($script:WgBoxes | Where-Object { $_.IsChecked -eq $true }).Count
        $BtnWgUpdate.Content = 'Mettre à jour la sélection ({0})' -f $n; $BtnWgUpdate.IsEnabled = ($n -gt 0)
        $m = @($script:WuBoxes | Where-Object { $_.IsChecked -eq $true }).Count
        $BtnWuInstall.Content = 'Installer la sélection ({0})' -f $m; $BtnWuInstall.IsEnabled = ($m -gt 0)
        $TxtUpdSoftN.Text = $(if ($null -eq $script:WgList) { '?' } else { [string]@($script:WgList).Count })
        $TxtUpdWinN.Text = $(if ($null -eq $script:WuList) { '?' } else { [string]@($script:WuList | Where-Object { -not $_.Optional }).Count })
        foreach ($t in @($TxtUpdSoftN, $TxtUpdWinN)) {
            $t.Foreground = (Br $(if ($t.Text -eq '?') { '#97A1B3' } elseif ($t.Text -eq '0') { '#5BD48A' } else { '#FBBF24' }))
        }
        if ($null -ne $script:WgList -or $null -ne $script:WuList) { $TxtUpdState.Text = ('Dernière recherche : {0:HH:mm}' -f (Get-Date)) }
    }

    function New-UpdateRow([string]$Title, [string]$Sub, $Tag, $Boxes, [string[]]$Badges) {
        $card = New-Card
        $dp = New-Object System.Windows.Controls.DockPanel
        $cb = New-Object System.Windows.Controls.CheckBox
        $cb.Tag = $Tag; $cb.Margin = (Th 0 0 12 0); $cb.VerticalAlignment = 'Center'
        $cb.Add_Click({ Update-UpdCounts })
        $Boxes.Add($cb)
        [void]$dp.Children.Add($cb)
        $sp = New-Object System.Windows.Controls.StackPanel
        $wp = New-Object System.Windows.Controls.WrapPanel
        $t = New-Text $Title '#E6E9EF' 13 -Bold; $t.Margin = (Th 0 0 10 0); $t.VerticalAlignment = 'Center'
        [void]$wp.Children.Add($t)
        foreach ($b in @($Badges | Where-Object { $_ })) { [void]$wp.Children.Add((New-Badge $b '#7FB0FF' '#172440')) }
        [void]$sp.Children.Add($wp)
        [void]$sp.Children.Add((New-Text $Sub '#97A1B3' 12 -Margin (Th 0 4 0 0)))
        [void]$dp.Children.Add($sp)
        $card.Child = $dp
        return $card
    }

    function Build-WgList {
        $WgPanel.Children.Clear(); $script:WgBoxes.Clear()
        foreach ($p in @($script:WgList)) {
            $sub = '{0} → {1}   ·   {2}' -f $p.Version, $p.Available, $p.Id
            $card = New-UpdateRow $p.Name $sub $p $script:WgBoxes @($(if ($p.Source) { $p.Source }))
            $last = $script:WgBoxes[$script:WgBoxes.Count - 1]
            if ($p.Truncated) { $last.IsEnabled = $false; $last.ToolTip = 'Identifiant tronqué par winget : mettez ce logiciel à jour depuis le logiciel lui-même.' }
            [void]$WgPanel.Children.Add($card)
        }
        Update-UpdCounts
    }

    function Build-WuList {
        $WuPanel.Children.Clear(); $script:WuBoxes.Clear()
        foreach ($u in @($script:WuList | Sort-Object Optional, Driver)) {
            $sub = @()
            if ($u.Kb) { $sub += $u.Kb }
            if ($u.Size -gt 0) { $sub += ('jusqu''à ' + (Format-Size $u.Size)) }
            $badges = @($(if ($u.Driver) { 'Pilote' }), $(if ($u.Optional) { 'Facultative' } else { 'Importante' }))
            [void]$WuPanel.Children.Add((New-UpdateRow $u.Title ($sub -join '   ·   ') $u $script:WuBoxes $badges))
        }
        Update-UpdCounts
    }

    function Start-WingetScan {
        $wg = Get-WingetPath
        if (-not $wg) {
            $TxtWgMsg.Text = 'winget n''est pas disponible. Installez « Programme d''installation d''application » (App Installer) depuis le Microsoft Store, puis réessayez.'
            $TxtWgMsg.Foreground = (Br '#FBBF24')
            return
        }
        $TxtWgMsg.Text = 'Recherche en cours...'; $TxtWgMsg.Foreground = (Br '#97A1B3')
        Start-UiTask 'Recherche des mises à jour des logiciels' 'Find-WingetUpdates $TaskArgs' $wg -Key 'wgscan' -OnDone {
            param($out, $err)
            $lines = @($out | ForEach-Object { [string]$_ })
            try { $lines | Set-Content -LiteralPath (Join-Path $DataPath 'winget-derniere-recherche.txt') -Encoding UTF8 } catch { }
            $list = ConvertFrom-WingetTable $lines
            if ($null -eq $list) {
                $script:WgList = @()
                $last = [string](@(Split-OutputLines $lines | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '\w{3}' }) | Select-Object -Last 1)
                if ($last.Length -gt 200) { $last = $last.Substring(0, 197) + '...' }
                $TxtWgMsg.Text = 'Aucune mise à jour trouvée. ' + $last; $TxtWgMsg.Foreground = (Br '#5BD48A')
            } else {
                $script:WgList = @($list)
                if ($script:WgList.Count) { $TxtWgMsg.Text = ('{0} mise(s) à jour disponible(s). Cochez celles à installer.' -f $script:WgList.Count); $TxtWgMsg.Foreground = (Br '#FBBF24') }
                else { $TxtWgMsg.Text = 'Tous vos logiciels connus de winget sont à jour.'; $TxtWgMsg.Foreground = (Br '#5BD48A') }
            }
            Write-Log ('winget : {0} mise(s) à jour disponible(s).' -f @($script:WgList).Count)
            Build-WgList
        }
    }

    function Start-WuScan {
        $TxtWuMsg.Text = 'Recherche en cours (une à plusieurs minutes)...'; $TxtWuMsg.Foreground = (Br '#97A1B3')
        Start-UiTask 'Recherche Windows Update' 'Find-WindowsUpdates' $null -Key 'wuscan' -OnDone {
            param($out, $err)
            if ($err) { $TxtWuMsg.Text = 'Recherche impossible : ' + $err; $TxtWuMsg.Foreground = (Br '#F87171'); return }
            $script:WuList = @($out | Where-Object { $_.PSObject.Properties['Title'] })
            $imp = @($script:WuList | Where-Object { -not $_.Optional }).Count
            if ($script:WuList.Count) { $TxtWuMsg.Text = ('{0} mise(s) à jour, dont {1} importante(s).' -f $script:WuList.Count, $imp); $TxtWuMsg.Foreground = (Br $(if ($imp) { '#FBBF24' } else { '#5BD48A' })) }
            else { $TxtWuMsg.Text = 'Windows est à jour.'; $TxtWuMsg.Foreground = (Br '#5BD48A') }
            Write-Log ('Windows Update : {0} mise(s) à jour disponible(s).' -f $script:WuList.Count)
            Build-WuList
        }
    }

    function Start-UpdateScans {
        if ($null -eq $script:WgList) { Start-WingetScan }
        if ($null -eq $script:WuList) { Start-WuScan }
    }

    # ------------------------- Surveillance en direct -------------------------
    $script:Sync = [hashtable]::Synchronized(@{ Run = $true })
    $MonRunspace = [runspacefactory]::CreateRunspace()
    $MonRunspace.Open()
    $MonRunspace.SessionStateProxy.SetVariable('Sync', $script:Sync)
    $MonPS = [powershell]::Create()
    $MonPS.Runspace = $MonRunspace
    [void]$MonPS.AddScript({
        $smi = @((Join-Path $env:SystemRoot 'System32\nvidia-smi.exe'),
                 (Join-Path $env:ProgramFiles 'NVIDIA Corporation\NVSMI\nvidia-smi.exe')) |
               Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        $thermalOk = $true
        $prevNet = $null; $sw = [Diagnostics.Stopwatch]::StartNew()
        while ($Sync.Run) {
            try {
                $r = Get-CimInstance Win32_PerfRawData_PerfOS_Processor -Filter "Name='_Total'" -ErrorAction Stop
                $cur = @{ Idle = [double]$r.PercentProcessorTime; Stamp = [double]$r.Timestamp_Sys100NS }
                if ($prevCpu -and $cur.Stamp -gt $prevCpu.Stamp) {
                    $u = (1 - ($cur.Idle - $prevCpu.Idle) / ($cur.Stamp - $prevCpu.Stamp)) * 100
                    $Sync.Cpu = [Math]::Round([Math]::Max(0, [Math]::Min(100, $u)), 1)
                }
                $prevCpu = $cur
            } catch { $Sync.Cpu = $null }
            try {
                $os = Get-CimInstance Win32_OperatingSystem -ErrorAction Stop
                $Sync.Ram = [Math]::Round(100 - 100 * $os.FreePhysicalMemory / $os.TotalVisibleMemorySize, 1)
                $Sync.RamUsed = ([double]$os.TotalVisibleMemorySize - [double]$os.FreePhysicalMemory) * 1KB
            } catch { $Sync.Ram = $null }
            try {
                $eng = @(Get-CimInstance Win32_PerfRawData_GPUPerformanceCounters_GPUEngine -ErrorAction Stop | Where-Object { $_.Name -like '*engtype_3D' })
                $curGpu = @{}; $sum = 0.0
                foreach ($e in $eng) {
                    $curGpu[$e.Name] = @([double]$e.UtilizationPercentage, [double]$e.Timestamp_Sys100NS)
                    if ($prevGpu -and $prevGpu.ContainsKey($e.Name)) {
                        $pv = $prevGpu[$e.Name]; $dt = $curGpu[$e.Name][1] - $pv[1]
                        if ($dt -gt 0) { $sum += ($curGpu[$e.Name][0] - $pv[0]) / $dt * 100 }
                    }
                }
                if ($prevGpu) { $Sync.Gpu = [Math]::Round([Math]::Max(0, [Math]::Min(100, $sum)), 1) }
                $prevGpu = $curGpu
            } catch { $Sync.Gpu = $null }
            try {
                $rx = [double]0; $tx = [double]0
                foreach ($ni in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
                    if ($ni.OperationalStatus -ne 'Up' -or $ni.NetworkInterfaceType -eq 'Loopback' -or $ni.NetworkInterfaceType -eq 'Tunnel') { continue }
                    $st = $ni.GetIPStatistics(); $rx += $st.BytesReceived; $tx += $st.BytesSent
                }
                $now = $sw.Elapsed.TotalSeconds
                if ($prevNet -and $now -gt $prevNet[2]) {
                    $Sync.NetDown = [Math]::Max(0, ($rx - $prevNet[0]) / ($now - $prevNet[2]))
                    $Sync.NetUp = [Math]::Max(0, ($tx - $prevNet[1]) / ($now - $prevNet[2]))
                }
                $prevNet = @($rx, $tx, $now)
            } catch { }
            if ($smi) {
                try {
                    $line = @(& $smi --query-gpu=temperature.gpu,utilization.gpu --format=csv,noheader,nounits 2>$null)[0]
                    $p = $line -split ','
                    $Sync.GpuTemp = [int]$p[0].Trim(); $Sync.GpuNv = [int]$p[1].Trim()
                } catch { $Sync.GpuTemp = $null; $Sync.GpuNv = $null }
            }
            if ($thermalOk) {
                try {
                    $z = Get-CimInstance -Namespace 'root/wmi' -ClassName MSAcpi_ThermalZoneTemperature -ErrorAction Stop | Select-Object -First 1
                    $c = [int][Math]::Round($z.CurrentTemperature / 10 - 273.15)
                    if ($c -gt 5 -and $c -lt 125) { $Sync.CpuTemp = $c } else { $Sync.CpuTemp = $null; $thermalOk = $false }
                } catch { $Sync.CpuTemp = $null; $thermalOk = $false }
            }
            $Sync.Stamp = [DateTime]::Now.Ticks
            for ($i = 0; $i -lt 20 -and $Sync.Run; $i++) { Start-Sleep -Milliseconds 100 }
        }
    })
    $MonHandle = $MonPS.BeginInvoke()

    $Slots = 60
    $script:HCpu = New-Object System.Collections.Generic.List[double]
    $script:HRam = New-Object System.Collections.Generic.List[double]
    $script:HGpu = New-Object System.Collections.Generic.List[double]
    $script:HDown = New-Object System.Collections.Generic.List[double]
    $script:HUp = New-Object System.Collections.Generic.List[double]
    $script:LastStamp = 0
    function Push-Value($List, $Value) { $List.Add([double]$Value); while ($List.Count -gt $Slots) { $List.RemoveAt(0) } }

    function Update-Monitor {
        $s = $script:Sync
        if (-not $s.Stamp -or $s.Stamp -eq $script:LastStamp) { return }
        $script:LastStamp = $s.Stamp
        $g = $s.Gpu; if ($null -ne $s.GpuNv) { $g = $s.GpuNv }
        if ($null -ne $s.Cpu) {
            Push-Value $script:HCpu $s.Cpu
            Set-Ring $ArcCpu $s.Cpu 96 10 (Get-UsageColor $s.Cpu '#3B82F6'); $TxtCpu.Text = '{0:0} %' -f $s.Cpu
        } else { $TxtCpu.Text = 'n/d' }
        if ($null -ne $s.Ram) {
            Push-Value $script:HRam $s.Ram
            Set-Ring $ArcRam $s.Ram 96 10 (Get-UsageColor $s.Ram '#A78BFA'); $TxtRam.Text = '{0:0} %' -f $s.Ram
            if ($script:RamTotal) { $LblRam.Text = "Mémoire`n{0} / {1}" -f (Format-Size $s.RamUsed), (Format-Size $script:RamTotal) }
        }
        if ($null -ne $g) {
            Push-Value $script:HGpu $g
            Set-Ring $ArcGpu $g 96 10 (Get-UsageColor $g '#34D399'); $TxtGpu.Text = '{0:0} %' -f $g
        } else { $TxtGpu.Text = 'n/d' }
        $temps = @()
        if ($null -ne $s.GpuTemp) { $temps += ('Carte graphique : {0} °C' -f $s.GpuTemp); $LblGpu.Text = "Carte graphique`n$($s.GpuTemp) °C" }
        if ($null -ne $s.CpuTemp) { $temps += ('Capteur de la carte mère : {0} °C' -f $s.CpuTemp) }
        $TxtTemps.Text = $(if ($temps.Count) { 'Températures : ' + ($temps -join '  ·  ') } else { 'Températures : non communiquées à Windows par ce PC (utilisez le logiciel du fabricant).' })

        $w = $CvLive.ActualWidth; $h = $CvLive.ActualHeight
        Set-Line $PlCpu $script:HCpu 100 $w $h $Slots $PgCpu
        Set-Line $PlRam $script:HRam 100 $w $h $Slots
        Set-Line $PlGpu $script:HGpu 100 $w $h $Slots

        if ($null -ne $s.NetDown) {
            Push-Value $script:HDown $s.NetDown; Push-Value $script:HUp $s.NetUp
            $TxtNetDown.Text = Format-Rate $s.NetDown; $TxtNetUp.Text = Format-Rate $s.NetUp
            $max = [Math]::Max(125000.0, (@($script:HDown) + @($script:HUp) | Measure-Object -Maximum).Maximum * 1.15)
            Set-Line $PlDown $script:HDown $max $CvNet.ActualWidth $CvNet.ActualHeight $Slots $PgDown
            Set-Line $PlUp $script:HUp $max $CvNet.ActualWidth $CvNet.ActualHeight $Slots
            $TxtNetScale.Text = 'Échelle : ' + (Format-Rate $max) + ' · 2 dernières minutes'
        }
    }

    # ------------------------- Rapport -------------------------
    function Export-Report {
        $enc = { param($t) [System.Net.WebUtility]::HtmlEncode([string]$t) }
        $score = Get-HealthScore $script:Results
        $col = Get-ScoreColor $score
        $rows = foreach ($r in @($script:Results | Sort-Object { $LevelOrder[$_.Level] })) {
            $li = $LevelInfo[$r.Level]
            "<tr><td><span class='b' style='color:$($li.Fg);background:$($li.Bg)'>$(& $enc $li.Label)</span></td><td>$(& $enc $r.Cat)</td><td><b>$(& $enc $r.Title)</b><br><span class='m'>$(& $enc $r.Detail)</span></td></tr>"
        }
        $info = for ($i = 0; $i + 1 -lt $InfoGrid.Children.Count; $i += 2) {
            "<tr><td class='m'>$(& $enc $InfoGrid.Children[$i].Text)</td><td>$(& $enc $InfoGrid.Children[$i + 1].Text)</td></tr>"
        }
        $upd = @()
        foreach ($p in @($script:WgList)) { if ($p) { $upd += "<li>$(& $enc $p.Name) : $(& $enc $p.Version) → $(& $enc $p.Available)</li>" } }
        foreach ($u in @($script:WuList)) { if ($u) { $upd += "<li>$(& $enc $u.Title)</li>" } }
        if (-not $upd.Count) { $upd = @('<li class="m">Aucune mise à jour en attente (ou recherche non faite).</li>') }
        $html = @"
<!doctype html><html lang="fr"><head><meta charset="utf-8"><title>Rapport Dashboard PC</title>
<style>body{font-family:Segoe UI,Arial,sans-serif;background:#0E1116;color:#E6E9EF;margin:0;padding:32px;max-width:1000px}
h1{margin:0 0 4px}h2{margin-top:32px;font-size:18px}.m{color:#97A1B3}table{border-collapse:collapse;width:100%}
td{padding:10px;border-bottom:1px solid #242B39;vertical-align:top}.b{padding:2px 8px;border-radius:6px;font-size:12px;white-space:nowrap}
.s{font-size:56px;font-weight:700;color:$col}@media print{body{background:#fff;color:#000}.m{color:#555}td{border-color:#ccc}}</style></head><body>
<h1>Rapport Dashboard PC</h1><div class="m">$(Get-Date -Format 'dd/MM/yyyy HH:mm') · version $AppVersion</div>
<h2>Score de santé</h2><div class="s">$score<span class="m" style="font-size:20px"> / 100</span></div>
<h2>Ce PC</h2><table>$($info -join '')</table>
<h2>Résultats de l'analyse</h2><table>$($rows -join '')</table>
<h2>Mises à jour disponibles</h2><ul>$($upd -join '')</ul>
</body></html>
"@
        $f = Join-Path $DataPath ('rapport-{0}.html' -f (Get-Date -Format 'yyyyMMdd-HHmm'))
        Set-Content -LiteralPath $f -Value $html -Encoding UTF8
        Write-Log ('Rapport créé : ' + $f)
        Open-Target $f
    }

    # ------------------------- Boutons -------------------------
    $BtnScan.Add_Click({ Start-Scan })
    $BtnDashScan.Add_Click({ $Tabs.SelectedIndex = 1; Start-Scan })
    $BtnDashFix.Add_Click({
        $Tabs.SelectedIndex = 1
        Select-Recommended
        Invoke-Repairs @(Get-ProblemItems) ''
    })
    $BtnFixSel.Add_Click({ Invoke-Repairs @($script:FixBoxes | Where-Object { $_.IsChecked -eq $true } | ForEach-Object { $_.Tag }) '' })
    $BtnRecommend.Add_Click({ Select-Recommended })
    $BtnNone.Add_Click({ foreach ($cb in $script:FixBoxes) { $cb.IsChecked = $false }; Update-FixCount })

    $ChkRestore.IsChecked = [bool]$script:Settings.RestorePoint
    $ChkAutoScan.IsChecked = [bool]$script:Settings.AutoScan
    $ChkAutoPrompt.IsChecked = [bool]$script:Settings.AutoPrompt
    $ChkAutoUpd.IsChecked = [bool]$script:Settings.AutoUpdates
    foreach ($pair in @(@($ChkRestore, 'RestorePoint'), @($ChkAutoScan, 'AutoScan'), @($ChkAutoPrompt, 'AutoPrompt'), @($ChkAutoUpd, 'AutoUpdates'))) {
        $pair[0].Tag = $pair[1]
        $pair[0].Add_Click({ $script:Settings[[string]$this.Tag] = ($this.IsChecked -eq $true); Save-Settings })
    }
    if (-not $script:IsClient) { $ChkRestore.IsChecked = $false; $ChkRestore.IsEnabled = $false }

    $BtnDashUpdates.Add_Click({ $Tabs.SelectedIndex = 2; Start-UpdateScans })
    $BtnWgScan.Add_Click({ Start-WingetScan })
    $BtnWuScan.Add_Click({ Start-WuScan })
    $BtnWgAll.Add_Click({ foreach ($cb in $script:WgBoxes) { if ($cb.IsEnabled) { $cb.IsChecked = $true } }; Update-UpdCounts })
    $BtnWgNone.Add_Click({ foreach ($cb in $script:WgBoxes) { $cb.IsChecked = $false }; Update-UpdCounts })
    $BtnWuAll.Add_Click({ foreach ($cb in $script:WuBoxes) { $cb.IsChecked = (-not $cb.Tag.Optional) }; Update-UpdCounts })
    $BtnWuNone.Add_Click({ foreach ($cb in $script:WuBoxes) { $cb.IsChecked = $false }; Update-UpdCounts })
    $BtnWuSettings.Add_Click({ Open-Target 'ms-settings:windowsupdate' })
    $BtnStoreUpd.Add_Click({ Open-Target 'ms-windows-store://downloadsandupdates' })
    $BtnDefSig.Add_Click({ Invoke-Repairs @([pscustomobject]@{ Id = 'defsig'; Data = $null }) '' })

    $BtnWgUpdate.Add_Click({
        $sel = @($script:WgBoxes | Where-Object { $_.IsChecked -eq $true } | ForEach-Object { $_.Tag })
        if (-not $sel.Count) { return }
        $names = @($sel | ForEach-Object { '{0}  ({1} → {2})' -f $_.Name, $_.Version, $_.Available })
        $msg = "Vous allez mettre à jour {0} logiciel(s) avec winget, l'outil officiel de Microsoft :`n`n{1}`n`nFermez ces logiciels avant de continuer. Une mise à jour ne peut pas être annulée.`n`nConfirmez-vous ?" -f $sel.Count, (Format-Bullets $names)
        if (-not (Confirm-Action $msg)) { Write-Log 'Mises à jour des logiciels annulées : non confirmées.'; return }
        $pk = @($sel | ForEach-Object { [pscustomobject]@{ Id = $_.Id; Name = $_.Name } })
        Start-UiTask 'Mise à jour des logiciels' 'Install-WingetUpdates $TaskArgs[0] $TaskArgs[1]' @((Get-WingetPath), $pk) -Modal -OnDone {
            param($out, $err)
            $res = @($out | Where-Object { $_.PSObject.Properties['Ok'] })
            $done = @($res | Where-Object { $_.Ok } | ForEach-Object { $_.Id })
            $script:WgList = @($script:WgList | Where-Object { $done -notcontains $_.Id })
            Build-WgList
            $bad = @($res | Where-Object { -not $_.Ok } | ForEach-Object { '{0} (code {1})' -f $_.Name, $_.Code })
            $summary = '{0} logiciel(s) mis à jour sur {1}.' -f $done.Count, $res.Count
            if ($bad.Count) { Show-Info ($summary + "`n`nÉchecs :`n" + (Format-Bullets $bad) + "`n`nCertains logiciels doivent être fermés, ou mis à jour depuis le logiciel lui-même.") 'Warning' }
            else { Show-Info $summary }
        }
    })

    $BtnWuInstall.Add_Click({
        $sel = @($script:WuBoxes | Where-Object { $_.IsChecked -eq $true } | ForEach-Object { $_.Tag })
        if (-not $sel.Count) { return }
        $msg = "Vous allez télécharger et installer {0} mise(s) à jour Windows :`n`n{1}`n`nLes conditions de licence de Microsoft éventuelles seront acceptées. Le PC devra peut-être redémarrer.`n`nConfirmez-vous ?" -f $sel.Count, (Format-Bullets @($sel | ForEach-Object { $_.Title }))
        if (-not (Confirm-Action $msg)) { Write-Log 'Mises à jour Windows annulées : non confirmées.'; return }
        Start-UiTask 'Installation des mises à jour Windows' 'Install-WindowsUpdates $TaskArgs' @($sel | ForEach-Object { $_.Id }) -Modal -OnDone {
            param($out, $err)
            $res = @($out | Where-Object { $_.PSObject.Properties['Ok'] })
            $done = @($res | Where-Object { $_.Ok } | ForEach-Object { $_.Id })
            $script:WuList = @($script:WuList | Where-Object { $done -notcontains $_.Id })
            Build-WuList
            $summary = '{0} mise(s) à jour installée(s) sur {1}.' -f $done.Count, $res.Count
            if ($err) { $summary += "`n`nErreur : $err" }
            $bad = @($res | Where-Object { -not $_.Ok } | ForEach-Object { $_.Title })
            if ($bad.Count) { $summary += "`n`nÉchecs :`n" + (Format-Bullets $bad) }
            if (@($res | Where-Object { $_.Reboot }).Count) { Request-Restart ($summary + "`n`nWindows doit redémarrer pour terminer l'installation.") }
            else { Show-Info $summary $(if ($bad.Count -or $err) { 'Warning' } else { 'Information' }) }
        }
    })

    $BtnReport.Add_Click({ try { Export-Report } catch { Show-Info ('Rapport impossible : ' + $_.Exception.Message) 'Warning' } })
    $BtnOpenData.Add_Click({ Open-Target $DataPath })
    $BtnCbs.Add_Click({ Open-Target (Join-Path $env:SystemRoot 'Logs\CBS\CBS.log') })

    # ------------------------- Minuteries -------------------------
    $script:InTick = $false
    $TaskTimer = New-Object System.Windows.Threading.DispatcherTimer
    $TaskTimer.Interval = [TimeSpan]::FromMilliseconds(300)
    $TaskTimer.Add_Tick({
        if ($script:InTick) { return }
        $script:InTick = $true
        try { Watch-Task } catch { Write-Log ('ERREUR : ' + $_.Exception.Message) } finally { $script:InTick = $false }
    })

    $MonTimer = New-Object System.Windows.Threading.DispatcherTimer
    $MonTimer.Interval = [TimeSpan]::FromSeconds(1)
    $script:TickCount = 0
    $MonTimer.Add_Tick({
        try { Update-Monitor } catch { }
        $TxtClock.Text = (Get-Date -Format 'dddd d MMMM · HH:mm')
        $script:TickCount++
        if ($script:TickCount % 60 -eq 0) { try { Update-Disks } catch { } }
        # analyse automatique toutes les heures (lecture seule)
        if ($ChkAutoScan.IsChecked -eq $true -and $script:LastScan -and ((Get-Date) - $script:LastScan).TotalMinutes -ge 60 -and -not $script:Task) { Start-Scan -Auto }
    })

    $Window.Add_Loaded({
        $TaskTimer.Start(); $MonTimer.Start()
        if ($ChkAutoScan.IsChecked -eq $true -or $CaptureDir) { Start-Scan -Auto }
        if ($ChkAutoUpd.IsChecked -eq $true -and -not $CaptureDir) { Start-UpdateScans }
    })

    if ($CaptureDir) {
        # Mode test : attend la fin de l'analyse, enregistre une image PNG par onglet, puis ferme (rien n'est modifié).
        $script:CaptureStart = Get-Date
        $script:CaptureTimer = New-Object System.Windows.Threading.DispatcherTimer
        $script:CaptureTimer.Interval = [TimeSpan]::FromSeconds(2)
        $script:CaptureTimer.Add_Tick({
            if (($script:Task -or $script:Queue.Count) -and ((Get-Date) - $script:CaptureStart).TotalSeconds -lt 240) { return }
            $script:CaptureTimer.Stop()
            try {
                if (-not (Test-Path -LiteralPath $CaptureDir)) { New-Item -ItemType Directory -Path $CaptureDir -Force | Out-Null }
                for ($i = 0; $i -lt $Tabs.Items.Count; $i++) {
                    $Tabs.SelectedIndex = $i
                    $Window.UpdateLayout()
                    $Window.Dispatcher.Invoke([Action] {}, [System.Windows.Threading.DispatcherPriority]::Background)
                    $root = $Window.Content
                    $rtb = [System.Windows.Media.Imaging.RenderTargetBitmap]::new([int]$root.ActualWidth, [int]$root.ActualHeight, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
                    $bg = New-Object System.Windows.Media.DrawingVisual
                    $dc = $bg.RenderOpen()
                    $dc.DrawRectangle($Window.Background, $null, [System.Windows.Rect]::new(0, 0, $root.ActualWidth, $root.ActualHeight))
                    $dc.Close()
                    $rtb.Render($bg); $rtb.Render($root)
                    $pngEnc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
                    $pngEnc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($rtb))
                    $fs = [IO.File]::Create((Join-Path $CaptureDir ('dashboard-{0}.png' -f $i)))
                    try { $pngEnc.Save($fs) } finally { $fs.Close() }
                }
                @($script:Results) | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $CaptureDir 'analyse.json') -Encoding UTF8
            } catch { Write-Log ('Capture : ' + $_.Exception.Message) }
            $Window.Close()
        })
        $Window.Add_ContentRendered({ $script:CaptureTimer.Start() })
    }

    $Window.Add_Closing({
        param($src, $e)
        if ($script:Task -and $script:Task.Def.Modal -and -not $CaptureDir) {
            if (-not (Confirm-Action "Une réparation ou une installation est en cours.`nLa fermer maintenant peut laisser Windows dans un état incomplet.`n`nFermer quand même ?" 'Warning')) { $e.Cancel = $true }
        }
    })
    $Window.Add_Closed({
        $TaskTimer.Stop(); $MonTimer.Stop()
        $script:Sync.Run = $false
        try { [void]$MonPS.EndInvoke($MonHandle) } catch { }
        try { $MonPS.Dispose(); $MonRunspace.Dispose() } catch { }
        if ($script:Task) { try { $script:Task.Ps.Stop(); $script:Task.Ps.Dispose(); $script:Task.Rs.Dispose() } catch { } }
    })

    # ------------------------- Démarrage -------------------------
    $script:TxtLog = $TxtLog
    $TxtVersion.Text = 'Version ' + $AppVersion
    $TxtDataPath.Text = 'Journal, historique et rapports : ' + $DataPath
    Write-Log ('{0} {1} démarré - Windows build {2}.' -f $AppName, $AppVersion, $Build)
    Build-Info
    Update-Disks
    Build-Tools
    Update-HistoryChart
    Update-UpdCounts
    $TxtWgMsg.Text = 'Cliquez sur « Rechercher » pour vérifier vos logiciels.'
    $TxtWuMsg.Text = 'Cliquez sur « Rechercher » pour vérifier Windows Update.'
    $TxtClock.Text = (Get-Date -Format 'dddd d MMMM · HH:mm')
    if (-not $IsWin11) { $TxtSubtitle.Text = 'Surveillance, diagnostic et réparation de Windows (conçu pour Windows 11, compatible Windows 10)' }

    [void]$Window.ShowDialog()
} catch {
    Write-Log ('Erreur inattendue : ' + $_.Exception.Message)
    [void][System.Windows.MessageBox]::Show("Erreur inattendue :`n" + $_.Exception.Message + "`n`nJournal : " + $LogFile, $AppName, 'OK', 'Error')
}
