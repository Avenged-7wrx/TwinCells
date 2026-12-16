param([Parameter(Mandatory)][string]$Archive)
$ErrorActionPreference = 'Stop'
function Check([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
    Write-Host "PASS archive $Message"
}
function Read-Row([string]$Row) {
    $file = Join-Path $Archive "tc-m1-ST-m2-int5-r8-ST-$Row-trace-result.json"
    $capture = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    Check ($capture.story.row -ceq "ST-$Row" -and $capture.roles.host.baseSha256 -ceq
        '4888D59F8A3CC1A89992A3A4B6E02822009ACB00C9D29EA7D76DB094B606672E' -and
        $capture.roles.client.baseSha256 -ceq $capture.roles.host.baseSha256) "$Row pinned peer DLLs"
    $capture
}

$bridge = Read-Row B1
$s = $bridge.story
Check ($s.deaths.host.deaths.Count -eq 1 -and $s.deaths.client.deaths.Count -eq 1 -and
    $s.bossSettlement.clientDeath.timeMs - $s.bossSettlement.hostDeath.timeMs -eq 16) 'Bridge host then replica Mob.onDie'
foreach ($role in 'host','client') {
    $exit = $s.exits.$role
    Check (!$exit.sync.bossFight -and !@($exit.entities | Where-Object type -CLike '*.BossDoor').Count -and
        @($exit.entities | Where-Object { $_.target -ceq 'T_AfterBridge' -and $_.locked -eq $false }).Count -eq 1 -and
        $s.start.$role.cells -eq 0 -and $s.rewardSpawn.$role.cells -eq 0 -and
        $s.rewards.$role.cells -gt $s.start.$role.cells) "Bridge $role released seal, unlocked exit and collected cells"
}
Check ($bridge.checks.hostBossDoorAndSeal -eq $false -and $bridge.checks.bossFightSealsReleased) 'Bridge false negative requires a live BossDoor'

$beholder = Read-Row B2
$s = $beholder.story
$bursts = @($s.bursts | Where-Object { $_.finish -and $_.role -ceq 'host' })
$hits = @($bursts | ForEach-Object { $_.burst.hits })
$body = @($hits | Where-Object main)
Check ($bursts.Count -eq 4 -and $hits.Count -eq 32 -and $body.Count -eq 5 -and
    @($hits | Where-Object { !$_.main -and $_.type -ceq 'BeholderTtcl' }).Count -eq 27) 'Beholder four finishing quotas included 27 tentacle hits'
Check (!@($body | Where-Object { !$_.landed -or $_.after -le 0 -or $_.before - $_.after -ne 6199 }).Count -and
    $body[-1].before -eq 17858 -and $body[-1].after -eq 11659) 'Beholder all five host body hits landed and survived'
Check ($s.deaths.host.boss.life -eq 8707 -and !$s.deaths.host.boss.canHit -and $s.deaths.host.boss.phase -eq 6 -and
    $s.deaths.client.boss.life -eq 8707 -and $s.deaths.host.parts.Count -eq 3) 'Beholder live tentacle phase at settlement'

$giant = Read-Row B5
$s = $giant.story
$eye = @($s.bursts | Where-Object { $_.finish -and $_.role -ceq 'client' } |
    ForEach-Object { $_.burst.hits } | Where-Object { $_.main -and $_.type -ceq 'Eye' })[-1]
$cine = $s.'cine-trace'
Check ($eye.id -eq 42 -and $eye.before -eq 1918 -and $eye.after -eq 1 -and $eye.sent -and $eye.scalar -eq 20991) 'Giant last client Eye intent'
Check ($s.deaths.host.boss.life -eq 205572 -and $s.deaths.host.damageTarget.life -eq 1 -and
    $s.deaths.host.damageTarget.name -ceq 'Eye' -and !$s.deaths.host.damageTarget.canReceiveAttack -and
    !$s.bossSettlement.hostDeath) 'Giant owner and Eye are distinct'
$scene = @($cine.host.episodes | Where-Object type -CEQ 'dc.cine.GiantDeath')[-1]
Check ($cine.host.current -ceq 'dc.cine.GiantDeath' -and $scene.startMs - $eye.timeMs -eq 31 -and
    $cine.host.nowMs - $scene.startMs -ge 50000 -and
    @($cine.client.suppressions | Where-Object { $_.type -ceq 'GiantDeath' -and $_.timeMs -eq $eye.timeMs }).Count -eq 1) 'Giant host outro active, client attempted a speculative outro'

foreach ($row in 'R1c','R1h') {
    $guardian = Read-Row $row
    $hits = @($guardian.story.bursts | Where-Object role -ceq 'client' | ForEach-Object { $_.burst.hits })
    Check ($hits.Count -eq 3 -and $hits[0].before -eq 1133 -and $hits[-1].after -eq 1049 -and
        !@($hits | Where-Object { $_.type -cne 'Archer' -or $_.id -ne 0 -or $_.sent }).Count -and
        $guardian.story.error -match '3/3 local pulses had no sync ID') "$row native guardian hits lacked the published host identity"
}
$eye
