"""Check the observable outcomes of the independent, negotiated game-order replays."""
from pathlib import Path
import sys

root = Path(sys.argv[1])
failed = 0


def records(case, prefix, count):
    lines = (root / (case + ".log")).read_text(encoding="utf-8-sig").splitlines()
    rows = [dict(token.split("=", 1) for token in line.split()[1:] if "=" in token)
            for line in lines if line.startswith(prefix + " ")]
    if len(rows) != count:
        raise ValueError(f"{case}: expected {count} {prefix} records, got {len(rows)}")
    return rows


def check(label, results):
    global failed
    result = list(results)
    failures = [i + 1 for i, ok in enumerate(result) if not ok]
    failed += bool(failures)
    print(f"{'FAIL' if failures else 'PASS'} {label}: {len(result)-len(failures)}/{len(result)}; failed rows {failures}")


waves = []
for case, width in [("NativeSkillThree", 3), ("NativeSkillFour", 4)]:
    rows = records(case, "REGISTERED-WAVE", 3)
    assert {r["order"] for r in rows} == {"native/wire", "wire/native", "off-native/menu-on/wire"}
    for r in rows:
        gated = r["order"] != "off-native/menu-on/wire"
        waves.append(r["throughSkillHook"] == r["exactOwner"] == r["siblingGC"] == "True"
                     and r["skillBlocked"] == str(gated) and int(r["skillCallbacks"]) == int(not gated)
                     and int(r["hostRows"]) == int(r["terminalCallbacks"]) == width
                     and int(r["distinctBeforeDeaths"]) == int(r["registrationsBeforeLevel"]) == (width if gated else 2 * width)
                     and r["hostSurvivors"] == r["localSurvivors"] == r["unkeyed"] == r["dispatched"] == "0")
r, = records("ConnectedHostWaves", "MIXED-WAVE", 1)
waves.append(r["sameConnection"] == r["guestOptionConstant"] == r["hostMenuOffThenOn"] == r["exactBoss"] == r["siblingGC"] == "True"
             and r["hostRows"] == r["hostDead"] == r["localDuringOff"] == r["newCallbacks"] == "4"
             and r["localSurvivors"] == r["dispatched"] == "0")
check("Conjunctivius", waves)
duo = records("DualConcierge", "CONCIERGES", 2)
assert {r["primaryFirst"] for r in duo} == {"True", "False"}
check("Dual Concierge", (r["hp"] == "0,0" and r["witnessed"] == "2" and r["newCallbacks"] == "0"
                         and r["living"] == r["locked"] == r["rejectsRemoteOpen"] == "False" for r in duo))
door = records("LateSeal", "LATE-SEAL", 2)
assert {r["order"] for r in door} == {"seal/snapshot", "snapshot/seal"}
check("Time Keeper", (r["hp"] == "0" and r["destroyed"] == "True" and r["callbacks"] == "1"
                      and r["living"] == r["locked"] == r["rejectsRemoteOpen"] == "False" for r in door))
form = records("FormReveal", "FIRST-FORM", 4)
assert len({(r["hostLiveBeforeReveal"], r["disabledBy"]) for r in form}) == 4
check("Dracula reveal", (r["bodyFrames"] == r["spriteFrames"] == "180/180" and r["destroyed"] == "False"
                         and r["retainedCinematic"] == "True" and int(r["hp"]) > 0 for r in form))
award = records("AwardOrder", "AWARD", 4)
assert len({(r["order"], r["guestQualified"]) for r in award}) == 4
check("Vampire Killer", (int(r["first"]) == int(r["order"] == "wire/local" or r["guestQualified"] == "True")
                         and r["second"] == r["afterDuplicate"] == "1" for r in award))
live = records("PlayingRewards", "PLAYING", 8)
fresh = records("PlayingRewards", "REFRESH", 8)
assert {(r["reward"], r["guestOn"]) for r in live} == {(k, g) for k in "WTCV" for g in ("True", "False")}
check("Live rewards", (r["complete"] == "True" and r["wireAccepted"] == r["queuedBefore"] == r["grantsAfter180"] == "1"
                       and r["queuedAfter"] == "0" for r in live))
check("Snapshot resends", (r["grantsAfterFreshEpoch"] == "1" and r["queued"] == "0" for r in fresh))
sys.exit(bool(failed))
