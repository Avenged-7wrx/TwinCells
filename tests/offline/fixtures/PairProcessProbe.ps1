param([string]$Dll,[string]$Fixture,[string]$SaveRoot,[string]$Boundary,[switch]$Story)
$ErrorActionPreference='Stop'
$null=[Reflection.Assembly]::LoadFrom($Dll)
$proof=[Reflection.Assembly]::LoadFrom($Fixture)
if ($Story) { $proof.GetType('PairStoryCrashFixture')::Kill($SaveRoot,$Boundary); throw 'Kill point missed' }
exit $proof.GetType('PairProcessFixture')::Child($SaveRoot,$Boundary)
