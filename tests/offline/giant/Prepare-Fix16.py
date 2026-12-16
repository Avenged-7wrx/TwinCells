"""Replay the review's native slices through their newly installed hook boundaries."""
from pathlib import Path
import shutil
import sys

review, stage = map(Path, sys.argv[1:3])
controls = stage / "controls"
controls.mkdir(parents=True, exist_ok=True)
# The archived runner names the original development checkout. Use this checkout's fixtures.
runner = (review / "Test-ReviewOrder.ps1").read_text(encoding="utf-8-sig")
root_line = next((line for line in runner.splitlines() if line.startswith('$repo = "') and line.endswith('-giant"')), "\0")
if runner.count(root_line) != 1:
    raise ValueError("Expected the pinned review runner repository root")
repo = Path(__file__).resolve().parents[3].as_posix().replace("'", "''")
# MobDrawNative is partial in Beta 1. Share the same field and shader adapters as Test-Fix14.
files = next(line.strip() for line in Path(__file__).with_name("Test-Fix14.ps1").read_text(encoding="utf-8-sig").splitlines()
             if "'MobDrawNative','MobVertexProgram'" in line)
runner = runner.replace("'MobDrawNative','MobVertexProgram','BossPartActivationChecks','BossPartFactoryOrderingChecks') |", files)
(stage / "Test-ReviewOrder.ps1").write_text(runner.replace(root_line, f"$repo = '{repo}'"), encoding="utf-8")
shutil.copyfile(review / "Vary-ReviewOrder.py", stage / "Vary-ReviewOrder.py")
for source in (review / "controls").glob("*.cs"):
    shutil.copyfile(source, controls / source.name)
shutil.copyfile(Path(__file__).with_name("Fix16HostAwards.cs"), controls / "Fix16HostAwards.cs")


def bind(name, before, after):
    source = controls / name
    text = source.read_text(encoding="utf-8-sig")
    if text.count(before) != 1:
        raise ValueError(f"{name}: expected one pinned engine boundary")
    source.write_text(text.replace(before, after), encoding="utf-8")


bind("RewardLifetime.cs",
     "        GiveCreditsAchievements();\n        credits.destroyed = true;",
     "        NativeCreditsStop(credits, target =>\n"
     "        {\n"
     "            GiveCreditsAchievements();\n"
     "            target.destroyed = true;\n"
     "        });")
# Preserve the historical fixture for the fix 15 comparison. The current
# reconnect control recreates transport and reloads the same native run.
if "--baseline" not in sys.argv[3:]:
    bind("RewardLifetime.cs",
         "        try { RecreateClientRoom(true, false); }",
         "        try { RecreateClientRoom(false, false); }")
for filename, reason in [
    ("RewardLifetime.cs", "new cat history"),
    ("RewardLifetime.cs", "new credits control"),
    ("PaidAcrossLoad.cs", "new paid reload case"),
    ("DisconnectGuardFinish.cs", "new real disconnect guard case"),
    ("DisconnectAndDoor.cs", "new disconnect history"),
    ("HostOptionAndEpoch.cs", "new independent host"),
    ("HostOptionAndEpoch.cs", "independent guest endpoint"),
]:
    boundary = f'            Call("ResetForFullGameDispose", "{reason}");'
    bind(filename, boundary, boundary + "\n            BeginIndependentAwardRun();")
bind("DisconnectAndDoor.cs",
     "        Bit(62, 144, savedLock, value => door.locked = value);\n"
     "        Bit(88, 146, savedClosed, value => door._closed = value);",
     "        NativeBossDoorRestore(door, (target, _) =>\n"
     "        {\n"
     "            Bit(62, 144, savedLock, value => target.locked = value);\n"
     "            Bit(88, 146, savedClosed, value => target._closed = value);\n"
     "        });")
