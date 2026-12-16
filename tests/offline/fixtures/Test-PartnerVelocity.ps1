function Test-PartnerVelocity {
    $frequency=[Diagnostics.Stopwatch]::Frequency
    # Fix 2 ignores sampled X. Replay its two hard stops and compare the seven-field
    # cues by delivery frame, onset and speed, including the shortened final step.
    $stopWires = @{
        '166' = '61@1000|1200,71@1166|0'
        '158' = '61@1000|1200,70@1150|576,71@1166|0'
    }
    $matched = $true
    $actual = foreach ($ms in 166,158) {
        $sender = New-MotionSender
        $hostId = $nodeType.GetField('_steamHostId',$instance)
        $hostId.SetValue($sender,[Activator]::CreateInstance($hostId.FieldType,@([uint64]101)))
        $clock.Ticks = 0
        Receive-Wire $sender $true 'RESTART|baseline|0|0|0'
        $bridge = $nodeType.GetField('_steamBridge',$instance).GetValue($sender)
        $seen = $bridge.Lines.Count
        $cues = for ($frame = 0; $frame -le 84; $frame++) {
            $clock.Ticks = [long][Math]::Floor($frame * $frequency / 60)
            $x = 1200 * [Math]::Clamp($clock.Ticks / [double]$frequency - 1, 0, $ms / 1000.0)
            $sender.TickSend($x,0,1,'A')
            $lines = $bridge.Lines
            while ($seen -lt $lines.Count) {
                if ($lines[$seen++] -match ' MOTIONEDGE\|2\|0\|0\|0\|(\d+\|-?\d+)$') {
                    "$frame@$($Matches[1])"
                }
            }
        }
        $wire = $cues -join ','
        $matched = $matched -and $wire -ceq $stopWires[[string]$ms]
        "${ms}ms=$wire"
    }
    Check $matched "mixed-pair delivered stop, fix-2 seven-field wire at 60 FPS ($($actual -join '; '))"

    foreach($drop in 1,2) {
        $sender=New-MotionSender
        $hostId=$nodeType.GetField('_steamHostId',$instance)
        $hostId.SetValue($sender,[Activator]::CreateInstance($hostId.FieldType,@([uint64]101)))
        $clock.Ticks=0
        Receive-Wire $sender $true 'RESTART|baseline|0|0|0'
        $bridge=$nodeType.GetField('_steamBridge',$instance).GetValue($sender)
        $seen=$bridge.Lines.Count
        $moving=0
        $last=''
        $packets=[Collections.Generic.List[object]]::new()
        $cues=[Collections.Generic.List[string]]::new()
        for($s=0;$s -le 96;$s++){
            $tick=[long][Math]::Floor($s*$frequency/60)
            $clock.Ticks=$tick
            $pos=1200*[Math]::Clamp($tick/[double]$frequency-1,0,.3)
            $sender.TickSend($pos,0,1,'A')
            $wire=$bridge.LastPosition
            if($wire -and $wire -cne $last){
                if($pos -gt 0){$moving++}
                if($moving -ne $drop){$packets.Add(@($tick,$wire))}
                $last=$wire
            }
            $lines=$bridge.Lines
            while($seen -lt $lines.Count){
                $wire=$lines[$seen++].Split(' ',2)[1]
                if($wire.StartsWith('MOTIONEDGE|')){
                    $cues.Add($wire)
                    $packets.Add(@($tick,$wire))
                }
            }
        }
        $legacy=@($cues | Where-Object { $_.Split('|').Length -eq 7 })
        $witnesses=@($cues | Where-Object { $_.Split('|').Length -eq 8 })
        Check ($legacy.Count -eq 2 -and $legacy[0] -ceq 'MOTIONEDGE|2|0|0|0|1000|1200' -and
            $legacy[1] -match '^MOTIONEDGE\|2\|0\|0\|0\|13\d\d\|0$') "TickSend retains the fix-2 onset and stop (drop $drop)"
        Check ($witnesses.Count -ge 2 -and $witnesses.Count -le 13 -and
            $witnesses[0] -like 'MOTIONEDGE|2|0|0|0|1016|1200|*') "TickSend supplies bounded sampled X during a 300 ms dash (witnesses=$($witnesses.Count))"
        foreach($steam in $false,$true){
            $node=Make-Host
            $transport=if($steam){'Steam'}else{'TCP'}
            $nodeType.GetField('_useSteamTransport',$instance).SetValue($node,$steam)
            if($steam){
                $peer=New-TestPeer 101 2
                $nodeType.GetField('_steamClients',$instance).GetValue($node)[2]=$peer
            }else{$peer=New-MemoryPeer $node}
            $k=0
            $peak=0.0
            $visualOnly=$false
            for($f=0;$f -le 224;$f++){
                $tick=[long][Math]::Floor($f*$frequency/144)
                while($k -lt $packets.Count -and $packets[$k][0] -le $tick){
                    $clock.Ticks=$packets[$k][0]
                    Queue-Line $packets[$k][1]
                    $k++
                }
                $clock.Ticks=$tick
                Drain
                $draw=Read-Sprite $tick 0
                $truth=1200*[Math]::Clamp($tick/[double]$frequency-1,0,.3)
                $peak=[Math]::Max($peak,[Math]::Abs($truth-$draw.X))
                if($drop -eq 1 -and $tick -gt $frequency -and $draw.X -gt 0 -and (Raw) -eq 0){$visualOnly=$true}
            }
            Check ($peak -le 24 -and (Raw) -eq 360) "$transport TickSend -> framed ingress -> host draw, missing POS $drop truePeakPx=$([Math]::Round($peak,3))"
            if($drop -eq 1){Check $visualOnly "$transport launch moves only the sprite until the first surviving POS"}
            foreach($bad in 'MOTIONEDGE|2|1|0|0|1500|1200','MOTIONEDGE|2|0|0|1|1500|1200',
                'MOTIONEDGE|2|0|0|0|1000|-1200','MOTIONEDGE|2|0|0|0|1500|9999',
                'MOTIONEDGE|2|0|0|0|1500|1200|NaN','MOTIONEDGE|2|0|0|0|1500|1200|Infinity',
                'MOTIONEDGE|2|0|0|0|1500|1200|456.01','MOTIONEDGE|2|0|0|0|1500|0|370',
                'MOTIONEDGE|2|0|0|0|1500|1200|369|1'){
                Queue-Line $bad
            }
            Drain
            $draw=Read-Sprite ($tick+[long]($frequency/60)) 360
            Check ($draw.X -eq 360) "$transport stale, other-world and invalid velocity cannot move a stopped ghost"
            # The physical reader owns the actor ID for both formats. Use its actual inbox item.
            $inbox=$nodeType.GetMethod('InboxFor',$instance).Invoke($node,@(,$peer))
            foreach ($cue in @(
                @{ Fields='1555|960'; Description='velocity relay binds the current sender and slot' }
                @{ Fields='1560|960|364.5'; Description='witnessed X survives the bound sender and slot relay' }
            )) {
                Queue-Line "MOTIONEDGE|4|0|0|0|$($cue.Fields)"
                $take=[object[]]@($false,$null)
                $queued=$inbox.GetType().GetMethod('TryTake',$instance).Invoke($inbox,$take)
                if ($cue.Fields -eq '1555|960') { Check $queued "$transport velocity relay reaches the peer inbox" }
                $forward=$null
                if ($queued) {
                    $argsForRelay=[object[]]@($take[1],2,$peer,$null)
                    try {
                        $null=$nodeType.GetMethod('HandleFramedLine',$instance).Invoke($node,$argsForRelay)
                        $forward=$argsForRelay[3]
                    } finally {
                        $inbox.GetType().GetMethod('Applied',$instance).Invoke($inbox,$null) | Out-Null
                    }
                }
                $nl=[char]10
                Check ($forward -ceq "MOTIONEDGE|2|0|0|0|$($cue.Fields)$nl") "$transport $($cue.Description)"
            }
        }
    }
}
