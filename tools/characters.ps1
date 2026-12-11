# Shared character-mod table for the tools/ scripts. Dot-source it:
#     . (Join-Path $PSScriptRoot 'characters.ps1')
# then index $BirdCharacters['Witch'] / ['Augur'].
#
# Each character is its own mod (own csproj/assembly, manifest, .pck, mods/ folder, Workshop item)
# in its own Godot project folder (<ProjectDir>/<ModId>/ = assets, <ProjectDir>/<ModId>Code/ = C#). "Bird" is just the arbitrary
# brand for the shared launch-flag family (-bird-debug, -bird-character=..., ...).
#
# Keep in sync with tools/pack-atlases.py CHARACTERS and Docs/card-data/characters.js.

$BirdCharacters = [ordered]@{
    Witch = @{
        Key        = 'Witch'          # value for -bird-character / -Character
        ModId      = 'TheWitch'       # manifest id, res:// root, mods/<ModId>/, assembly name
        ProjectDir = 'TheWitch'       # Godot project root, relative to the repo root
        Csproj     = 'TheWitch/TheWitch.csproj'
        Workshop   = 'TheWitch/workshop'   # Workshop workspace dir, relative to the repo root (the Main item)
        # Optional: a separate Workshop item for the beta game branch's build. Steam's per-branch
        # revision flags on ONE item delivered the beta build to public players (2026-11), so the Witch
        # ships two items again. Its workspace holds only mod_id.txt, workshop.json (title) and
        # description-header.bbcode.txt; the gallery, description body and image.png come from Workshop.
        BetaWorkshop = 'TheWitch/workshop-beta'
        Kind       = 'Character'
        HasPck     = $true
        TagPrefix  = ''                    # release tags are '<TagPrefix><version>'; the Witch predates prefixes
        NotesDir   = 'Docs/patch-notes'    # patch notes: <NotesDir>/<version>.md
    }
    Augur = @{
        Key        = 'Augur'
        ModId      = 'TheAugur'
        ProjectDir = 'TheAugur'
        Csproj     = 'TheAugur/TheAugur.csproj'
        Workshop   = 'TheAugur/workshop'
        Kind       = 'Character'
        HasPck     = $true
        TagPrefix  = 'TheAugur-'
        NotesDir   = 'Docs/patch-notes/TheAugur'
    }
}

# Shipped mods that are NOT characters (code-only quality-of-life mods). Same fields as a character
# entry, so bundle-workshop.ps1 / deploy.ps1 take them via Get-BirdMod; the character-only tools
# (launch, smoke tests, AutoSlay, atlases, Spine, card docs, gamedata junctions) never see them.
$BirdUtilityMods = [ordered]@{
    QuickPotions = @{
        Key        = 'QuickPotions'
        ModId      = 'QuickPotions'
        ProjectDir = 'QuickPotions'
        Csproj     = 'QuickPotions/QuickPotions.csproj'
        Workshop   = 'QuickPotions/workshop'
        Kind       = 'Utility'
        HasPck     = $false
        TagPrefix  = 'QuickPotions-'
        NotesDir   = 'Docs/patch-notes/QuickPotions'
    }
}

# Workshop workspace (repo-relative) a game branch's build is uploaded to: the mod's BetaWorkshop for
# 'beta' when it has one (its own Workshop item), else the one shared Workshop workspace.
function Get-BirdWorkshop($Mod, [string]$Branch) {
    if ($Branch -eq 'beta' -and $Mod.BetaWorkshop) { return $Mod.BetaWorkshop }
    return $Mod.Workshop
}

# The dev-only, character-agnostic debug mod (every -bird-* launch flag: bootstrap, smoke tests,
# FX/Icon Lab). Built alongside whichever character launch.ps1 targets; never bundled to the Workshop.
$BirdDebugCsproj = 'BirdDebug/BirdDebug.csproj'

function Get-BirdCharacter([string]$Key) {
    foreach ($k in $BirdCharacters.Keys) {
        if ($k -ieq $Key) { return $BirdCharacters[$k] }
    }
    throw "Unknown character '$Key' (known: $($BirdCharacters.Keys -join ', '))."
}

# Any shipped mod: a character or a utility mod (for the Workshop / release tools).
function Get-BirdMod([string]$Key) {
    foreach ($table in @($BirdCharacters, $BirdUtilityMods)) {
        foreach ($k in $table.Keys) {
            if ($k -ieq $Key) { return $table[$k] }
        }
    }
    throw "Unknown mod '$Key' (known: $((@($BirdCharacters.Keys) + @($BirdUtilityMods.Keys)) -join ', '))."
}

# Game install folder for a game branch ('public' | 'beta'), as the build resolves it
# (Sts2PathDiscovery.props: local.props override, else game-installs/<branch>/, else for public the
# Steam install). Throws when the folder has no SlayTheSpire2.exe, e.g. beta with no cached copy.
function Get-Sts2BranchPath([string]$Branch) {
    $repoRoot = Split-Path $PSScriptRoot -Parent
    $proj = Join-Path $repoRoot $BirdDebugCsproj
    $path = (& dotnet msbuild $proj -getProperty:Sts2Path "-p:Sts2Branch=$Branch" -nologo 2>$null | Select-Object -Last 1)
    if ($path) { $path = $path.Trim() }
    if (-not $path -or -not (Test-Path (Join-Path $path 'SlayTheSpire2.exe'))) {
        throw "No game install for branch '$Branch' (resolved '$path'). Run tools/setup-game-install.ps1 -Branch $Branch with Steam on that branch."
    }
    return $path
}

# --- Cleanroom game installs ------------------------------------------------------------------------
# game-installs/public|beta/ are cleanrooms: between runs their mods/ folder holds BaseLib and nothing
# else. Builds never write into them; they stage into build/mods/<branch>/<ModId>/ (Sts2PathDiscovery.props
# ModsPath). A launcher deploys the mods it needs from the stage (Enter-BirdCleanroom), runs the game,
# and removes them again (Exit-BirdCleanroom, or Start-BirdCleanroomWatcher for launches it does not
# wait for). Every cleanroom launch passes $BirdCleanroomArgs (--force-steam=off): Steam is never
# initialized, so the player's Workshop subscriptions (other mods, the released Witch) are never read,
# and the game keeps its data under %APPDATA%\SlayTheSpire2\default\ instead of the player's steam\ folder.
# BaseLib is mirrored from its Workshop download into each cleanroom on every Enter, so tests always
# run the BaseLib players have.
$BirdBaseLibWorkshopItem = '3737335127'
$BirdCleanroomArgs = @('--force-steam=off')

function Get-BirdModsStage([string]$Branch) {
    $repoRoot = Split-Path $PSScriptRoot -Parent
    return Join-Path $repoRoot "build/mods/$Branch"
}

# The game's user folder when Steam is off: user://default/<local id>/ (id 1 with no platform).
function Get-BirdCleanroomUserDir {
    return Join-Path $env:APPDATA 'SlayTheSpire2\default\1'
}

function Get-BirdBaseLibSource {
    $roots = @()
    try {
        $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -Name SteamPath -ErrorAction Stop).SteamPath
        if ($steam) { $roots += (Join-Path $steam 'steamapps') }
    } catch {}
    $roots += 'C:\Program Files (x86)\Steam\steamapps'
    foreach ($r in $roots) {
        $dir = Join-Path $r "workshop\content\2868840\$BirdBaseLibWorkshopItem\BaseLib"
        if (Test-Path (Join-Path $dir 'BaseLib.dll')) { return $dir }
    }
    throw "BaseLib's Workshop download (item $BirdBaseLibWorkshopItem) not found. Subscribe to BaseLib in Steam and let it download."
}

function Install-BirdCleanroomBaseLib([string]$GameDir) {
    $src = Get-BirdBaseLibSource
    $dest = Join-Path $GameDir 'mods\BaseLib'
    & robocopy $src $dest /MIR /NFL /NDL /NJH /NJS /NP /R:2 /W:2 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying BaseLib into $dest failed (robocopy exit $LASTEXITCODE)." }
    $global:LASTEXITCODE = 0
}

function Get-BirdCleanroomGames([string]$GameDir) {
    $exe = [IO.Path]::GetFullPath((Join-Path $GameDir 'SlayTheSpire2.exe'))
    return @(Get-Process -Name SlayTheSpire2 -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and ([IO.Path]::GetFullPath($_.Path) -ieq $exe) } catch { $false } })
}

# Removes every mod but BaseLib from the cleanroom's mods/ folder.
function Clear-BirdCleanroomMods([string]$GameDir) {
    $mods = Join-Path $GameDir 'mods'
    if (-not (Test-Path $mods)) { return }
    Get-ChildItem $mods -Force | Where-Object { $_.Name -ne 'BaseLib' } | Remove-Item -Recurse -Force
}

# The cleanroom user folder needs mods_enabled (else the game skips every mod) and an empty mod list
# (a mod disabled there in an earlier session would stay disabled). Run saves left by an earlier test
# are dropped: both cleanrooms share this folder, so a beta-written save would fail a public run with
# FutureVersion errors. Nothing here is the player's: their data lives under steam\.
function Initialize-BirdCleanroomUser {
    $dir = Get-BirdCleanroomUserDir
    New-Item -ItemType Directory -Force $dir | Out-Null
    $path = Join-Path $dir 'settings.save'
    $settings = if (Test-Path $path) { Get-Content $path -Raw | ConvertFrom-Json } else { [pscustomobject]@{ schema_version = 8 } }
    $mod = [pscustomobject]@{ mods_enabled = $true }
    $settings | Add-Member -NotePropertyName mod_settings -NotePropertyValue $mod -Force
    $settings | Add-Member -NotePropertyName seen_ea_disclaimer -NotePropertyValue $true -Force
    [IO.File]::WriteAllText($path, ($settings | ConvertTo-Json -Depth 20), (New-Object Text.UTF8Encoding($false)))
    Remove-Item (Join-Path $dir 'settings.save.backup') -Force -ErrorAction SilentlyContinue
    Copy-BirdPlayerProfile $dir
    Get-ChildItem $dir -Recurse -File -Include $BirdRunSaveNames -ErrorAction SilentlyContinue | Remove-Item -Force
}

# A fresh profile breaks the tests: tutorial (FTUE) modals interrupt combat (the first shuffle NREs in
# ShuffleFtueCheck), the Compendium/Bestiary are locked, Run History is empty. So the cleanroom profile is
# re-seeded on every Enter with a COPY of the player's modded profile (progress, prefs, run history; never
# run saves). Nothing is ever written back to the player's folder.
function Copy-BirdPlayerProfile([string]$CleanroomUserDir) {
    $steamRoot = Join-Path $env:APPDATA 'SlayTheSpire2\steam'
    $account = Get-ChildItem $steamRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path (Join-Path $_.FullName 'modded') } | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $account) { Write-Warning "No modded player profile under $steamRoot to seed the cleanroom from; tests run on a fresh profile."; return }
    $modded = Join-Path $account.FullName 'modded'
    $profileId = 1
    $ps = Join-Path $modded 'profile.save'
    if (Test-Path $ps) { try { $profileId = [int](Get-Content $ps -Raw | ConvertFrom-Json).last_profile_id } catch {} }
    if ($profileId -lt 1) { $profileId = 1 }
    $src = Join-Path $modded "profile$profileId\saves"
    if (-not (Test-Path (Join-Path $src 'progress.save'))) { Write-Warning "No progress.save in $src; tests run on a fresh profile."; return }
    $dest = Join-Path $CleanroomUserDir 'modded\profile1\saves'
    & robocopy $src $dest /MIR /XF $BirdRunSaveNames '*.corrupt' '*.tmp' '*.backup' /NFL /NDL /NJH /NJS /NP /R:2 /W:2 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Seeding the cleanroom profile from $src failed (robocopy exit $LASTEXITCODE)." }
    $global:LASTEXITCODE = 0
    # Run History resolves the local player through the run's platform; a Steam run asks Steamworks, which
    # throws with Steam off. The copies are marked platform-less (the game then matches player id 1 or
    # falls back to the first player).
    $utf8 = New-Object Text.UTF8Encoding($false)
    foreach ($run in Get-ChildItem (Join-Path $dest 'history') -Filter '*.run' -File -ErrorAction SilentlyContinue) {
        $text = [IO.File]::ReadAllText($run.FullName)
        if ($text.Contains('"platform_type": "steam"')) {
            [IO.File]::WriteAllText($run.FullName, $text.Replace('"platform_type": "steam"', '"platform_type": "none"'), $utf8)
        }
    }
    [IO.File]::WriteAllText((Join-Path $CleanroomUserDir 'modded\profile.save'), '{"last_profile_id": 1, "schema_version": 2}', (New-Object Text.UTF8Encoding($false)))
}

# Deploys the staged builds of $ModIds (plus BaseLib) into a cleanroom. While a game from that cleanroom
# is already running (FX Lab + Combat, a second window next to "Run"), the new instance shares its mods:
# allowed when every requested mod is deployed and matches its staged build, refused otherwise (the
# running game holds the files). Each fresh deploy writes a session id to mods/.bird-session, so a
# watcher left by an earlier session never clears a newer one's mods.
function Enter-BirdCleanroom([string]$GameDir, [string]$Branch, [string[]]$ModIds) {
    $stage = Get-BirdModsStage $Branch
    foreach ($id in $ModIds) {
        if (-not (Test-Path (Join-Path $stage "$id\$id.dll"))) { throw "No staged build of $id for '$Branch' in $stage. Build it first (dotnet build -p:Sts2Branch=$Branch)." }
    }
    if (Get-BirdCleanroomGames $GameDir) {
        foreach ($id in $ModIds) {
            $live = Join-Path $GameDir "mods\$id\$id.dll"
            $staged = Join-Path $stage "$id\$id.dll"
            if (-not (Test-Path $live) -or (Get-FileHash $live).Hash -ne (Get-FileHash $staged).Hash) {
                throw "A game from $GameDir is running with a different build of $id (or without it); close it first."
            }
        }
        Write-Host "Cleanroom: a game from $GameDir is running; sharing its deployed mods"
        return
    }
    Clear-BirdCleanroomMods $GameDir
    Install-BirdCleanroomBaseLib $GameDir
    foreach ($id in $ModIds) {
        & robocopy (Join-Path $stage $id) (Join-Path $GameDir "mods\$id") /MIR /NFL /NDL /NJH /NJS /NP /R:2 /W:2 | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "Deploying $id into $GameDir failed (robocopy exit $LASTEXITCODE)." }
    }
    $global:LASTEXITCODE = 0
    Set-Content -Path (Join-Path $GameDir 'mods\.bird-session') -Value ([guid]::NewGuid().ToString()) -NoNewline -Encoding ascii
    Initialize-BirdCleanroomUser
    Write-Host "Cleanroom: deployed $($ModIds -join ', ') (+ BaseLib) into $(Join-Path $GameDir 'mods')"
}

function Get-BirdCleanroomSession([string]$GameDir) {
    $f = Join-Path $GameDir 'mods\.bird-session'
    if (Test-Path $f) { return (Get-Content $f -Raw).Trim() }
    return ''
}

# Takes the deployed mods out again. While another game from the cleanroom still runs, the cleanup is
# handed to a watcher that waits for the last one; the next Enter-BirdCleanroom clears leftovers anyway.
function Exit-BirdCleanroom([string]$GameDir) {
    if (Get-BirdCleanroomGames $GameDir) { Start-BirdCleanroomWatcher $GameDir; return }
    Clear-BirdCleanroomMods $GameDir
    Write-Host "Cleanroom: removed the deployed mods from $(Join-Path $GameDir 'mods')"
}

# For launches the script does not wait on (interactive play, multiplayer windows): a hidden PowerShell
# waits until no game from the cleanroom runs, then clears its mods, unless a newer session took the
# cleanroom over in the meantime.
function Start-BirdCleanroomWatcher([string]$GameDir) {
    $lib = Join-Path $PSScriptRoot 'characters.ps1'
    $cmd = ". '$lib'; `$s = Get-BirdCleanroomSession '$GameDir'; " +
           "while (Get-BirdCleanroomGames '$GameDir') { Start-Sleep -Seconds 2 }; " +
           "if ((Get-BirdCleanroomSession '$GameDir') -eq `$s) { Clear-BirdCleanroomMods '$GameDir' }"
    Start-Process powershell -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', $cmd) | Out-Null
}

# Game launches started by an AI agent are muted and windowed: Claude Code sets CLAUDECODE=1 in the
# shells it runs, and every launcher (launch.ps1, mp-soak.ps1, perf-spine.ps1) asks this. Windowed =
# the game-native STS2_DEV_WINDOWED env var (inherited by the game process; overrides the saved
# fullscreen setting for that launch only); muted = BirdDebug's -bird-mute flag.
function Test-BirdAgentLaunch { return [bool]$env:CLAUDECODE }

# Run save files. Test runs never touch the player's (Steam off = the cleanroom user folder, see
# Initialize-BirdCleanroomUser); the cleanroom's own are dropped before every launch.
$BirdRunSaveNames = @('current_run.save', 'current_run.save.backup', 'current_run_mp.save', 'current_run_mp.save.backup')

# The Steam-managed game install (the one Steam updates and switches between branches).
function Get-SteamSts2Path {
    $candidates = @()
    try {
        $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -Name SteamPath -ErrorAction Stop).SteamPath
        if ($steam) { $candidates += (Join-Path $steam 'steamapps\common\Slay the Spire 2') }
    } catch {}
    $candidates += 'C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2'
    foreach ($c in $candidates) { if (Test-Path (Join-Path $c 'SlayTheSpire2.exe')) { return $c } }
    throw "Could not find the Steam install of Slay the Spire 2. Pass -Sts2Path."
}

# Which game branch Steam has selected for an install: 'public' | 'beta' | $null (unreadable).
# Read from the app manifest beside the library's common/ folder (BetaKey: "public" / "public-beta").
function Get-SteamSts2Branch([string]$Sts2Path) {
    $acf = Join-Path (Split-Path (Split-Path $Sts2Path -Parent) -Parent) 'appmanifest_2868840.acf'
    if (-not (Test-Path $acf)) { return $null }
    $m = [regex]::Match((Get-Content $acf -Raw), '"BetaKey"\s+"([^"]*)"')
    if (-not $m.Success) { return $null }
    if ($m.Groups[1].Value -eq 'public' -or $m.Groups[1].Value -eq '') { return 'public' }
    return 'beta'
}
