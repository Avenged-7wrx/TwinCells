from pathlib import Path
import re,sys
evidence=Path(sys.argv[1])
baseline='--baseline' in sys.argv[2:]
def rows(case,pattern):
    return [s for s in (evidence/(case+'.log')).read_text(encoding='utf-8-sig').splitlines() if re.search(pattern,s)]
def checks(group,requirements):
    failed=[]
    for case,expr,count in requirements:
        actual=len(rows(case,expr))
        if actual!=count:failed.append(f'{case} expected={count} actual={actual} /{expr}/')
    print(('FAIL' if failed else 'PASS')+' '+group+' '+(' | '.join(failed) if failed else f'({len(requirements)} assertions)'))
    return not failed
tests={
'1-menu': [('Admission',r'mode=menu off .*applied=True grants=1 extraDeathPackets=0$',4),('Admission',r'mode=off across frames .*attempts=60 .*applied=True grants=1 extraDeathPackets=0$',4)],
'2-doors': [('BossRooms',r'witnessed=True physicalHP=0 bodyDone=True newCallbacks=0 locked=False rejectsRemoteOpen=False',9),('BossRooms',r'witnessed=False physicalHP=0 bodyDone=True newCallbacks=1 locked=False rejectsRemoteOpen=False',9)],
'3-successor':[('SameCell',r'^HOST .*distinctNative=True publishedKeysEqual=True',1),('SameCell',r'^SUCCESSOR .*lostAtFirstSnapshot=False nativeHP=71 nativeDestroyed=False servingActorIsNative=True servingHP=71 newCallbacks=0',2)],
'4-dracula':[('Switch',r'mode=(enabled throughout|enabled with rebuild|enable after native factory) liveRecipientIsCinematic=True originalHpBefore=53 originalHpAfter=0 originalDead=True retainedByScene=True .*newCallbacks=1',6),('Switch',r'mode=dead first join .*originalHpAfter=0 originalDead=True .*newCallbacks=1',2),('Switch',r'mode=dead after witness .*originalHpAfter=0 originalDead=True .*newCallbacks=0',2),('Switch',r'^SWITCH .*beforeVisible=True afterVisible=True afterSprite=True hp=53 destroyed=False .*bodyFrames=60/60 spriteFrames=60/60',2)],
'5-peer-options':[('PeerOptions',r'hostSync=False guestSync=True hostGiantRows=0 hostNativePartsActive=3 guestGiantPartsActive=3 guestNativeWaveWithoutHostRow=3',1),('PeerOptions',r'hostSync=True guestSync=True hostGiantRows=3 hostNativePartsActive=3 guestGiantPartsActive=3 guestNativeWaveWithoutHostRow=0',1)],
'6-weapon-award':[('LocalReward',r'guestWeaponQualified=True afterLocalNativeFinish=1 afterFirstHostReceipt=1 afterResends=1 sameList=True storedVampireKiller=1',2),('LocalReward',r'guestWeaponQualified=False afterLocalNativeFinish=0 afterFirstHostReceipt=1 afterResends=1 sameList=True storedVampireKiller=1',2)]}
passed=sum(checks(k,v) for k,v in tests.items())
print(f'review regressions {passed}/6; assertion failures={6-passed}')
if baseline:
    physical_red = {
        'disabled menu never requests a transfer': [('ColdAdmission',r'^COLD reward=W ticks=60 actualRegistry=False activationRequested=False$',1)],
        'first ticket is replaced while receiving': [('ColdHostOff',r'^COLD-GRANT reward=W applied=False count=0 extraDeathPackets=0 wireLines=3 wrongNonceRejected=True$',1)],
        'witnessed exits reject the remote opening': [('PhysicalBossRooms',r'witnessed=True .*newCallbacks=0 locked=True rejectsRemoteOpen=True',9)],
        'late successor is destroyed': [('PhysicalSameCell',r'includedAtFirstSnapshot=False .*lostAtFirstSnapshot=True nativeHP=0 nativeDestroyed=True servingActorIsNative=False servingHP=71',1)],
        'scene actor loses the live and dead rows': [('PhysicalSwitch',r'FORM Dooku mode=enable after native factory liveRecipientIsCinematic=False originalHpBefore=100 originalHpAfter=100 originalDead=False',1)],
        'host emits a valid captured world': [('PhysicalPeerOptions',r'^HOST-CAPTURE stampedID=True generation=75043644 graphHash=True manifestHash=True nativeParts=3$',1)],
        'mixed options suppress both native fights': [('PhysicalPeerOptions',r'PHYSICAL-PEERS hostActive=3 rows=0 .*guestOption=True before=0 after=0 wave=0 frames=180',1)],
        'local and remote weapon kill append twice': [('PhysicalLocalReward',r'syncAtReceipt=True guestWeaponQualified=True afterLocalNativeFinish=1 afterFirstHostReceipt=2 afterResends=2 sameList=True storedVampireKiller=2',1)],
        'registration loses the host spawn key': [('PhysicalNativeOrder',r'beforeLevel=2 distinctIDs=5001/5002 sameKnownKey=False hostGC=1',1)],
    }
    reproduced=all([checks(name,cases) for name,cases in physical_red.items()])
    sys.exit(1 if passed==0 and reproduced else 2)
assert passed==6
keep={
'cold wire after menu':[('ColdAdmission',r'COLD-GRANT .*applied=True count=1 extraDeathPackets=0 wireLines=3 wrongNonceRejected=True',4)],
'actual registration, native update, post-update and GC':[('NativeOrder',r'beforeLevel=2 distinctIDs=5001/5002 sameKnownKey=True hostGC=1',1),('NativeOrder',r'together=False survivor=True same=True hp=71 heldDispatches=0 activeDispatches=[1-9]\d* collectedControl=True',1),('NativeOrder',r'together=True survivor=True same=True hp=71 .*activeDispatches=[1-9]\d* collectedControl=True',1)],
'physical doors':[('PhysicalBossRooms',expr,n) for _,expr,n in tests['2-doors']],
'physical forms':[('PhysicalSwitch',expr,n) for _,expr,n in tests['4-dracula']],
'physical successor':[('PhysicalSameCell',expr,n) for _,expr,n in tests['3-successor']],
'native registration and GC on negotiated wire':[('PhysicalNativeOrder',r'^ORDER-ARCHER .*survivor=True same=True hp=71 .*collectedControl=True',2)],
'physical Vampire Killer list':[('PhysicalLocalReward',expr,n) for _,expr,n in tests['6-weapon-award']],
'host-produced ID, graph and manifest':[('PhysicalPeerOptions',r'^HOST-CAPTURE stampedID=True generation=75043644 graphHash=True manifestHash=True nativeParts=3$',1)],
'negotiated mixed-option boss fight':[('PhysicalPeerOptions',r'PHYSICAL-PEERS hostActive=3 rows=0 hostFlag=True guestOption=True before=3 after=3 wave=3 frames=180',1)],
'host off / guest on':[('ColdHostOff',r'COLD-GRANT .*applied=True count=1 extraDeathPackets=0 wireLines=3 wrongNonceRejected=True',4)],
}
assert all([checks(k,v) for k,v in keep.items()])
