function Get-BuiltPoseSource([string]$path) {
    $pdb = [IO.File]::OpenRead("$Build/mod/TwinCells/TwinCells.pdb")
    try {
        $provider = [Reflection.Metadata.MetadataReaderProvider]::FromPortablePdbStream($pdb)
        $reader = $provider.GetMetadataReader()
        $document = $reader.Documents | ForEach-Object { $reader.GetDocument($_) } |
            Where-Object { $reader.GetString($_.Name).EndsWith("/$path") }
        $expected = [Convert]::ToHexString($reader.GetBlobBytes($document.Hash))
    } finally { if ($provider) { $provider.Dispose() }; $pdb.Dispose() }

    $bytes = [IO.File]::ReadAllBytes("$repo/$path")
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -cne $expected) {
        # Red/green replay may select the committed baseline while the candidate is in the checkout.
        $built = Get-Content -Raw -LiteralPath "$Build/build.json" | ConvertFrom-Json
        $commits = @($built.commit)
        # A delivery built just before committing identifies its parent in build.json.
        if ($built.dirty) { $commits += 'HEAD' }
        foreach ($commit in $commits) {
            $proc = [Diagnostics.ProcessStartInfo]::new('git')
            $proc.UseShellExecute = $false
            $proc.RedirectStandardOutput = $true
            foreach ($arg in '-C',$repo,'cat-file','--filters',("${commit}:$path")) { $proc.ArgumentList.Add($arg) }
            $child = [Diagnostics.Process]::Start($proc)
            $buffer = [IO.MemoryStream]::new()
            try {
                $child.StandardOutput.BaseStream.CopyTo($buffer)
                $child.WaitForExit()
                $bytes = $buffer.ToArray()
                if (!$child.ExitCode -and [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -ceq $expected) {
                    return [Text.Encoding]::UTF8.GetString($bytes)
                }
            } finally { $child.Dispose(); $buffer.Dispose() }
        }
        throw "Pose fixture source does not match the selected portable PDB: $path"
    }
    [Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF)
}

# Run the production swap and its finally block against ordinary CLR sprites.
# Only the HashLink property storage is replaced. No native constructor or bow runs here.
function Test-KingWeaponPose {
    $source = Get-BuiltPoseSource 'legacy/Ghost/KingWeapon/KingWeaponSupport.cs'
    $nodes = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source).GetRoot().DescendantNodes()
    $frame = $nodes | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.StructDeclarationSyntax] -and $_.Identifier.Text -ceq 'KingWeaponRuntimeFrame' }
    $scope = $nodes | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] -and $_.Identifier.Text -ceq 'WithKingContextCore' }
    Add-Type -TypeDefinition @"
#nullable enable
using System;
public static class WeaponPoseFixture {
    class HSprite {
        double _x;
        public bool retired;
        public double y;
        public double x {
            get => _x;
            set { if (retired) throw new ObjectDisposedException("ghost"); _x = value; }
        }
    }
    class Level {}
    class Team {}
    class Hero {
        public HSprite? spr;
        public Level? _level;
        public Team? _team;
        public int cx, cy, dir;
        public double xr, yr, dx, dy;
    }
    class KingSkin : Hero {}
    static int _contextDepth;
    static KingSkin? _currentContextSource;
    static class Swap {
        $frame
        $scope
        internal static bool Run() {
            var localSprite = new HSprite { x = 207, y = 145 };
            var ghostSprite = new HSprite { x = 22, y = 14 };
            var local = new Hero { spr = localSprite, cx = 8, cy = 6 };
            var ghost = new KingSkin { spr = ghostSprite, cx = 2, cy = 3, xr = .5, yr = .25 };
            bool sawRaw = false;
            try {
                WithKingContextCore(local, ghost, () => {
                    sawRaw = local.spr == ghostSprite && local.spr.x == 60 && local.spr.y == 78 &&
                        local.cx == ghost.cx && local.yr == ghost.yr;
                    throw new InvalidOperationException("end replay");
                });
            } catch (InvalidOperationException) {}
            if (!sawRaw || ghostSprite.x != 22 || ghostSprite.y != 14 || local.spr != localSprite ||
                local.cx != 8 || local.cy != 6 || localSprite.x != 207 || localSprite.y != 145 ||
                _contextDepth != 0 || _currentContextSource != null) return false;
            try { WithKingContextCore(local, ghost, () => ghostSprite.retired = true); }
            catch (ObjectDisposedException) {}
            return local.spr == localSprite && local.cx == 8 && local.cy == 6 &&
                _contextDepth == 0 && _currentContextSource == null;
        }
    }
    public static bool Run() => Swap.Run();
}
"@
    [WeaponPoseFixture]::Run()
}
