# Exercise the compiled lobby bindings and Pair labels without a scene or a game.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/fixtures/RestartFixture.ps1"
$model=$assembly.GetType('LobbyModel',$true)
$model::Prepare()
$view=$assembly.GetType('LobbyUiView',$true)
$manifest=$assembly.GetType('TwinCells.Pairs.PairManifest',$true)
foreach($id in '', 'PrisonStart'){
    foreach($hasRun in $true,$false){
        # A credited ending and a live save can have the same nonzero seed and run.
        $json=@{HasRun=$hasRun; Summary=@{Level=$id; Seed=17; Run=4}} | ConvertTo-Json -Compress
        $save=[Text.Json.JsonSerializer]::Deserialize($json,$manifest,[Text.Json.JsonSerializerOptions]::Default)
        $expected=if($hasRun -and $id){$model::Clean($id)}else{'Между забегами'}
        $level=$view.GetMethod('PairLevel',$static).Invoke($null,@($save,$true))
        $heading=$view.GetMethod('PairSummary',$static).Invoke($null,@($save,$true))
        if($level -cne $expected -or !$heading.EndsWith($expected) -or (!$hasRun -and $heading -cne $expected)){
            throw "HasRun=$hasRun level='$id' history='$level' heading='$heading' expected='$expected'"
        }
        "PASS LobbyModel HasRun=$hasRun level='$id' history='$level' heading='$heading'"
    }
}
