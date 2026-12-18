# One command for the whole test loop:
#
#   build -> run the rig -> deploy -> check the DLL landed -> open two windows
#   that connect on their own -> wait -> gather both logs and both reports
#   into one folder.
#
# Run from Git Bash:   powershell -ExecutionPolicy Bypass -File tools/dev.ps1
# or double-click      tools\dev.bat
#
#   -NoBuild     skip the build, just relaunch the windows
#   -NoLaunch    build and deploy only
#   -NoWait      don't wait for the windows to close (no bundle)
#   -Windows N   how many windows (default 2)
#   -GameDir     if your Steam library isn't the default one

param(
    [switch] $NoBuild,
    [switch] $NoLaunch,
    [switch] $NoWait,
    [int]    $Windows = 2,
    [string] $GameDir = ""
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)

function Say($msg)  { Write-Host "  $msg" }
function Head($msg) { Write-Host ""; Write-Host "== $msg" -ForegroundColor Cyan }
function Fail($msg) { Write-Host ""; Write-Host "!! $msg" -ForegroundColor Red; exit 1 }

# ---------------------------------------------------------------- find things

function Find-GameFolder {
    $steam = (Get-ItemProperty "HKCU:\Software\Valve\Steam" -ErrorAction SilentlyContinue).SteamPath
    $libs = @()
    if ($steam) {
        $libs += $steam
        $vdf = Join-Path $steam "steamapps\libraryfolders.vdf"
        if (Test-Path $vdf) {
            Select-String -Path $vdf -Pattern '"path"\s+"(.+?)"' -AllMatches | ForEach-Object {
                $_.Matches | ForEach-Object { $libs += $_.Groups[1].Value -replace '\\\\', '\' }
            }
        }
    }
    $libs += "C:\Program Files (x86)\Steam"
    foreach ($lib in $libs) {
        $p = Join-Path $lib "steamapps\common\TheCoinGame"
        if (Test-Path (Join-Path $p "TheCoinGame.exe")) { return $p }
    }
    return $null
}

function Find-Dotnet {
    $c = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($c) { return $c.Source }
    foreach ($p in @("$env:ProgramFiles\dotnet\dotnet.exe", "$env:USERPROFILE\.dotnet\dotnet.exe")) {
        if (Test-Path $p) { return $p }
    }
    return $null
}

if (-not $GameDir) { $GameDir = Find-GameFolder }
if (-not $GameDir) { Fail "Couldn't find TheCoinGame. Pass -GameDir 'D:\...\TheCoinGame'." }
$Exe     = Join-Path $GameDir "TheCoinGame.exe"
$Mods    = Join-Path $GameDir "Mods\TcgMultiplayer.dll"
$LocalDir = Join-Path $GameDir "TcgMultiplayer_LocalTest"
$Reports = Join-Path $GameDir "TcgMultiplayer_Reports"

$verLine = Select-String -Path (Join-Path $Root "TcgMultiplayer\Plugin.cs") -Pattern 'Version\s*=\s*"([0-9.]+)"' | Select-Object -First 1
$Version = if ($verLine) { $verLine.Matches[0].Groups[1].Value } else { "?" }
Say "game:    $GameDir"
Say "version: $Version"

# ---------------------------------------------------- close windows left open
#
# The DLL is loaded at startup, so a window left open keeps running the old
# build. Ask them to close rather than killing them: window 1 has the real save.

$running = @(Get-Process TheCoinGame -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    Head "Closing $($running.Count) game window(s) left open"
    $running | ForEach-Object { [void]$_.CloseMainWindow() }
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Process TheCoinGame -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    if (Get-Process TheCoinGame -ErrorAction SilentlyContinue) {
        Fail "A game window is still open. Close it yourself (it may have the real save) and run this again."
    }
}

# ---------------------------------------------------------------- build + rig

if (-not $NoBuild) {
    $dotnet = Find-Dotnet
    if (-not $dotnet) { Fail "No dotnet SDK found. Install the .NET 8 SDK: winget install Microsoft.DotNet.SDK.8" }

    $libs = Join-Path $Root "TcgMultiplayer\libs"
    $managed = Join-Path $GameDir "TheCoinGame_Data\Managed"
    foreach ($n in @("com.rlabrecque.steamworks.net","PlayMaker","UnityEngine","UnityEngine.CoreModule",
                     "UnityEngine.AnimationModule","UnityEngine.PhysicsModule","UnityEngine.IMGUIModule",
                     "UnityEngine.InputLegacyModule")) {
        $dst = Join-Path $libs "$n.dll"
        if (-not (Test-Path $dst)) {
            $src = Join-Path $managed "$n.dll"
            if (Test-Path $src) { Copy-Item $src $dst; Say "copied $n.dll into libs" }
        }
    }

    Head "Rig"
    $rig = & $dotnet run -c Release --project (Join-Path $Root "TcgRig")
    $rigExit = $LASTEXITCODE
    $rig | Where-Object { $_ -match 'FAIL|passed' } | ForEach-Object { Say $_.Trim() }
    if ($rigExit -ne 0) { $rig | Select-Object -Last 20 | ForEach-Object { Say $_ }; Fail "The rig failed. Not deploying." }

    Head "Build + deploy"
    & $dotnet build (Join-Path $Root "TcgMultiplayer") -c Release -nologo -v q "-p:TcgGameDir=$GameDir"
    if ($LASTEXITCODE -ne 0) { Fail "Build failed." }

    $built = Join-Path $Root "TcgMultiplayer\bin\Release\TcgMultiplayer.dll"
    if (-not (Test-Path $Mods)) { Fail "Build said OK but nothing landed at $Mods" }
    $a = (Get-FileHash $built -Algorithm MD5).Hash
    $b = (Get-FileHash $Mods  -Algorithm MD5).Hash
    if ($a -ne $b) { Fail "The DLL in Mods isn't the one just built ($b vs $a)." }
    Say "deployed and checked ($($a.Substring(0,8)))"
}

if ($NoLaunch) { exit 0 }

# ------------------------------------------------- local test mode prerequisites

Head "Local test setup"
$boot = Join-Path $GameDir "TheCoinGame_Data\boot.config"
if (Test-Path $boot) {
    $lines = Get-Content $boot
    $kept  = $lines | Where-Object { $_ -notmatch '^\s*single-instance' }
    if ($kept.Count -ne $lines.Count) {
        if (-not (Test-Path "$boot.tcgmp-backup")) { Copy-Item $boot "$boot.tcgmp-backup" }
        Set-Content -Path $boot -Value $kept -Encoding ASCII
        Say "took the single-instance line out of boot.config (backup beside it)"
    } else { Say "boot.config ok" }
}
$appid = Join-Path $GameDir "steam_appid.txt"
if (-not (Test-Path $appid)) { Set-Content -Path $appid -Value "598980" -Encoding ASCII; Say "wrote steam_appid.txt" }
else { Say "steam_appid.txt ok" }
if (-not (Get-Process steam -ErrorAction SilentlyContinue)) { Fail "Steam isn't running. Start it and run this again." }

# Last run's logs go aside so nothing from it can be mistaken for this one.
New-Item -ItemType Directory -Force -Path $LocalDir | Out-Null
$prev = Join-Path $LocalDir "previous"
New-Item -ItemType Directory -Force -Path $prev | Out-Null
Get-ChildItem $LocalDir -Filter "log_window*.txt" -ErrorAction SilentlyContinue | Move-Item -Destination $prev -Force

# ------------------------------------------------------------------- launch

Head "Launching $Windows windows"
$started = Get-Date
$procs = @()
for ($i = 1; $i -le $Windows; $i++) {
    $procs += Start-Process -FilePath $Exe -WorkingDirectory $GameDir -ArgumentList "--tcgmp-lan","--tcgmp-auto","--tcgmp-console" -PassThru
    Say "window $i (pid $($procs[-1].Id))"
    if ($i -lt $Windows) {
        # Window 1 has to bind the host port first.
        $log1 = Join-Path $LocalDir "log_window$i.txt"
        $deadline = (Get-Date).AddSeconds(30)
        while (-not (Test-Path $log1) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    }
}
Say "Pick a character in each window. They connect on their own once you're in the world."

if ($NoWait) { exit 0 }

Say "Waiting for the windows to close..."
$procs | ForEach-Object { $_.WaitForExit() }

# ------------------------------------------------------------------- bundle

Head "Collecting"
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$out = Join-Path $Root "dist\testruns\$stamp-$Version"
New-Item -ItemType Directory -Force -Path $out | Out-Null

Get-ChildItem $LocalDir -Filter "log_window*.txt" -ErrorAction SilentlyContinue | Copy-Item -Destination $out
$vf = Join-Path $LocalDir "data_tcgmp_version.txt"
if (Test-Path $vf) { Copy-Item $vf $out }
if (Test-Path $Reports) {
    Get-ChildItem $Reports -File | Where-Object { $_.LastWriteTime -ge $started } | Copy-Item -Destination $out
}
$ml = Join-Path $GameDir "MelonLoader\Latest.log"
if (Test-Path $ml) { Copy-Item $ml (Join-Path $out "MelonLoader-Latest.log") }

foreach ($f in Get-ChildItem $out -Filter "log_window*.txt") {
    $warn = @(Select-String -Path $f.FullName -Pattern "WARN").Count
    $exc  = @(Select-String -Path $f.FullName -Pattern "Exception").Count
    Say ("{0}: {1} warnings, {2} exceptions" -f $f.Name, $warn, $exc)
}
Say "everything from this run: $out"
