[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
    [ValidateSet('All','BossCine','Seeds','WorldTcp','WorldSteam')][string]$Case='All',
    [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-b11-hostile-$PID"))
# B11 HOSTILE (audit area 0) receive paths fed by a modified peer: HOST-04 BOSSCINE coordinates, HOST-06 per-level seed
# fence, HOST-07 repeated world controls. Fresh pwsh 7 per row. Both TCP and Steam use in-memory fixtures.
$ErrorActionPreference='Stop'
if ($Case -eq 'All') {
    $failures = 0
    $rows = 'BossCine','Seeds','WorldTcp','WorldSteam'
    foreach ($row in $rows) {
        & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Case $row -WorkDir "$WorkDir/$row"
        if ($LASTEXITCODE) { $failures++; Write-Output "FAIL B11 HOSTILE $row" }
    }
    Write-Output "B11 HOSTILE cases=$($rows.Count) failures=$failures"
    exit [int]($failures -ne 0)
}
$private = [IO.Directory]::CreateDirectory($WorkDir).FullName
$env:DCCM_OverridePath_CORE_ROOT = "$private/coremod"
$failures = [Collections.Generic.List[string]]::new()
try {
    if ($Case -like 'World*') {
        $repo = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
        $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
            '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
            $path = Join-Path $RefDir "$name.dll"
            $null = [Reflection.Assembly]::LoadFrom($path)
            if ($name -ne 'GameProxy') { $path }
        }
        $dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
        $null = [Reflection.Assembly]::LoadFrom($dll)
        Write-Output "B11 HOSTILE $Case SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
        & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$private/GameProxy.dll"
        $sources = 'fixtures/ChallengeSeedJoin.cs','fixtures/TcpFixtureStream.cs','fixtures/RestartRecordingBridge.cs',
            'fixtures/NetHostLobby.cs','fixtures/B16WorldJoin.cs','fixtures/B11HostileWorld.cs' | ForEach-Object { Join-Path $PSScriptRoot $_ }
        $checks = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources -References ($refs + $dll + "$private/GameProxy.dll") -AsPartsFixture
        # A 2000-node graph (about 384K chars) and 60 mobs make each capture cost what a large floor costs in the game.
        if ($checks.GetType('ChallengeSeedJoin',$true)::RunHost07($Case -eq 'WorldSteam', 2000, 60, 60)) { $failures.Add("HOST-07 $Case") }
    } else {
        . (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
        Write-Output "B11 HOSTILE $Case SHA256=$((Get-FileHash -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Hash)"
        $mod = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry', $true)
    }
    if ($Case -eq 'BossCine') {
        # HOST-04: the guest admits BOSSCINE from its host and parses four coordinates for its own hero
        # (TrySnapHeroToBossCinePosition -> setPosPixel). A present coordinate must satisfy NetNode.IsWireCoord.
        $parse = $mod.GetMethod('TryParseBossCinePayload', $static)
        $isWire = $nodeType.GetMethod('IsWireCoord', $static)
        $consume = $nodeType.GetMethod('TryConsumeBossCineLevelIds', $instance)
        $values = 'NaN', 'Infinity', '-Infinity', '1e300', '10000001', '-10000001'
        $fields = 'Throne', '', '10', '20', '1', '30', '40', '1'
        $leaks = 0; $admitted = 0; $rejected = 0; $nonFinite = 0
        function Send-Cine($node, [bool]$steam, [string]$payload) {
            $line = "BOSSCINE|$payload"
            if ($steam) {
                $task = $steamReader.Invoke($node, @($line, 1, $null, [Threading.CancellationToken]::None))
            } else {
                $stream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($line + [char]10))
                $task = $tcpReader.Invoke($node, @($stream, 1, $null, [Threading.CancellationToken]::None))
            }
            $task.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() | Out-Null
            $null = $nodeType.GetMethod('RunOneReceive', $instance).Invoke($node, @($false))
            $out = [object[]]@($null)
            $got = $consume.Invoke($node, $out)
            return $got -and $out[0].Contains($payload)
        }
        foreach ($steam in $true, $false) {
            $node = New-Client $steam
            Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
            foreach ($index in 2, 3, 5, 6) {
                foreach ($value in $values) {
                    $copy = [string[]]$fields.Clone()
                    $copy[$index] = $value
                    $payload = $copy -join '|'
                    if (Send-Cine $node $steam $payload) { $admitted++ }
                    $a = [object[]]@($payload, $null, $null, $null, $null, $null, $null, $null, $null)
                    $ok = $parse.Invoke($null, $a)
                    $bad = $false
                    foreach ($slot in 3, 4, 6, 7) {
                        if ($null -ne $a[$slot] -and !$isWire.Invoke($null, @([double]$a[$slot]))) {
                            $bad = $true
                            if (![double]::IsFinite([double]$a[$slot])) { $nonFinite++ }
                        }
                    }
                    if ($ok -and $bad) { $leaks++ } else { $rejected++ }
                }
            }
            # Control: the normal host payload is still admitted and parses to its coordinates; an absent tail still parses.
            $valid = $fields -join '|'
            if (!(Send-Cine $node $steam $valid)) { $failures.Add("HOST-04 valid BOSSCINE not admitted steam=$steam") }
            $a = [object[]]@($valid, $null, $null, $null, $null, $null, $null, $null, $null)
            if (!$parse.Invoke($null, $a) -or $a[3] -ne 10 -or $a[4] -ne 20 -or $a[6] -ne 30 -or $a[7] -ne 40) {
                $failures.Add("HOST-04 valid BOSSCINE payload changed steam=$steam")
            }
            $a = [object[]]@('Throne|evt', $null, $null, $null, $null, $null, $null, $null, $null)
            if (!$parse.Invoke($null, $a) -or $null -ne $a[3] -or $a[2] -ne 'evt') { $failures.Add("HOST-04 BOSSCINE without coordinates rejected") }
        }
        Write-Output "HOST-04 BOSSCINE admittedToGameQueue=$admitted parserLeaks=$leaks (nonFiniteValues=$nonFinite) rejected=$rejected"
        if ($admitted -ne 48) { $failures.Add("HOST-04 expected 48 hostile lines on the game queue, got $admitted") }
        if ($leaks -ne 0) { $failures.Add("HOST-04 BOSSCINE accepts $leaks out-of-contract coordinates") }
    }
    elseif ($Case -eq 'Seeds') {
        # HOST-06: LSEED from the host writes one per-level fence entry per distinct LevelId (up to 128 chars).
        $owner = $mod.GetProperty('Instance', $static)
        $previous = $owner.GetValue($null)
        $entry = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($mod)
        $entry.levelId = 'Ossuary'
        $restartLevel = $syncType.GetField('RestartLevel', $static).GetValue($null)
        $seedSeen = $syncType.GetField('_lastReceivedLevelSeedSequenceByLevelId', $static).GetValue($null)
        $graphSeen = $syncType.GetField('_lastReceivedLevelGraphSequenceByLevelId', $static).GetValue($null)
        $staged = $syncType.GetField('_stagedLevelSeeds', $static).GetValue($null)
        $graphCache = $syncType.GetField('_remoteLevelGraphs', $static).GetValue($null)
        $seedCache = $syncType.GetField('_remoteLevelSeedsByLevelId', $static).GetValue($null)
        $reset = $syncType.GetMethod('ClearSessionWorldState', $static)
        function New-GraphText($name, $seq) {
            '{"LevelId":"' + $name + '","Seq":' + $seq + ',"PostGraphRandSeed":23,"Nodes":[{"Uid":"root","RType":"start"}]}'
        }
        try {
            $owner.SetValue($null, $entry)
            foreach ($steam in $false, $true) {
                # A PAIR world change clears cached rooms within the same connection.
                # A subsequent LSEED must not erase the graph watermark used by TryClaimRestart.
                foreach ($next in 41,42) {
                    $reset.Invoke($null, $null)
                    $node = New-Client $steam
                    Receive-Wire $node $steam 'RESTART|baseline|1|1|1'
                    Receive-Wire $node $steam "LSEED|$restartLevel|30|17"
                    Receive-Wire $node $steam "LGRAPH|$(New-GraphText $restartLevel 41)"
                    $syncType.GetMethod('ClearRemoteRoomAuthority', $static).Invoke($null, @($node))
                    Assert-Value (!$graphCache.ContainsKey($restartLevel) -and $graphSeen[$restartLevel] -eq 41) 'room cut lost graph watermark'
                    Receive-Wire $node $steam "LSEED|$restartLevel|50|17"
                    $prior = $graphSeen[$restartLevel]
                    Receive-Wire $node $steam 'RESTART|begin|2|-43|2|2'
                    Receive-Wire $node $steam "LSEED|$restartLevel|51|17|2"
                    Receive-Wire $node $steam "LGRAPH|R|2|$next|$(New-GraphText $restartLevel $next)"
                    $claimed = Try-Claim $node
                    $failure = Read-Property ($restartField.GetValue($node)) 'Failure'
                    Write-Output "HOST-06 restart steam=$steam prior=$prior graph=$next claimed=$claimed failure=$failure"
                    if ($prior -ne 41 -or $claimed -ne ($next -gt 41) -or ($next -eq 41 -and $failure -ne 'sequence-at-watermark')) {
                        $failures.Add("HOST-06 restart graph fence steam=$steam graph=$next")
                    }
                }
                foreach ($withGraph in $false, $true) {
                    $reset.Invoke($null, $null)
                    $node = New-Client $steam
                    Receive-Wire $node $steam 'RESTART|baseline|1|1|1'
                    Receive-Wire $node $steam 'LSEED|Ossuary|40|17'
                    # An ordinary seed for the restart level keeps the restart claim watermark (TryClaimRestart).
                    Receive-Wire $node $steam "LSEED|$restartLevel|30|17"
                    $last = $null
                    foreach ($id in 1..200) {
                        $last = ('L' * 100) + $id
                        Receive-Wire $node $steam "LSEED|$last|$($id + 50)|17"
                        if ($withGraph) { Receive-Wire $node $steam "LGRAPH|$(New-GraphText $last ($id + 50))" }
                    }
                    # The fences that must survive any trim: the current level, the restart level and every staged or cached level.
                    $newestKept = "staged=$($staged.ContainsKey($last)) cached=$($graphCache.ContainsKey($last))"
                    $retained = @(@($staged.Keys) + @($graphCache.Keys) + @($seedCache.Keys) | Sort-Object -Unique)
                    $missing = @($retained | Where-Object { !$seedSeen.ContainsKey($_) })
                    $probe = $retained | Where-Object { $_ -ne 'Ossuary' -and $_ -ne $restartLevel } | Select-Object -First 1
                    $fence = $seedSeen[$probe]
                    $restartHeld = $seedSeen[$restartLevel] -eq 30
                    Receive-Wire $node $steam 'LSEED|Ossuary|39|17'
                    Receive-Wire $node $steam "LSEED|$probe|$($fence - 1)|17"
                    $currentHeld = !($staged.ContainsKey('Ossuary') -and $staged['Ossuary'].Seq -eq 39)
                    $retainedHeld = $missing.Count -eq 0 -and !($staged.ContainsKey($probe) -and $staged[$probe].Seq -eq $fence - 1)
                    Write-Output ("HOST-06 seeds steam=$steam graphs=$withGraph seedFence=$($seedSeen.Count) " +
                        "graphFence=$($graphSeen.Count) staged=$($staged.Count) cachedGraphs=$($graphCache.Count) " +
                        "currentStaleRejected=$currentHeld retainedFenced=$retainedHeld restartFenced=$restartHeld newest[$newestKept]")
                    # 16 staged + 8 cached pairs + current + restart level is the most the bounded fence keeps.
                    if ($seedSeen.Count -gt 26) { $failures.Add("HOST-06 seed fence unbounded steam=$steam graphs=$withGraph count=$($seedSeen.Count)") }
                    if (!$currentHeld -or !$retainedHeld) { $failures.Add("HOST-06 stale seed accepted steam=$steam graphs=$withGraph") }
                    if (!$restartHeld) { $failures.Add("HOST-06 restart-level seed fence dropped steam=$steam graphs=$withGraph") }
                }
            }
        } finally {
            $owner.SetValue($null, $previous)
            $reset.Invoke($null, $null)
        }
    }
    if ($current) { $current.SetValue($null, $null) }
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    $failures.Add("$Case threw")
} finally {
    Remove-Item -Recurse -Force -LiteralPath $private -ErrorAction SilentlyContinue
}
foreach ($failure in $failures) { Write-Output "FAIL $failure" }
Write-Output "B11 HOSTILE $Case $(if ($failures.Count) { 'RED' } else { 'GREEN' })"
exit [int]($failures.Count -ne 0)
