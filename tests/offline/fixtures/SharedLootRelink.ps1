# The old debit is waiting in the physical inbox when both PAIR workers retire.
# The replacement authenticates a detached confirmed world. Its launch callback records consent.
# Keep the already-running heroes for this same-attempt transport test.
$worldId=Read-Property $left.Session 'CoopId'
$existingClient=$seat.Client
$alone=$caseName -like 'TxAlone*'
# CleanupHostClient removes the connection before it retires the PAIR link.
if($alone){$null=$table.Remove(2);Set-Field $hostSide.Node '_connectedClientCount' 0}
Retire-Endpoint $left $seat.Physical.PSObject.BaseObject
Retire-Endpoint $right $null
if($alone){$fixture::AloneDropped()}else{$fixture::WalletDisconnected()}
foreach($side in $hostSide,$existingClient){
    Use-Side $side
    $null=$end.Invoke($profile,@('reconnect-admission'))
}
$null=$table.Remove(2)
$null=$world.Remove($seat.Physical)
$seat=Add-Seat 2 $seat.Account
$script:seats=@($seat)
# The reader and framing state have the lifetime of the physical client connection.
$nodeType.GetMethod('RetireClientReceive',$instance).Invoke($existingClient.Node,$null)
Set-Field $existingClient.Node '_clientReceive' $null
Set-Field $existingClient.Node '_pairWelcome' $false
Set-Field $existingClient.Node '_pairWelcomeFramed' $false
Set-Field $existingClient.Node '_stream' (New-Stream)
$seat.Client=$existingClient
if($alone){$fixture::AloneHeld('a connection without a PAIR link')}
$controls.Clear()
$pairTrace.Clear()
$launches.Clear()
$left=New-PairEndpoint $hostSide $seat $true (Join-Path $fixtureRoot reconnect-host) $true $controls $pairTrace $launches -SavedMode 1 -SavedWorld $worldId -SwapPlayers:$ReversePlayers
$right=New-PairEndpoint $seat.Client $seat $false (Join-Path $fixtureRoot reconnect-client) $false $controls $pairTrace $launches -SavedMode 1 -SavedWorld $worldId -SwapPlayers:$ReversePlayers
Connect-Seat $seat @() 'W'
if($alone){$fixture::AloneHeld('a link that is not admitted yet')}
foreach($endpoint in $left,$right){$start.Invoke($endpoint.Exchange,$null)}
Relay-PairExchange
foreach($endpoint in $left,$right){
    $view=Read-Property $endpoint.Exchange 'View'
    Assert-Value ((Read-Property $view 'Status') -eq 'Ready') "replacement HEAD status $($view.Status) ($($view.Detail))"
}
Host-Offer $true
Feed $seat.Client (Read-Offer $seat)
Use-Side $seat.Client
if($ready.GetValue($null)){
    Click-Panel $seat.Client $false 'Ready: On'
    $null=Relay-Ready $seat
}
Click-Panel $seat.Client $false 'Ready: Off'
$null=Relay-Ready $seat
Check-Consent $true 'after replacement PAIR consent'
Click-Panel $hostSide $true Continue
Drain-Exchange $left
Relay-PairExchange
Assert-Value ($launches.Count -eq 1 -and $launches[0] -and (Read-Property $left.Exchange 'PlaysSharedLoot') -and (Read-Property $right.Exchange 'PlaysSharedLoot')) "new PAIR proof, consent and PLAY/ACK, launches=$($launches.Count)/$($launches -join ',') shared=$((Read-Property $left.Exchange 'PlaysSharedLoot'))/$((Read-Property $right.Exchange 'PlaysSharedLoot')), wire=$(($pairTrace | ForEach-Object {$_.Split('|')[0]}) -join ',')"
if($alone){$fixture::AloneBack($left.Session,$right.Session,$seat.Physical.PSObject.BaseObject)}
else{$fixture::FinishWalletReconnect($left.Session,$right.Session,$seat.Physical.PSObject.BaseObject)}
