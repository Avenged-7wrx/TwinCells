[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [Parameter(Mandatory)][string]$RefDir,
    [Parameter(Mandatory)][ValidateSet('TestSnapshotCopyDeadline','TestCatalogueBusyFight','TestDoorBusyFight',
        'TestLiftBusyFight','TestStatusFight','TestReceiptFight','TestTenMinutesFourSoundVoices',
        'TestTenMinutesMemoryRender','TestClockedTenMinutePipeline','TestClockedTenMinutesWithClips',
        'TestClockedTenMinutesWithBodyAndCombat','TxWalletHost','TxWalletClient','TxWalletReconnect',
        'Guardian','Links','ReportLinks','RegistryScan')][string]$Case,
    [string]$HlbootDat,
    [switch]$ReversePlayers,
    [switch]$Mutant,
    [ValidateRange(1,100)][int]$Repeat=1
)
# Opt in from a fresh pwsh. Mutants MUST exit nonzero for the original assertion.
# The built DLL is read-only. Alter one measured operation in a private fixture
# copy. Positive controls run the same methods with the unmodified sources.
$ErrorActionPreference='Stop'
$tests=[IO.Path]::GetFullPath("$PSScriptRoot/..")
$repo=[IO.Path]::GetFullPath("$tests/../..")
$private=[IO.Directory]::CreateTempSubdirectory('tc-timing-')
function Add-TestWork([string]$file,[string]$anchor,[string]$extra) {
    $source=[IO.File]::ReadAllText($file)
    if ($source.Split([string[]]@($anchor),[StringSplitOptions]::None).Length -ne 2) {
        throw "Expected one injection point in $file"
    }
    [IO.File]::WriteAllText($file,$source.Replace($anchor,"$extra $anchor"))
}

try {
    if ($Case.StartsWith('Test')) {
        $class=if ($Case -eq 'TestSnapshotCopyDeadline') {'SoundHapticsTests'} else {'MotionHapticsTests'}
        $file="$tests/$class.cs"
        if ($Mutant) {
            Copy-Item -LiteralPath $file -Destination $private.FullName
            $file="$private/$class.cs"
            # One slow call, not a shift in the median or an artificial counter.
            $anchor=switch -Wildcard ($Case) {
                'TestSnapshot*' {'bool copied=bank.Capture('}
                'TestClocked*' {'Clock.Stop(Stopwatch.Frequency / 100, Blocks > 1000);'}
                'TestTenMinutes*' {'mixer.Fill(pcm, (i & 15) == 1);'}
                'TestReceiptFight' {'Put(burn);'}
                'TestStatusFight' {'mixer.ReleaseEnded(active);'}
                default {'foreach(var e in world) mixer.Start(e,100);'}
            }
            $at=if ($Case.StartsWith('TestClocked')) {'Blocks==1128'} else {'i==128'}
            Add-TestWork $file $anchor "if ($at) Thread.SpinWait(2000000);"
        }
        $sources=@("$tests/TestKit.cs","$tests/BlockClock.cs",$file,"$repo/build/generated/TwinCells.GlobalUsings.g.cs",
            "$repo/src/Startup/EnvironmentPins.cs","$repo/src/Platform/PadFeedback.cs")
        $sources+=@(Get-ChildItem "$repo/src/Platform/Haptics" -Filter '*.cs' -File | ForEach-Object FullName)
        $sources+=@('MotionWasapi','DualSenseSdl','DualSenseOutput' | ForEach-Object {"$repo/src/Platform/Dccm/$_.cs"})
        $asm=& "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources
        $method=$asm.GetType("TwinCells.Tests.Offline.$class",$true).GetMethod($Case)
        $settings=[Collections.Generic.Dictionary[string,string]]::new()
        $ctx=[Activator]::CreateInstance($asm.GetType('TwinCells.Tests.Offline.TestContext'),[object[]]@($settings))
        $failed=0
        for ($i=1;$i -le $Repeat;$i++) {
            try {
                $method.Invoke($null,@($ctx))
                "PASS $Case trial=$i"
            } catch {
                "FAIL $Case trial=$i $($_.Exception.GetBaseException().Message)"
                $failed++
            }
        }
        exit [int]($failed -ne 0)
    }

    if ($Repeat -ne 1) {throw 'Use a fresh process for each Harmony replay'}
    if ($Mutant) {
        $copy=$private.FullName
        $null=[IO.Directory]::CreateDirectory("$copy/tests")
        $null=[IO.Directory]::CreateDirectory("$copy/build/gates")
        Copy-Item -LiteralPath "$repo/build/gates/Compile-InMemory.ps1" -Destination "$copy/build/gates"
        Copy-Item -LiteralPath "$repo/build/retarget-gameproxy.ps1" -Destination "$copy/build"
        Copy-Item -LiteralPath $tests -Destination "$copy/tests" -Recurse
        $tests="$copy/tests/offline"
        switch -Wildcard ($Case) {
            'Guardian' {
                Add-TestWork "$tests/fixtures/GuardianChecks.cs" 'for(int i=0;i<births;i++)Attach(' 'GC.KeepAlive(new byte[16]);'
            }
            '*Links' {
                Add-TestWork "$tests/fixtures/MobShaderCases.cs" 'long elapsed=Stopwatch.GetTimestamp()-start, bytes=' 'if(fresh && glowing && sample==7) GC.KeepAlive(new byte[16]);'
            }
            'RegistryScan' {
                Add-TestWork "$tests/hookhub/NativeMobIdentityScanTests.cs" 'var after = Counts();' 'if(name=="foreign postfix installed mid-scan") comparator.Invoke(null,new[]{candidates[1],probe});'
            }
            'TxWallet*' {
                Add-TestWork "$tests/fixtures/SharedLootWallet.cs" 'Ingress(server,reports[^1]);' 'Ingress(server,reports[^1]);'
            }
        }
    }

    $common=@('-Build',$Build,'-RefDir',$RefDir)
    switch -Wildcard ($Case) {
        'Guardian' { & "$PSHOME/pwsh.exe" -NoProfile -File "$tests/Test-Guardian.ps1" @common }
        'RegistryScan' { & "$PSHOME/pwsh.exe" -NoProfile -File "$tests/Run-MobAliasReplay.ps1" @common -RegistryScan }
        '*Links' {
            $previous=$env:DOTNET_TieredCompilation
            try {
                $env:DOTNET_TieredCompilation='0'
                & "$PSHOME/pwsh.exe" -NoProfile -File "$tests/Test-MobDraw.ps1" @common -ShaderFix4 $Case
            } finally { $env:DOTNET_TieredCompilation=$previous }
        }
        'TxWallet*' {
            if (!$HlbootDat) {throw 'Supply -HlbootDat for the wallet fixture'}
            if ($ReversePlayers) { $common+='-ReversePlayers' }
            & "$PSHOME/pwsh.exe" -NoProfile -File "$tests/Test-SharedLootGateway.ps1" @common -WorkDir "$private/gameplay" -HlbootDat $HlbootDat -Case $Case
        }
    }
    exit $LASTEXITCODE
} finally {
    $temp=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($private.Parent.FullName -ne $temp -or !$private.Name.StartsWith('tc-timing-') -or
        $private.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {throw 'unexpected timing scratch'}
    Remove-Item -LiteralPath $private.FullName -Recurse -Force
}
