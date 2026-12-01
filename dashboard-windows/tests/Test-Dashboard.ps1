<#
    Tests automatiques du Dashboard PC.
    À lancer en administrateur (Windows PowerShell 5.1) :
        powershell -NoProfile -ExecutionPolicy Bypass -STA -File tests\Test-Dashboard.ps1
    L'analyse complète est lancée (lecture seule). Seule réparation exécutée : vider le cache DNS (sans risque).
#>
$ErrorActionPreference = 'Stop'
$Script = (Resolve-Path (Join-Path $PSScriptRoot '..\DashboardPC.ps1')).Path
$script:Fail = 0

function Check([string]$Name, [scriptblock]$Body) {
    try {
        $r = & $Body
        if ($r -is [bool] -and -not $r) { throw 'résultat inattendu' }
        Write-Host "[OK]     $Name"
    } catch {
        $script:Fail++
        Write-Host "[ÉCHEC]  $Name : $($_.Exception.Message)" -ForegroundColor Red
    }
}

# 1. Syntaxe et encodage --------------------------------------------------------------------
$tokens = $null; $parseErrors = $null
[void][System.Management.Automation.Language.Parser]::ParseFile($Script, [ref]$tokens, [ref]$parseErrors)
Check 'Syntaxe PowerShell' {
    if ($parseErrors.Count) { throw (($parseErrors | ForEach-Object { 'ligne {0} : {1}' -f $_.Extent.StartLineNumber, $_.Message }) -join ' | ') }
    $true
}
Check 'Encodage UTF-8 avec BOM et fins de ligne Windows' {
    $b = [IO.File]::ReadAllBytes($Script)
    $t = [IO.File]::ReadAllText($Script)
    ($b[0] -eq 0xEF) -and ($b[1] -eq 0xBB) -and ($b[2] -eq 0xBF) -and ($t -notmatch "[^`r]`n")
}
if ($parseErrors.Count) { exit 1 }

# 2. Chargement en mode test -----------------------------------------------------------------
$TestData = Join-Path $env:TEMP ('dashboard-test-' + [guid]::NewGuid().ToString('N'))
. $Script -TestMode -DataPath $TestData
Write-Host "Windows build $Build - $(@($Checks).Count) vérifications, $(@($Fixes.Keys).Count) réparations"

Check 'Catalogue des vérifications' { @($Checks).Count -ge 18 }
Check 'Identifiants uniques' { @($Checks | ForEach-Object { $_.Id } | Select-Object -Unique).Count -eq @($Checks).Count }
Check 'Catégories et titres' {
    foreach ($c in $Checks) {
        if ($Categories -notcontains $c.Cat) { throw "catégorie inconnue : $($c.Id)" }
        if (-not $c.Title -or -not $c.Test) { throw "vérification incomplète : $($c.Id)" }
    }
    $true
}
Check 'Chaque réparation citée existe' {
    foreach ($c in $Checks) {
        foreach ($m in [regex]::Matches($c.Test.ToString(), "@\(\s*'[a-z]+'(\s*,\s*'[a-z]+')*\s*\)")) {
            foreach ($id in [regex]::Matches($m.Value, "'([a-z]+)'")) {
                if (-not $Fixes.Contains($id.Groups[1].Value)) { throw "$($c.Id) -> réparation inconnue « $($id.Groups[1].Value) »" }
            }
        }
    }
    $true
}
Check 'Réparations complètes (titre, actions affichées, durée)' {
    foreach ($id in $Fixes.Keys) {
        $f = $Fixes[$id]
        if (-not $f.Title) { throw "titre manquant : $id" }
        if (-not $f.Run -and -not $f.Ui) { throw "ni script ni action : $id" }
        if ($f.Run -and (-not @($f.Actions).Count -or -not $f.Minutes)) { throw "actions ou durée manquantes : $id" }
        if ($f.Ui -and $f.Ui -notin 'open', 'tab', 'restart') { throw "action inconnue : $id" }
    }
    $true
}
Check 'Score de santé' {
    $mk = { param($l) [pscustomobject]@{ Level = $l } }
    ((Get-HealthScore @()) -eq 100) -and
    ((Get-HealthScore @((& $mk 'ok'), (& $mk 'na'))) -eq 100) -and
    ((Get-HealthScore @((& $mk 'crit'), (& $mk 'warn'), (& $mk 'info'))) -eq 72) -and
    ((Get-HealthScore @(1..10 | ForEach-Object { & $mk 'crit' })) -eq 0)
}
Check 'Lecture des lignes (animations, couleurs)' {
    $esc = [char]27
    $l = @(Split-OutputLines @("abc`r`ndef", "  - \ | 50%`r[====] 100%", "$esc[32mvert$esc[0m"))
    ($l[0] -eq 'abc') -and ($l[1] -eq 'def') -and ($l[2] -eq '[====] 100%') -and ($l[3] -eq 'vert')
}
Check 'Lecture du tableau winget (français)' {
    $sample = @(
        'Nom                       ID                      Version     Disponible  Source',
        '---------------------------------------------------------------------------------',
        'Mozilla Firefox (x64 fr)  Mozilla.Firefox         131.0       132.0.1     winget',
        '7-Zip 23.01 (x64)         7zip.7zip               23.01       24.08       winget',
        '2 mises à niveau disponibles.')
    $r = ConvertFrom-WingetTable $sample
    ($r.Count -eq 2) -and ($r[0].Id -eq 'Mozilla.Firefox') -and ($r[1].Available -eq '24.08') -and ($r[0].Source -eq 'winget')
}
Check 'Lecture du tableau winget (aucune mise à jour)' { $null -eq (ConvertFrom-WingetTable @('Aucune mise à jour disponible.')) }
Check 'Tailles lisibles' { ((Format-Size 1536MB) -eq '1,5 Go') -and ((Format-Size 10MB) -eq '10 Mo') }

# 3. Analyse complète (lecture seule) ----------------------------------------------------------
$Sync = [hashtable]::Synchronized(@{ Status = ''; Status2 = ''; Progress = 0; Lines = [System.Collections.ArrayList]::Synchronized((New-Object System.Collections.ArrayList)) })
$sw = [Diagnostics.Stopwatch]::StartNew()
$Results = @(Invoke-Scan)
$sw.Stop()
$Results | Format-Table Level, Cat, Title, @{ n = 'Detail'; e = { if ($_.Detail.Length -gt 90) { $_.Detail.Substring(0, 87) + '...' } else { $_.Detail } } } -AutoSize | Out-String -Width 220 | Write-Host
Check ('Analyse complète en {0:0.0} s' -f $sw.Elapsed.TotalSeconds) { $Results.Count -eq @($Checks).Count -and $sw.Elapsed.TotalSeconds -lt 240 }
Check 'Résultats valides' {
    foreach ($r in $Results) {
        if ($r.Level -notin 'ok', 'info', 'warn', 'crit', 'na') { throw "niveau inconnu : $($r.Id) = $($r.Level)" }
        if (-not $r.Detail) { throw "détail vide : $($r.Id)" }
        foreach ($f in $r.Fixes) { if (-not $Fixes.Contains($f)) { throw "réparation inconnue : $($r.Id) -> $f" } }
    }
    $true
}
Check 'Aucune vérification en erreur interne' {
    $bad = @($Results | Where-Object { $_.Detail -like 'Vérification impossible*' })
    if ($bad.Count) { throw (($bad | ForEach-Object { "$($_.Id) : $($_.Detail)" }) -join ' | ') }
    $true
}
Check 'Score calculé' { $s = Get-HealthScore $Results; Write-Host "         score : $s/100"; $s -ge 0 -and $s -le 100 }
Check 'Journal de l''analyse' { $Sync.Lines.Count -ge @($Checks).Count }

# 4. Même analyse dans une tâche d'arrière-plan, comme dans la fenêtre --------------------------
Check 'Analyse en arrière-plan (runspace)' {
    $s2 = [hashtable]::Synchronized(@{ Status = ''; Status2 = ''; Progress = -1; Lines = [System.Collections.ArrayList]::Synchronized((New-Object System.Collections.ArrayList)) })
    $rs = [runspacefactory]::CreateRunspace(); $rs.Open()
    $rs.SessionStateProxy.SetVariable('Sync', $s2)
    $rs.SessionStateProxy.SetVariable('TaskArgs', $null)
    $rs.SessionStateProxy.SetVariable('Build', $Build)
    $ps = [powershell]::Create(); $ps.Runspace = $rs
    [void]$ps.AddScript($DiagLibrary.ToString() + "`r`n" + 'Invoke-Scan')
    $h = $ps.BeginInvoke()
    if (-not $h.AsyncWaitHandle.WaitOne(300000)) { throw 'délai dépassé' }
    $out = @($ps.EndInvoke($h) | Where-Object { $_.PSObject.Properties['Level'] })
    $ps.Dispose(); $rs.Dispose()
    if ($out.Count -ne @($Checks).Count) { throw "$($out.Count) résultats au lieu de $(@($Checks).Count)" }
    [double]$s2.Progress -eq 1
}

# 5. Réparation sans risque, exécutée réellement ----------------------------------------------
Check 'Réparation : vider le cache DNS' {
    $r = Invoke-Fix 'flushdns' $null
    Write-Host "         $($r.Message)"
    $r.Ok
}

# 6. Interface -----------------------------------------------------------------------------------
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
Check 'Interface XAML' {
    $w = [Windows.Markup.XamlReader]::Load((New-Object System.Xml.XmlNodeReader ([xml]$XamlText)))
    $w.Measure([System.Windows.Size]::new(1240, 840)); $w.Arrange([System.Windows.Rect]::new(0, 0, 1240, 840)); $w.UpdateLayout()
    foreach ($n in 'ArcScore', 'CvLive', 'DiagPanel', 'ToolsPanel', 'WgPanel', 'WuPanel', 'BtnFixSel', 'Overlay', 'HistPanel') {
        if ($null -eq $w.FindName($n)) { throw "élément manquant : $n" }
    }
    $true
}

Remove-Item -LiteralPath $TestData -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ''
if ($script:Fail) { Write-Host "$($script:Fail) test(s) en échec" -ForegroundColor Red; exit 1 }
Write-Host 'Tous les tests sont passés.' -ForegroundColor Green
exit 0
