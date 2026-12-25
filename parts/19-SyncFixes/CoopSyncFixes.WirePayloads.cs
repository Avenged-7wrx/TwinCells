using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using DeadCellsMultiplayerMod;

public sealed partial class CoopSyncFixes
{
    // The ordered inbox still owns the original line, its byte charge and all barriers.
    // Keep only detached parser results in receive order per physical connection. No
    // WireReceiveScope or DecodedMobTraffic crosses threads. REG can pass a parked
    // prefix at a boss fence and has no DecodedMobTraffic field. MOVE never queues.
    private sealed class WireOrdered
    {
        private static readonly ConditionalWeakTable<TwinCells.Network.ReceiveInbox,WireOrdered> Readers=new();
        private readonly Queue<WireDecoded> ready=new();
        private readonly Queue<WireDecoded> parked=new();
        private readonly Stack<List<NetNode.MobStateSnapshot>> spare=new();
        private long generation;

        internal static void Read(NetNode net,string line,int? sender)
        {
            var inbox=net.OrderedMobInbox(line,net.IsHost?sender:1,out var domain);
            if(inbox==null || !DecodeWire(line,out var ticket,out var inner))return;
            var reader=Readers.GetValue(inbox,static _=>new WireOrdered());
            // Never hold either monitor across a parser (including a nested Harmony call).
            var decoded=new WireDecoded{Line=line,Inner=inner,Ticket=ticket};
            decoded.Decode(net.IsHost?sender:1,net.IsHost,reader);
            decoded.BeforeAdmission=inbox.GameplayBoundary;
            lock(reader.ready)
            {
                // PAIR may retire a queued prefix without invoking the wire hook.
                // Bound speculative storage by the inbox limit plus the active callback.
                if(reader.generation!=domain || reader.ready.Count+reader.parked.Count>=16385)
                {
                    while(reader.ready.TryDequeue(out var old))old.Discard(reader);
                    while(reader.parked.TryDequeue(out var held))held.Discard(reader);
                    reader.generation=domain;
                }
                reader.ready.Enqueue(decoded);
            }
        }

        // Only the two FIFO heads are eligible. On an exceptional ordering change,
        // inspect the raw inbox outside our lock. A skipped callback must not pin
        // the next result, and a direct/nested call cannot consume a queued prefix.
        private bool Take(TwinCells.Network.ReceiveInbox inbox,long domain,string line,out WireDecoded result)
        {
            result=default;
            bool inspectParked=true;
            while(true)
            {
                WireDecoded head;
                Queue<WireDecoded> source;
                lock(ready)
                {
                    if(generation!=domain)return false;
                    source=inspectParked && parked.Count!=0?parked:ready;
                    if(!source.TryPeek(out head))return false;
                    if(ReferenceEquals(head.Line,line))return source.TryDequeue(out result);
                    if(source==parked && ready.TryPeek(out var live) && ReferenceEquals(live.Line,line))
                        return ready.TryDequeue(out result);
                }
                var pending=inbox.PendingMobLine(head.Line,head.BeforeAdmission,out var held);
                if(pending && source==parked){inspectParked=false;continue;}
                if(pending && !held)return false;
                lock(ready)
                {
                    if(generation!=domain || !source.TryPeek(out var current) ||
                        !ReferenceEquals(current.Line,head.Line))return false;
                    if(held){parked.Enqueue(ready.Dequeue());inspectParked=false;}
                    else source.Dequeue().Discard(this);
                }
            }
        }

        internal static bool Prepare(NetNode net,string line,int? sender,out WireTicket ticket,out string inner,
            out WireReceiveScope scope,out int kind)
        {
            WireDecoded decoded=default;
            WireOrdered? owner=null;
            if(!TwinCells.Network.ReceiveLog.ReaderArrival.HasValue &&
                net.OrderedMobInbox(line,sender,out var domain) is { } inbox &&
                Readers.TryGetValue(inbox,out var reader) && reader.Take(inbox,domain,line,out decoded))
            {
                owner=reader;
            }
            if(owner==null)
            {
                // Immediate moves, direct calls and any missing speculative result.
                if(!DecodeWire(line,out decoded.Ticket,out decoded.Inner))
                {scope=null!;ticket=null!;inner=null!;kind=0;return false;}
                decoded.Decode(sender,net.IsHost,null);
            }
            // Both paths require DecodeWire success, even for an invalid payload.
            ticket=decoded.Ticket!;inner=decoded.Inner!;
            scope=CsfWireLocal.Get().TakeScope();
            kind=decoded.HandOff(scope,owner);
            return true;
        }

        internal List<NetNode.MobStateSnapshot> Rent()
        {
            lock(spare)if(spare.TryPop(out var list))return list;
            return new();
        }

        internal void Return(List<NetNode.MobStateSnapshot> list)
        {
            list.Clear();
            if(list.Capacity<=256)lock(spare)spare.Push(list);
        }
    }

    // Value storage in the FIFO. A failed parse has kind zero even if a decoder
    // filled part of its list. Only the synchronous prefix owns the apply buffer.
    private struct WireDecoded
    {
        internal string Line,Inner;
        internal long BeforeAdmission;
        internal WireTicket Ticket;
        private int kind;
        private List<NetNode.MobStateSnapshot> states,binary;
        private List<NetNode.MobMoveSnapshot> moves;
        private List<NetNode.MobHit> hits;
        private List<NetNode.MobAttack> attacks;
        private List<NetNode.MobDraw> draws;
        private MobMoveBinary.Anim anim;
        private NetNode.MobAttack attack;
        private NetNode.MobDie die;

        internal void Decode(int? sender,bool host,WireOrdered? owner)
        {
            try
            {
                var separator=Inner.IndexOf('|');if(separator<=0)return;
                var tag=CsfWireParsers.Kind(Inner,separator);
                if(tag==0 || tag==5){kind=tag;return;}
                var stop=Inner.Length;
                while(stop>separator+1 && (Inner[stop-1]=='\r' || Inner[stop-1]=='\n'))stop--;
                if(tag>=10)
                {
                    // Movement goes to a guest only.
                    if(!host && CsfWireParsers.Motion(tag,Inner.AsSpan(separator+1,stop-separator-1),out moves,out anim))kind=tag;
                    return;
                }
                var payload=Inner.Substring(separator+1,stop-separator-1);
                switch(tag)
                {
                    case 1:states=CsfWireParsers.States(payload);break;
                    case 3:if(!CsfWireParsers.Combat(payload,host,sender,out hits,out attacks))return;break;
                    case 4:
                        states=binary=owner==null?CsfWireLocal.Get().TakeStates():owner.Rent();
                        if(!CsfWireParsers.Binary(payload,states))return;
                        break;
                    case 6:if(!CsfWireParsers.Attack(payload,out attack))return;break;
                    case 8:if(!CsfWireParsers.Die(payload,sender,host && sender.HasValue,out die))return;break;
                    case 9:if(!CsfWireParsers.Draw(payload,sender,host && sender.HasValue,out draws))return;break;
                }
                kind=tag;
            }
            catch{kind=0;}
        }

        internal void Discard(WireOrdered owner)
        {
            if(binary!=null)owner.Return(binary);
        }

        internal int HandOff(WireReceiveScope scope,WireOrdered? owner)
        {
            var parsed=scope.Payload;
            parsed.States=states;parsed.Moves=moves;parsed.Hits=hits;parsed.Attacks=attacks;parsed.Draws=draws;parsed.Anim=anim;
            parsed.Attack=attack;parsed.Die=die;
            if(binary!=null){scope.Binary=binary;scope.BinaryOwner=owner;}
            return kind;
        }

        internal static bool Fits(int kind,string inner,WireTicket ticket,WireReceiveScope scope)
        {
            var parsed=scope.Payload;
            switch(kind)
            {
                case 1:case 4:return parsed.States!=null && CsfWireParsers.Fits(parsed.States,ticket);
                case 3:return CsfWireParsers.Fits(parsed.Hits,parsed.Attacks,ticket);
                case 5:return ValidateWirePayload(inner,ticket,null,false,scope);
                case 6:return parsed.Attack.Generation==ticket.Generation && parsed.Attack.Index>=ticket.Floor;
                case 8:return parsed.Die.Generation==ticket.Generation && parsed.Die.MobIndex>=ticket.Floor;
                case 9:return parsed.Draws!=null && CsfWireParsers.Fits(parsed.Draws,ticket);
                case 10:return parsed.Moves!=null && MobMoveBinary.Bind(parsed.Moves,ticket.Floor,ticket.Generation);
                case 11:return parsed.Anim!=null;
                default:return false;
            }
        }
    }

    private static bool ValidateWirePayload(string line,WireTicket ticket,int? sender,bool host,WireReceiveScope scope)
    {
        try
        {
            var separator=line.IndexOf('|');if(separator<=0)return false;
            var kind=CsfWireParsers.Kind(line,separator);if(kind==0)return false;
            var stop=line.Length;while(stop>separator+1 && (line[stop-1]=='\r' || line[stop-1]=='\n'))stop--;
            // REG already has just one decoder. This stricter, allocation-free guard also counts
            // rows skipped by the encounter-specific parser and enforces the floor on those rows.
            if(kind==5)return CsfWireParsers.RegistryFits(line.AsSpan(separator+1,stop-separator-1),ticket);
            var parsed=scope.Payload;
            if(kind>=10)
                return !host && CsfWireParsers.Motion(kind,line.AsSpan(separator+1,stop-separator-1),out parsed.Moves,out parsed.Anim) &&
                    (kind==11 || MobMoveBinary.Bind(parsed.Moves,ticket.Floor,ticket.Generation));
            var payload=line.Substring(separator+1,stop-separator-1);
            switch(kind)
            {
                case 1:return CsfWireParsers.Fits(parsed.States=CsfWireParsers.States(payload),ticket);
                case 3:return CsfWireParsers.Combat(payload,host,sender,out parsed.Hits,out parsed.Attacks) && CsfWireParsers.Fits(parsed.Hits,parsed.Attacks,ticket);
                case 4:
                    parsed.States=scope.Binary=CsfWireLocal.Get().TakeStates();
                    return CsfWireParsers.Binary(payload,parsed.States) && CsfWireParsers.Fits(parsed.States,ticket);
                case 6:return CsfWireParsers.Attack(payload,out parsed.Attack) && parsed.Attack.Generation==ticket.Generation && parsed.Attack.Index>=ticket.Floor;
                case 8:return CsfWireParsers.Die(payload,sender,host && sender.HasValue,out parsed.Die) && parsed.Die.Generation==ticket.Generation && parsed.Die.MobIndex>=ticket.Floor;
                default:return CsfWireParsers.Draw(payload,sender,host && sender.HasValue,out parsed.Draws) && CsfWireParsers.Fits(parsed.Draws,ticket);
            }
        }
        catch{return false;}
    }

    // Typed entry points of the base mod's payload parsers, looked up by the same names and flags as before, each on
    // first use of its kind (a lookup that fails throws inside ValidateWirePayload's try and rejects that line only).
    // The registry parser (TryParseMobRegistryPayload) is the one that is no longer called from here: see RegistryFits.
    private static class CsfWireParsers
    {
        private delegate bool CsfAttackParser(string payload,out NetNode.MobAttack attack);
        private delegate bool CsfDieParser(string payload,int? sender,bool senderKnown,out NetNode.MobDie die);
        private delegate bool CsfDrawParser(string payload,int? sender,bool senderKnown,out List<NetNode.MobDraw> draws);
        private static Func<string,List<NetNode.MobStateSnapshot>> StatesParser;
        private static Func<string,List<NetNode.MobStateSnapshot>,bool> BinaryParser;
        private static CsfAttackParser AttackParser;
        private static CsfDieParser DieParser;private static CsfDrawParser DrawParser;
        private static T Bind<T>(Type owner,string method) where T:Delegate=>(T)Delegate.CreateDelegate(typeof(T),owner.GetMethod(method,Flags));

        // The calls. Each of these small methods is compiled without optimization and is never inlined, so the delegate
        // call in it is a plain call to the parser's entry point: the JIT never folds a parser body into the caller, and
        // a Harmony patch on a parser is reached whenever it is installed, as it was with MethodInfo.Invoke.
        private const MethodImplOptions Plain=MethodImplOptions.NoInlining|MethodImplOptions.NoOptimization;
        [MethodImpl(Plain)] internal static List<NetNode.MobStateSnapshot> States(string payload)=>
            (StatesParser??=Bind<Func<string,List<NetNode.MobStateSnapshot>>>(typeof(NetNode),"ParseMobStatesPayload"))(payload);
        // MOBMOVE2 and MOBANIM2. The list belongs to this thread's scratch and goes back with the receive scope.
        internal static bool Motion(int kind,ReadOnlySpan<char> payload,out List<NetNode.MobMoveSnapshot> moves,out MobMoveBinary.Anim anim)
        {
            moves=null;anim=null;
            return kind==10?MobMoveBinary.TryReadMoves(payload,moves=CsfWireLocal.Get().TakeMoves()):MobMoveBinary.TryReadAnim(payload,out anim);
        }
        // The whole MOBEVENT line, for both decode paths. The direction comes from this seat and the sender from the link.
        internal static bool Combat(string payload,bool host,int? sender,out List<NetNode.MobHit> hits,out List<NetNode.MobAttack> attacks)=>
            NetNode.TryParseCombatEvents(payload,host,sender??0,out hits,out attacks);
        [MethodImpl(Plain)] internal static bool Binary(string payload,List<NetNode.MobStateSnapshot> states)=>
            (BinaryParser??=Bind<Func<string,List<NetNode.MobStateSnapshot>,bool>>(typeof(DeadCellsMultiplayerMod.MobWireBinary),"TryParseMobStatesBase64"))(payload,states);// M1 NAME (D-M1-05)
        [MethodImpl(Plain)] internal static bool Attack(string payload,out NetNode.MobAttack attack)=>
            (AttackParser??=Bind<CsfAttackParser>(typeof(NetNode),"TryParseMobAttackPayload"))(payload,out attack);

        [MethodImpl(Plain)] internal static bool Die(string payload,int? sender,bool senderKnown,out NetNode.MobDie die)=>
            (DieParser??=Bind<CsfDieParser>(typeof(NetNode),"TryParseMobDiePayload"))(payload,sender,senderKnown,out die);
        [MethodImpl(Plain)] internal static bool Draw(string payload,int? sender,bool senderKnown,out List<NetNode.MobDraw> draws)=>
            (DrawParser??=Bind<CsfDrawParser>(typeof(NetNode),"TryParseMobDrawPayload"))(payload,sender,senderKnown,out draws);

        // Kind of the line by the text in front of the first '|': 1 MOBSTATE, 3 MOBEVENT, 4 MOBSTATE2, 5 MOBREG, 6 MOBATK,
        // 8 MOBDIE, 9 MOBDRAW, 10 MOBMOVE2, 11 MOBANIM2, 0 none of them. The names written exactly so are their
        // own upper-case form; every other spelling goes through the original Substring + ToUpperInvariant. The texts
        // MOBMOVE and MOBHIT are not live records any more (docs/protocol-113.md, B55 and B56), so they are none of them.
        internal static int Kind(string line,int separator)
        {
            var kind=Exact(line.AsSpan(0,separator));
            return kind!=0?kind:Exact(line.Substring(0,separator).ToUpperInvariant());
        }
        private static int Exact(ReadOnlySpan<char> kind)
        {
            if(kind.SequenceEqual("MOBSTATE"))return 1;

            if(kind.SequenceEqual("MOBEVENT"))return 3;
            if(kind.SequenceEqual("MOBSTATE2"))return 4;
            if(kind.SequenceEqual("MOBREG"))return 5;
            if(kind.SequenceEqual("MOBATK"))return 6;

            if(kind.SequenceEqual("MOBDIE"))return 8;
            if(kind.SequenceEqual("MOBDRAW"))return 9;
            if(kind.SequenceEqual("MOBMOVE2"))return 10;
            if(kind.SequenceEqual("MOBANIM2"))return 11;
            return 0;
        }

        // The record loop of the pre-check, once per list type (generation field and id field of that record type).
        internal static bool Fits(List<NetNode.MobStateSnapshot> records,WireTicket ticket)
        {
            if(records==null)return false;var count=0;
            foreach(var record in records){if(++count>8192)return false;if(record.Generation!=ticket.Generation || record.Index<ticket.Floor)return false;}
            return count>0;
        }

        // The parser has refused an empty line. Its byte limit bounds the number of rows.
        internal static bool Fits(List<NetNode.MobHit> hits,List<NetNode.MobAttack> attacks,WireTicket ticket)
        {
            if(hits!=null)foreach(var hit in hits)if(hit.Generation!=ticket.Generation || hit.MobIndex<ticket.Floor)return false;
            if(attacks!=null)foreach(var cue in attacks)if(cue.Generation!=ticket.Generation || cue.Index<ticket.Floor)return false;
            return hits!=null || attacks!=null;
        }
        // The MOBREG pre-check on the payload text "generation|id,type,x,y;id,type,x,y;...", without building anything.
        // It answers what NetNode.TryParseMobRegistryPayload (base mod 0.5.1, release IL 5530-5663) followed by the record
        // loop answered, step by step:
        //   parser: a payload that is empty or all white space, has no '|' behind at least one character, or whose text in
        //     front of the first '|' is not an int (NumberStyles.Integer, invariant) is refused; a rest that is empty or
        //     all white space gives an empty list; otherwise the rest is cut at every ';', empty pieces are dropped, and a
        //     piece becomes an entry (id = its first field, generation = the one in front) when it has at least four
        //     ',' fields, the first is an int (NumberStyles.Integer) and the third and fourth are doubles
        //     (NumberStyles.Float); every other piece is skipped. The type text (second field) never decides anything.
        //   record loop: at least one entry, at most 8192, each with the ticket's generation and an id not below its floor.
        // The same int / double readers are used on the same characters (the string overloads the parser calls read
        // the string as this span). A null ticket ends in the caller's catch as before (only when an entry exists).
        internal static bool RegistryFits(ReadOnlySpan<char> payload,WireTicket ticket)
        {
            if(payload.IsWhiteSpace())return false;
            var bar=payload.IndexOf('|');if(bar<=0)return false;
            if(!int.TryParse(payload.Slice(0,bar),NumberStyles.Integer,CultureInfo.InvariantCulture,out var generation))return false;
            var rest=payload.Slice(bar+1);if(rest.IsWhiteSpace())return false;
            var count=0;
            while(true)
            {
                var cut=rest.IndexOf(';');
                // An empty piece is never an entry. A run of them (";;;;") is stepped over at once instead of piece by
                // piece: a table of a million ';' is then one scan. If nothing but ';' is left, the table has ended.
                if(cut==0){var next=rest.IndexOfAnyExcept(';');if(next<0)return count>0;rest=rest.Slice(next);continue;}
                if(RegistryEntry(cut<0?rest:rest.Slice(0,cut),out var id))
                {
                    if(++count>8192)return false;
                    if(generation!=ticket.Generation || id<ticket.Floor)return false;
                }
                if(cut<0)return count>0;
                rest=rest.Slice(cut+1);
            }
        }
        // True when the parser makes an entry of this piece; id is then the entry's NetId. An empty piece has no ','.
        private static bool RegistryEntry(ReadOnlySpan<char> piece,out int id)
        {
            id=0;
            var first=piece.IndexOf(',');if(first<0)return false;
            var tail=piece.Slice(first+1);var second=tail.IndexOf(',');if(second<0)return false;
            tail=tail.Slice(second+1);var third=tail.IndexOf(',');if(third<0)return false;
            var x=tail.Slice(0,third);var y=tail.Slice(third+1);var fourth=y.IndexOf(',');if(fourth>=0)y=y.Slice(0,fourth);
            return int.TryParse(piece.Slice(0,first),NumberStyles.Integer,CultureInfo.InvariantCulture,out id) &&
                double.TryParse(x,NumberStyles.Float,CultureInfo.InvariantCulture,out _) &&
                double.TryParse(y,NumberStyles.Float,CultureInfo.InvariantCulture,out _);
        }
        internal static bool Fits(List<NetNode.MobDraw> records,WireTicket ticket)
        {
            if(records==null)return false;var count=0;
            foreach(var record in records){if(++count>8192)return false;if(record.Generation!=ticket.Generation || record.MobIndex<ticket.Floor)return false;}
            return count>0;
        }
    }
}
