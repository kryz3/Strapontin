# Copie d'essai de l'app sur la CI : une petite bibliothèque (vidéo de test copiée sous des noms de vrais titres),
# un dossier de données à part (STRAPONTIN_HOME), puis le parcours de ci/essai-ui.txt avec ses captures d'écran.
# Ne touche jamais aux données d'un utilisateur ; aucune clé n'est écrite sur le disque.
param([string]$Video = "$env:RUNNER_TEMP/test.mkv", [string]$Exe = "dist/Strapontin/Strapontin.exe")
$ErrorActionPreference = 'Stop'
$home_ = Join-Path $env:RUNNER_TEMP "essai-home"
$lib = Join-Path $env:RUNNER_TEMP "essai-lib"
Remove-Item -Recurse -Force $home_, $lib -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force "$lib/Films", "$lib/Séries/The Bear/Saison 1", $home_ | Out-Null
foreach ($n in "Dune.2021.MULTi.2160p.HDR.mkv", "Oppenheimer.2023.1080p.mkv", "Le.Fabuleux.Destin.d.Amelie.Poulain.2001.1080p.mkv", "Film.Introuvable.Zqxw.2019.mkv") {
  Copy-Item $Video "$lib/Films/$n"
}
foreach ($n in "The.Bear.S01E01.1080p.mkv", "The.Bear.S01E02.1080p.mkv", "The.Bear.S01E03.1080p.mkv") { Copy-Item $Video "$lib/Séries/The Bear/Saison 1/$n" }
@{ folders = @("$lib/Films", "$lib/Séries") } | ConvertTo-Json | Set-Content -Encoding utf8 "$home_/settings.json"
@{ welcomeDone = $true } | ConvertTo-Json | Set-Content -Encoding utf8 "$home_/defaults.json"
New-Item -ItemType Directory -Force captures | Out-Null
Write-Host "settings.json avant :"; Get-Content "$home_/settings.json"

$env:STRAPONTIN_HOME = $home_
$env:STRAPONTIN_ESSAI = "1"
$env:STRAPONTIN_ESSAI_RENDU = "1"
$out = Join-Path $env:RUNNER_TEMP essai-ui.txt
$p = Start-Process $Exe -ArgumentList '--essai', (Resolve-Path ci/essai-ui.txt) -PassThru -RedirectStandardOutput $out
if (-not $p.WaitForExit(300000)) { $p.Kill(); Write-Host "::warning::la copie d'essai ne s'est pas arrêtée à temps" }
Get-Content $out -ErrorAction SilentlyContinue
Get-Content "$home_/Logs/essai.log" -ErrorAction SilentlyContinue | Select-Object -First 60; "…"; Get-Content "$home_/Logs/essai.log" -ErrorAction SilentlyContinue | Select-Object -Last 60
if (Test-Path "$home_/Logs/crash.log") { Write-Host "crash.log :"; Get-Content "$home_/Logs/crash.log" }
# arrêt brutal (exception native, non rattrapable) : ce qu'en dit le journal d'événements de Windows
if ($p.ExitCode -ne 0) {
  Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-10) } -ErrorAction SilentlyContinue |
    Where-Object { $_.Message -match 'Strapontin' } | Select-Object -First 4 | ForEach-Object { "--- $($_.ProviderName) $($_.Id)"; $_.Message }
}
Write-Host "code de sortie : $($p.ExitCode)"
