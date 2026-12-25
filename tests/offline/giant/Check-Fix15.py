"""Assert the review outcomes against either loaded DLL using the same observations."""
from pathlib import Path
import sys

root = Path(sys.argv[1])
failed = 0


def check(label, case, prefix, count, predicate):
    global failed
    lines = (root / f"{case}.log").read_text(encoding="utf-8-sig").splitlines()
    rows = [(n, dict(token.split("=", 1) for token in line.split()[1:] if "=" in token))
            for n, line in enumerate(lines, 1) if line.startswith(prefix + " ")]
    if len(rows) != count:
        raise ValueError(f"{case}: expected {count} {prefix} observations, got {len(rows)}")
    bad = [n for n, row in rows if not predicate(row)]
    failed += bool(bad)
    print(f"{'FAIL' if bad else 'PASS'} {label}: {count - len(bad)}/{count} {case}.log; failing lines {bad}")


for case in ("RestoredAwards", "HostDisabledRestoredAwards"):
    check("Vampire Killer save/load", case, "RESTORED-V", 8,
          lambda r: r["replaced"] == r["reload"] and all(r[k] == "1" for k in
              ("savedCount", "beforeFinish", "afterNativeFinish", "afterSnapshot", "creditsApiCalls")))
check("Vampire Killer cold ledger", "ColdAwardLedger", "COLD-LEDGER", 4,
      lambda r: all(r[k] == "1" for k in ("restored", "afterFirst", "afterBoth", "creditsApiCalls")))
check("Vampire Killer credits and late receipt", "CreditsReceipt", "CREDITS", 4,
      lambda r: r["creditsApiCalls"] == r["firstList"] == ("0" if r["wireBeforeLocal"] == r["qualified"] == "False" else "1")
      and r["queuedInNewList"] == r["afterSnapshot"] == str(1 - int(r["creditsApiCalls"]))
      and r["listReplaced"] == "True" and r["pendingDeaths"] == "0")
check("Native Hand and Death awards", "NativeLocalRewards", "NATIVE-LOCAL", 18,
      lambda r: r["second"] == r["afterDuplicate"] == "1"
      and r["catApiRequests" if r["marker"] == "C" else "nativeWrites"] == "1")
check("Cinematic menu receipts", "CineMenuReceipt", "CINE-MENU", 16,
      lambda r: r["acceptedQueued"] == r["immediate"] == r["after180"] == r["afterSnapshot"] == "1")
check("Authority notice receipts", "NoticeBetweenFrames", "NOTICE", 16,
      lambda r: r["accepted"] == r["queuedBefore"] == r["beforeOffSnapshot"] == r["hostOffSnapshotMarker"] == r["afterOffSnapshot"] == "1"
      and r["queuedAfterNotice"] == "0" and r["immediate"] == str(int(r["frameFirst"] == "True")))
check("Notice, menu rollback and obsolete tickets", "ReceiptToggleOrders", "RECEIPT-TRANSITION", 64,
      lambda r: r["beforeSnapshot"] == r["afterStale"] == r["final"] == str(int(r["order"] != "different-branch")))
check("Time Keeper physical door and Purple seal", "ActualDoorOrder", "PHYSICAL-DOOR", 4,
      lambda r: r["acceptedFirstOpen"] == "True" and r["bossHp"] == "0" and r["callbacks"] == "1"
      and all(r[k] == "False" for k in ("sealedAfter180", "closedBeforeRetry", "finalClosed", "sealSpriteStillAttachedToDoor")))
check("Time Keeper delayed seal with both open orders", "DelayedKeeperDoorOrder", "DELAYED-KEEPER", 4,
      lambda r: r["hp"] == "0" and r["callbacks"] == "1" and
      all(r[k] == "False" for k in ("locked", "closedBeforeRetry", "closed", "sealFx")))
check("Concierge seal through staggered registration", "LateClone", "LATE-CLONE", 8,
      lambda r: r["primaryHp"] == "0" and r["cloneHp"] == "100" and r["callbacksBeforeLast"] == "1"
      and all(r[k] == "True" for k in ("lockedBeforeBirth", "rejectsOpenBeforeBirth", "sameClone", "lockedAfter180", "closedAtReceipt", "closedAfter180", "siblingGC")))
check("Concierge native activation while sibling lives", "LateClone", "HOST-CLOSED", 8,
      lambda r: r["receivedCloseCalls"] == "1" and r["manualNativeOpens"] == "0"
      and all(r[k] == "True" for k in ("closedOnReceipt", "lockedOnReceipt", "afterManualClosed", "afterManualLocked")))
check("Concierge final death after staggered registration", "LateClone", "LAST-CLONE", 8,
      lambda r: r["hp"] == "0/0" and r["locked"] == "False" and r["callbacks"] == "2")
check("Standard nested Concierge factory", "StandardCloneFactory", "STANDARD-CLONE", 5,
      lambda r: r["callbacksBetweenFactoryCalls"] == r["primaryHp"] == "0" and r["cloneHp"] == "100"
      and r["cloneCanonical"] == r["locked"] == r["closed"] == r["bystanderAlive"] == "True" and r["callbacks"] == "1")
check("Standard nested Concierge final death", "StandardCloneFactory", "STANDARD-LAST", 5,
      lambda r: r["hp"] == "0/0" and r["locked"] == r["closed"] == "False" and r["callbacks"] == "2")
for case, local in (("ContinuousWave", "0/0"), ("RetainedWave", "4/4")):
    check("Conjunctivius native part identity and GC", case, "WAVE-REPEAT", 8,
          lambda r: r["bound"] == "3/3" and r["activeSame"] == "3/3"
          and r["nativeIdConfirmed"] == r["siblingGC"] == "True" and r["localGone"] == local
          and r["currentLive"] == "3/3"
          and r["originalLive"] == ("0/3" if r["order"] == "option" else "3/3")
          and r["newRegistrations"] == r["nativeDisposals"] == r["originalDestroyed"]
          == ("3" if r["order"] == "option" else "0"))
check("Dracula delayed form binding", "DelayedFormBind", "DELAYED-FORM", 4,
      lambda r: r["visible"] == "180/180" and r["after12"] == r["afterBind"] == r["same"] == "True")
check("Completed-room idle native door traversal", "CompletedDoorReads", "DOOR-TRAVERSAL", 6,
      lambda r: r["frames"] == "1200" and r["classLookups"] == r["nativeDoorElements"] == "0")
sys.exit(bool(failed))
