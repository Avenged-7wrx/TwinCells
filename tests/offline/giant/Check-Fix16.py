"""Verify the native observations, including the failing rows on 79e4e55."""
from pathlib import Path
import sys

root = Path(sys.argv[1])
baseline = "--baseline" in sys.argv[2:]
failed = False


def all_are(row, value, *fields):
    return all(row[field] == value for field in fields)


def check(case, prefix, count, dimensions, predicate, expected_failure=lambda row: False):
    global failed
    log = root / f"{case}.log"
    rows = []
    for line_number, line in enumerate(log.read_text(encoding="utf-8-sig").splitlines(), 1):
        if line.startswith("WIRE-ERROR [MobSync] frame exception contained"):
            raise ValueError(f"{log}:{line_number}: {line}")
        if line.startswith(prefix + " "):
            rows.append((line_number, dict(token.split("=", 1) for token in line.split()[1:])))
    keys = {tuple(row[key] for key in dimensions.split()) for _, row in rows}
    if len(rows) != count or len(keys) != count:
        raise ValueError(f"{log}: expected {count} distinct {prefix} observations")
    bad = [number for number, row in rows if not predicate(row)]
    expected = [number for number, row in rows if baseline and expected_failure(row)]
    failed |= bad != expected
    print(f"{'PASS' if bad == expected else 'FAIL'} {case}: {count - len(bad)}/{count}; failing lines {bad}; expected {expected}")


def mixed(row):
    return row["hostOn"] != row["guestOn"]


check("DisconnectGuardFinish", "DISCONNECT-GUARD", 4, "hostOn qualified",
      lambda r: mixed(r) and all_are(r, "1", "before", "noPersistRestores", "pendingAfterFinish", "apiIfConsumed")
      and all_are(r, "True", "netCleared", "sameList")
      and r["savePending"] == "False" and r["checkpointProbeCalls"] == "0",
      lambda r: r["qualified"] == "True")
check("DisconnectAtFinish", "DISCONNECT-FINISH", 8, "hostOn disconnected localQualified",
      lambda r: mixed(r) and all_are(r, "1", "pending", "payoutIfConsumed") and r["sameArrayAtFinish"] == "True"
      and r["checkpoint"] == ("1" if r["disconnected"] == "True" else "-1"),
      lambda r: all_are(r, "True", "disconnected", "localQualified"))
check("DisconnectSaveRetry", "DISCONNECT-RETRY", 4, "hostOn qualified",
      lambda r: mixed(r) and all_are(r, "1", "firstRejectedCount", "pendingAfterFinish", "retries",
                                   "savedCount", "restoredCount", "connectedCreditsCalls")
      and all_are(r, "True", "sameDescriptor", "changedConnection"),
      lambda r: r["qualified"] == "True")
check("CatAcrossLoad", "CAT-LOAD", 16, "hostOn reconnect wireFirst localCat",
      lambda r: mixed(r) and r["totalRequests"] == "1" and r["sameDescriptor"] == "True"
      and r["changedConnection"] == r["reconnect"]
      and r["firstRequests"] == str(int("True" in (r["wireFirst"], r["localCat"])))
      and r["hpAtBoundary"] == "100",
      lambda r: all_are(r, "True", "reconnect", "localCat"))
check("LastCreditsPayout", "LAST-PAYOUT", 10, "hostOn qualified arrival",
      lambda r: mixed(r) and r["stopped"] == "True" and all_are(r, "1", "nativeRequests180", "afterResend")
      and r["pendingOnReplacedArray"] == "0",
      lambda r: r["qualified"] == "False" and r["arrival"] == "after-stop")
check("PaidAcrossLoad", "PAID-LOAD", 8, "hostOn reconnect localQualified",
      lambda r: mixed(r) and all_are(r, "0", "afterResendPending", "savedCount")
      and all_are(r, "1", "nativeBeforeAnotherPayout", "ifConsumedTotalCalls")
      and r["firstPayout"] == str(int(r["localQualified"] == "True"))
      and r["sameDescriptor"] == "True" and r["changedConnection"] == r["reconnect"],
      lambda r: r["reconnect"] == "True" or r["localQualified"] == "False")
check("KeeperRestoredDoorState", "DOOR-RESTORE", 2, "restoreBeforeAdmission",
      lambda r: r["bossHp"] == "0" and r["callbacks"] == "1"
      and all_are(r, "False", "locked180", "closed180", "afterFreshLocked", "afterFreshClosed"),
      lambda r: r["restoreBeforeAdmission"] == "False")
check("HostOptionAtLethal", "HOST-LETHAL", 5, "toggle",
      lambda r: r["hostOnAtSnapshot"] != r["guestOn"] and r["accepted"] == "True"
      and all_are(r, "1", "hostLocal", "guestQualifiedPayout")
      and all_are(r, str(int(r["toggle"] in ("after-death", "enabled"))),
                  "hostRows", "terminalMarkers", "guestPendingBeforeLocal"))
check("RetiredOnOtherLevel", "RETIRE-BRANCH", 32, "marker guestOn replacePhysicalLevel worldFirst",
      lambda r: all_are(r, str(int(r["replacePhysicalLevel"] == "False")),
                        "afterFrame", "afterReturnAndStale", "expected"))
check("HostAwardRuns", "HOST-AWARD-RUN", 2, "hostOn",
      lambda r: all_are(r, "1", "retainedCat", "retainedVampire", "pendingBeforeNewPayout")
      and r["pendingAfterReplay"] == "0" and all_are(r, "2", "newCatTotal", "newVampireTotal"),
      lambda r: True)
check("UnwrittenAwardAcrossLoad", "UNWRITTEN-AWARD", 4, "hostOn snapshotBeforeStop",
      lambda r: mixed(r) and all_are(r, "0", "restored", "pending") and all_are(r, "1", "atStop", "afterResend"),
      lambda r: True)
if not baseline:
    check("HostAwardRestart", "HOST-AWARD-RESTART", 8, "hostOn synchronized creditsFirst",
          lambda r: r["sameLaunch"] == "True" and r["sameNativeId"] == r["synchronized"]
          and all_are(r, "0", "firstRequests", "secondBeforeCredits")
          and r["firstPending"] == str(int(r["creditsFirst"] == "False"))
          and all_are(r, str(int(r["creditsFirst"] == "True")), "secondPending", "secondAtCredits"))
    check("CrossModeCarry", "CROSS-MODE", 16, "role scenario hostOn sameRunId",
          lambda r: all_are(r, "0", "firstRequests", "killRequests")
          and r["firstPending"] == str(int(r["scenario"] != "credits-stopped"))
          and all_are(r, str(int(r["scenario"] == "credits-stopped")), "pendingBeforeCredits", "creditsRequests"))
sys.exit(failed)
