function Test-PartnerSprite {
    $fixture=[IO.File]::ReadAllText("$PSScriptRoot/PartnerSpriteFixture.cs")
    foreach ($pair in @(
        @('legacy/ModEntry/ModEntry.GhostSync.cs','SpriteFade','PlaceMotionSprite','DialogDownPose','FinishDialogPoses'),
        @('legacy/Ghost/GhostKing.cs','CollisionReader'),
        @('legacy/Ghost/Kinghead.cs','ApplyMotionFade','HideDialogHead')
    )) {
        $source=Get-BuiltPoseSource $pair[0]
        $nodes=[Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source).GetRoot().DescendantNodes()
        foreach($name in $pair[1..($pair.Count-1)]) {
            $member=@($nodes | Where-Object { ($_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] -or
                $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.StructDeclarationSyntax]) -and $_.Identifier.Text -ceq $name })
            if($member.Count -eq 1){ $body=$member[0].ToString() }
            elseif($name -eq 'ApplyMotionFade' -and !$member.Count){$body=''} # inherited body fade
            else {throw "Missing or ambiguous member $name in $($pair[0])"}
            $fixture=$fixture.Replace("/*$name*/",$body)
        }
    }
    $ghost=Get-BuiltPoseSource 'legacy/ModEntry/ModEntry.GhostSync.cs'
    $head=Get-BuiltPoseSource 'legacy/Ghost/Kinghead.cs'
    Check ($ghost.Contains('new dc.h2d.Object(client.spr)') -and $ghost.Contains('newHead.init(localLevel, attachRoot,') -and
        $head.Contains('headParticleContainer = new dc.h2d.Object(fromUI)') -and
        $head.Contains('headContainer = new dc.h2d.Object(headSprite)')) 'fixture parent chains match both built Kinghead branches and their caller'
    Add-Type -TypeDefinition $fixture -WarningAction SilentlyContinue -CompilerOptions '/nowarn:0649,8632,0169'
    foreach($case in 'Collision','Alpha','Replacement','WorldHead','DialogPose'){
        try {[PartnerSpriteFixture]::$case(); Check $true "sprite adapter $case"}
        catch {Check $false "sprite adapter $case - $($_.Exception.GetBaseException().Message)"}
    }
    $null=[PartnerSpriteFixture]::DialogFrames(3000)
    $steady=[PartnerSpriteFixture]::DialogFrames(120000)
    Check ($steady -eq 0) "downed dialog pose in 120000 warmed managed frames allocatedBytes=$steady"
    $null=[PartnerSpriteFixture]::Allocations(3000)
    $bytes=[PartnerSpriteFixture]::Allocations(120000)
    Check ($bytes -eq 0) "sprite, world-head and collision adapters in 120000 warmed managed frames allocatedBytes=$bytes"
}
