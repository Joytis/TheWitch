<#
.SYNOPSIS
    Multiplayer soak test: N local instances (1 fastmp host + N-1 clients) play one Standard run
    together, each driven by the BirdDebug multiplayer bot (-bird-mpsoak), then the logs are skimmed.

.DESCRIPTION
    Every instance runs headless with its own Godot log (--log-file) and its own bot log, so the
    instances no longer clobber the shared godot.log. The host waits for the whole party before
    readying; the run seed comes from the host. Runs are never saved (all instances share one user
    folder).

    Outputs in <OutDir>/<seed>/:
        p<i>-<role>.godot.log   full engine/mod log of instance i (role = host / c<clientId>)
        p<i>-<role>.bot.log     the bot's own log (AutoSlay log format, [MpSoak] lines)
        summary.json            per instance: exit code, bot verdict, last floor, deduped [ERROR]s,
                                state-divergence count; plus the party verdict

    State divergence (the game's checksum tracker: "State divergence detected!" on the host,
    "State divergence message received" on the client) is the main desync signal. It is reported
    per instance and fails the soak.

    Exit code 0 = every instance reached the game over screen, no divergence, no unfiltered errors.

.EXAMPLE
    ./tools/mp-soak.ps1 -Branch public -Build publish                       # 4 Witches
    ./tools/mp-soak.ps1 -Party Mixed                                        # random roster, >= 1 Witch
    ./tools/mp-soak.ps1 -Players 4 -Characters Witch,Ironclad,Silent,Witch  # explicit party
    ./tools/mp-soak.ps1 -Players 2 -Seed ABC1234 -Windowed                  # watch it play
    ./tools/mp-soak.ps1 -Players 2 -Characters Witch,Ironclad -HandShots    # treasure-room hand screenshots, side by side
#>
param(
    [ValidateSet('Witch','Augur')]
    [string]$Character = 'Witch',         # character MOD under test (-bird-character); default pick for every seat
    [ValidateRange(2, 4)]
    [int]$Players = 4,
    [ValidateSet('AllWitches','Mixed')]
    [string]$Party = 'AllWitches',        # AllWitches = every seat the -Character; Mixed = random roster, at least one -Character seat
    [string[]]$Characters = @(),          # explicit per-seat picks (type names, e.g. Ironclad); overrides -Party
    [string]$OutDir = '',
    [string]$Seed = '',
    [ValidateSet('','public','beta')]
    [string]$Branch = 'public',
    [ValidateSet('none','build','publish')]
    [string]$Build = 'none',
    [int]$Minutes = 90,                   # bot run cap per instance
    [switch]$NoGod,                       # drop -bird-mpsoak-god (lockstep survival buffs)
    [switch]$Windowed,                    # debugging aid: real windows instead of --headless
    [string]$StartRoom = '',              # -bird-mpsoak-start-room: the host jumps the party into this RoomType at run start
    [switch]$HandShots                    # treasure-room hand check: windowed, starts in Treasure, screenshots every hand
                                          # texture into <OutDir>/<seed>/handshots/ (-bird-handshots), stops after the room
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'characters.ps1')
$repoRoot = Split-Path $PSScriptRoot -Parent
$Char = Get-BirdCharacter $Character
if ($HandShots) { $Windowed = $true; if (-not $StartRoom) { $StartRoom = 'Treasure' } }   # screenshots need a rendered window

if (-not $Seed) {
    $alphabet = 'ABCDEFGHIJKLMNPQRSTUVWXYZ123456789'.ToCharArray()
    $Seed = -join (1..7 | ForEach-Object { $alphabet[(Get-Random -Maximum $alphabet.Length)] })
}
if (-not $OutDir) { $OutDir = Join-Path $env:TEMP 'mp-soak' }

# --- Party ------------------------------------------------------------------
# Mixed: each seat a random character from the base roster + the mod character, then one random seat
# forced to the mod character if none rolled it. Seeded from the run seed, so a seed replays its party.
if ($Characters.Count -eq 0 -and $Party -eq 'Mixed') {
    $roster = @('Ironclad', 'Silent', 'Defect', 'Necrobinder', 'Regent', $Char.Key)   # on both game branches
    $hash = 17
    foreach ($ch in $Seed.ToCharArray()) { $hash = ($hash * 31 + [int]$ch) % 2147483647 }
    $rand = [System.Random]::new([int]$hash)
    $Characters = @(for ($i = 0; $i -lt $Players; $i++) { $roster[$rand.Next($roster.Count)] })
    if ($Characters -notcontains $Char.Key) { $Characters[$rand.Next($Players)] = $Char.Key }
}
if ($Characters.Count -gt 0) { Write-Host "[mp-soak] party: $($Characters -join ', ')" }
$runDir = Join-Path $OutDir $Seed
New-Item -ItemType Directory -Force $runDir | Out-Null
$runDir = (Resolve-Path $runDir).Path

# --- Build -----------------------------------------------------------------
$branchProps = @()
if ($Branch) { $branchProps = @("-p:Sts2Branch=$Branch") }
if ($Build -ne 'none') {
    & dotnet $Build (Join-Path $repoRoot $Char.Csproj) @branchProps
    if ($LASTEXITCODE -ne 0) { throw "dotnet $Build $($Char.Csproj) failed" }
}
# BirdDebug (dll only) always: it owns the bot, and a plain build deploys it into the target install.
& dotnet build (Join-Path $repoRoot $BirdDebugCsproj) @branchProps
if ($LASTEXITCODE -ne 0) { throw "dotnet build BirdDebug failed" }

# --- Game install ----------------------------------------------------------
if ($Branch) {
    $gameDir = Get-Sts2BranchPath $Branch
} else {
    $gameDir = $null
    try {
        $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -Name SteamPath -ErrorAction Stop).SteamPath
        $gameDir = Join-Path $steam 'steamapps\common\Slay the Spire 2'
    } catch {}
    if (-not $gameDir -or -not (Test-Path (Join-Path $gameDir 'SlayTheSpire2.exe'))) {
        $gameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2'
    }
}
$exe = Join-Path $gameDir 'SlayTheSpire2.exe'
if (-not (Test-Path $exe)) { throw "Game not found: $exe" }
$appId = Join-Path $gameDir 'steam_appid.txt'
if (-not (Test-Path $appId)) { Set-Content -Path $appId -Value '2868840' -NoNewline -Encoding ascii }

$instances = @()
# --- Protect the player's own run saves --------------------------------------
# Every instance reads the real profile. A build older than the save (public game, save written by the
# beta game) "preserves" current_run.save as current_run.<ts>.FUT.corrupt on startup, which takes the
# player's run in progress away (seen 2026-12-01). Copy every run save aside now and put the exact
# files back once the party is gone.
$saveRoot = Join-Path $env:APPDATA 'SlayTheSpire2\steam'
$saveBackup = Join-Path $runDir 'run-save-backup'
$protected = @()
if (Test-Path $saveRoot) {
    $protected = @(Get-ChildItem $saveRoot -Recurse -File -Include 'current_run.save', 'current_run.save.backup', 'current_run_mp.save', 'current_run_mp.save.backup' -ErrorAction SilentlyContinue)
}
foreach ($f in $protected) {
    $rel = $f.FullName.Substring($saveRoot.Length).TrimStart([char]92)
    $dest = Join-Path $saveBackup $rel
    New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
    Copy-Item $f.FullName $dest -Force
}
if ($protected.Count) { Write-Host "[mp-soak] backed up $($protected.Count) run save file(s); restored after the run" }
function Restore-RunSaves {
    foreach ($f in $protected) {
        $rel = $f.FullName.Substring($saveRoot.Length).TrimStart([char]92)
        $src = Join-Path $saveBackup $rel
        if (Test-Path $src) { Copy-Item $src $f.FullName -Force }
    }
}

try {
# --- Launch the party ------------------------------------------------------
$env:STS2_DEV_SKIP = '1'   # skip intro logo / timeline prompt (inherited by the instances)
for ($i = 0; $i -lt $Players; $i++) {
    $isHost = $i -eq 0
    $cid = 1000 + $i - 1
    $role = if ($isHost) { 'host' } else { "c$cid" }
    $stem = Join-Path $runDir ("p{0}-{1}" -f $i, $role)
    $pick = if ($i -lt $Characters.Count -and $Characters[$i]) { $Characters[$i] } else { '' }

    $gameArgs = @()
    if (-not $Windowed) { $gameArgs += '--headless' }
    elseif (Test-BirdAgentLaunch) { $gameArgs += '-bird-mute'; $env:STS2_DEV_WINDOWED = '1' }
    $gameArgs += @('--log-file', "`"$stem.godot.log`"")
    $gameArgs += @("-bird-character=$($Char.Key)", '-bird-mpsoak', "-bird-mpsoak-players=$Players",
                   "-bird-mpsoak-log=`"$stem.bot.log`"", "-bird-mpsoak-minutes=$Minutes", "-seed=$Seed")
    if ($pick) { $gameArgs += "-bird-mpsoak-character=$pick" }
    if ($StartRoom) { $gameArgs += "-bird-mpsoak-start-room=$StartRoom" }
    if ($HandShots) { $gameArgs += @("-bird-handshots=`"$(Join-Path $runDir 'handshots')`"", '-bird-mpsoak-stop-after-start-room') }
    if (-not $NoGod) { $gameArgs += '-bird-mpsoak-god' }
    if ($isHost) { $gameArgs += @('-fastmp', 'host_standard') }
    else { $gameArgs += @('-fastmp', 'join', '-clientId', "$cid") }

    Write-Host ("[mp-soak] p{0} {1,-6} {2}" -f $i, $role, $(if ($pick) { $pick } else { $Char.Key }))
    $proc = Start-Process -FilePath $exe -WorkingDirectory $gameDir -ArgumentList $gameArgs -PassThru
    $instances += [pscustomobject]@{ Index = $i; Role = $role; Pick = $(if ($pick) { $pick } else { $Char.Key }); Stem = $stem; Proc = $proc }
    # Host must be listening before the clients' ENet connect; clients stagger a little.
    Start-Sleep -Milliseconds $(if ($isHost) { 6000 } else { 1500 })
}

# --- Wait --------------------------------------------------------------------
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$deadline = [TimeSpan]::FromMinutes($Minutes + 10)
Write-Host "[mp-soak] seed=$Seed, waiting for $Players instance(s) (cap $($deadline.TotalMinutes) min) -> $runDir"
# Once any seat quits, the rest of the party can only stall (or play on alone): give them a grace
# period to log their own verdict, then stop them.
$grace = [TimeSpan]::FromSeconds(90)
$firstExit = $null
while (@($instances | Where-Object { -not $_.Proc.HasExited }).Count -gt 0) {
    if ($null -eq $firstExit -and @($instances | Where-Object { $_.Proc.HasExited }).Count -gt 0) {
        $firstExit = $sw.Elapsed
    }
    $why = if ($sw.Elapsed -gt $deadline) { 'cap reached' }
           elseif ($null -ne $firstExit -and $sw.Elapsed - $firstExit -gt $grace) { 'a seat left the party' }
           else { $null }
    if ($why) {
        Write-Warning "[mp-soak] $why; stopping the remaining instance(s)"
        $instances | Where-Object { -not $_.Proc.HasExited } | ForEach-Object { $_.Proc.Kill() }
        break
    }
    Start-Sleep -Seconds 5
}
foreach ($inst in $instances) { $null = $inst.Proc.WaitForExit(10000) }
}
finally {
    # Also on Ctrl+C / script failure: never leave the player without their run.
    $instances | Where-Object { $_.Proc -and -not $_.Proc.HasExited } | ForEach-Object { $_.Proc.Kill() }
    Start-Sleep -Seconds 2
    Restore-RunSaves
    if ($protected.Count) { Write-Host "[mp-soak] restored $($protected.Count) run save file(s)" }
}
$sw.Stop()

# --- Skim ----------------------------------------------------------------------
# Same noise filter as autoslay-run.ps1 (engine teardown / headless-renderer chatter, not mod logic).
$noise = @(
    'RID allocations of type', 'resources still in use at exit', 'ObjectDB instances leaked', 'FMOD', 'Sentry',
    'Parameter "t" is null', 'Parameter "texture" is null', 'Invalid Task ID', 'Attempting to initialize the wrong RID',
    'Parameter "mem" is null', 'Parameter "material" is null', 'InvalidOperationException: Handle is not initialized',
    'Expected BoundObject to be a SpineSprite', 'but its creature node doesn''t exist',
    'were never freed',      # windowed (-Windowed / -HandShots) renderer teardown: shaders never freed at exit
    'Error deleting path',     # all instances share one save folder...
    'Failed to save progress', # ...and race on progress.save.tmp
    # The player's own run save written by a newer game build (beta save, public soak): the game
    # renames it on startup; the script restores it afterwards. Profile state, not mod logic.
    'Failed to load run save: status=FutureVersion', 'is newer than current version', 'Corrupt save detected (FutureVersion)'
)
# Regex noise: a card play / targeted potion whose target died or left (another seat killed it, a
# reviving boss) before the action ran is cancelled by the base game, which logs it as an [ERROR]. A
# cancelled card play with NO target id is kept: that one is a card whose TargetType changed while the
# play was queued (Incant, known + accepted).
$noiseRegex = @(
    'targetid: \d+ finished execution, but was in state Canceled',
    'UsePotionAction .* target: \d+ .*finished execution, but was in state Canceled'
)
function Get-Errors([string[]]$lines) {
    $found = @()
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $l = $lines[$i]
        if ($l -notmatch '^\[ERROR\]|^ERROR:') { continue }
        $skip = $false
        foreach ($n in $noise) { if ($l -like "*$n*") { $skip = $true; break } }
        foreach ($n in $noiseRegex) { if ($l -match $n) { $skip = $true; break } }
        if ($skip) { continue }
        $msg = $l -replace '^\[ERROR\]\s*|^ERROR:\s*', ''
        $frame = ''
        for ($j = $i + 1; $j -lt [Math]::Min($i + 6, $lines.Count); $j++) {
            if ($lines[$j] -match '^\s+at ') { $frame = $lines[$j].Trim(); break }
        }
        $found += [pscustomobject]@{ message = $msg; frame = $frame }
    }
    return @($found | Group-Object { "$($_.message)|$($_.frame)" } | ForEach-Object {
        [pscustomobject]@{ count = $_.Count; message = $_.Group[0].message; frame = $_.Group[0].frame }
    } | Sort-Object count -Descending)
}

$results = @()
foreach ($inst in $instances) {
    $godot = if (Test-Path "$($inst.Stem).godot.log") { [string[]](Get-Content "$($inst.Stem).godot.log") } else { @() }
    $bot = if (Test-Path "$($inst.Stem).bot.log") { [string[]](Get-Content "$($inst.Stem).bot.log") } else { @() }
    $verdict = ($bot | Where-Object { $_ -match '\[MpSoak\] RESULT' } | Select-Object -Last 1)
    $ok = [bool]($verdict -and $verdict -match 'RESULT ok')
    $divergence = @($godot | Where-Object { $_ -match 'State divergence (detected|message received)' }).Count
    $floor = ($bot | Where-Object { $_ -match 'Entering (\w+) room \(Act (\d+), Floor (\d+)\)' } |
              ForEach-Object { "A$($Matches[2])F$($Matches[3]) $($Matches[1])" } | Select-Object -Last 1)
    $errors = Get-Errors ($godot | Where-Object { $_ -notmatch '\[MpSoak\] RESULT' })
    $failure = $null
    if (-not $ok) {
        $idx = if ($bot.Count -gt 0) { [array]::FindIndex($bot, [Predicate[string]]{ param($x) $x -match 'RESULT failed' }) } else { -1 }
        $failure = if ($idx -ge 0) { ($bot[$idx..([Math]::Min($idx + 3, $bot.Count - 1))] -join "`n") } else { '(no bot verdict; instance died or was killed)' }
    }
    $lastActions = @($bot | Where-Object { $_ -match '\[MpSoak\]' -and $_ -notmatch 'RESULT' } | Select-Object -Last 8 | ForEach-Object { [string]$_ })
    $results += [ordered]@{
        index = $inst.Index; role = $inst.Role; character = $inst.Pick
        exitCode = $(if ($inst.Proc.HasExited) { $inst.Proc.ExitCode } else { -1 })
        ok = $ok; verdict = [string]$verdict; lastFloor = $floor; divergences = $divergence
        failure = $failure; lastActions = $lastActions; errors = $errors
        files = [ordered]@{ godot = "$($inst.Stem).godot.log"; bot = "$($inst.Stem).bot.log" }
    }
}

$partyOk = (@($results | Where-Object { -not $_.ok -or $_.divergences -gt 0 -or @($_.errors).Count -gt 0 }).Count -eq 0)
$summary = [ordered]@{
    seed = $Seed; branch = $Branch; players = $Players; party = $(if ($Characters.Count) { $Characters -join ',' } else { 'AllWitches' }); god = (-not $NoGod)
    minutes = [Math]::Round($sw.Elapsed.TotalMinutes, 1); ok = $partyOk; instances = $results
}
$summary | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 (Join-Path $runDir 'summary.json')

Write-Host ''
Write-Host "================ MP SOAK seed=$Seed ($([Math]::Round($sw.Elapsed.TotalMinutes, 1)) min) ================" -ForegroundColor Cyan
foreach ($r in $results) {
    $color = if ($r.ok -and $r.divergences -eq 0 -and @($r.errors).Count -eq 0) { 'Green' } else { 'Yellow' }
    Write-Host ("p{0} {1,-6} {2,-10} exit={3,-3} ok={4,-5} floor={5,-12} divergence={6} errors={7}" -f `
        $r.index, $r.role, $r.character, $r.exitCode, $r.ok, $r.lastFloor, $r.divergences, @($r.errors).Count) -ForegroundColor $color
    foreach ($e in $r.errors | Select-Object -First 6) {
        Write-Host ("      {0,4}x {1}" -f $e.count, ($e.message.Substring(0, [Math]::Min(180, $e.message.Length)))) -ForegroundColor Red
    }
    if ($r.failure) { Write-Host "      FAILURE: $($r.failure.Split("`n")[0])" -ForegroundColor Red }
}
Write-Host "summary: $(Join-Path $runDir 'summary.json')"
exit $(if ($partyOk) { 0 } else { 1 })
