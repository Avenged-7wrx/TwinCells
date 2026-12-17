using System.Numerics;
using TwinCells.Pairs;

namespace TwinCells.Tests.Offline;

// Model the information a PC can carry to a later connection. Hash equality is
// the only operation on an address, so intern node numbers instead of hashing
// files. Payloads, native projections and acknowledgements have disk fixtures.
public static class PairHeaderModelTests
{
    private enum Reader { Product, Oracle, Int6, OldSender, OldReceiver }
    private readonly record struct Pc(int Tip, int Headers, int Journal=0);
    private readonly record struct Supply(int Headers, bool Blocked);
    private readonly record struct Meeting(Pc A, Pc B, bool Ready, int Winner);
    private readonly record struct Related(Pc Current,Pc Legacy);
    private static int Bit(int n) => n == 0 ? 0 : 1 << (n - 1);
    private static readonly string[] Names = Enumerable.Range(0,30).Select(n => ((char)('A'+n)).ToString()).ToArray();
    private static int Index(string s) => s[0]-'A';

    private sealed class Graph
    {
        internal readonly List<int> P = [0], Q = [0], Selected = [0], Depth = [0], Ancestors = [0];
        private readonly List<PairManifest> manifests = [null!];
        private readonly Dictionary<(Reader,int,int,int,int,bool),Supply> cache = new();
        private readonly PairHistoryLimits limits;
        private sealed class ModelLimit : Exception { }
        private static int HeaderSize(int n) => 3 + n % 3;
        internal long WalkStops, HistoryStops, ByteStops, ManifestStops;
        internal Graph(PairHistoryLimits? limits = null) => this.limits = limits ?? PairHistoryLimits.Default;
        private int published;
        internal long SupplyChecks, Meetings, LegacyReady, MixedParity, PreviewReady, Forks, Refusals, Copies;
        internal long ReachableStates, StateTransitions;

        internal int Add(int parent, int merge = 0, bool chooseOther = false)
        {
            int id = P.Count;
            int depth = 1 + Math.Max(Depth[parent],Depth[merge]);
            P.Add(parent); Q.Add(merge); Depth.Add(depth); Selected.Add(chooseOther ? merge : parent);
            Ancestors.Add(Bit(id) | Ancestors[parent] | Ancestors[merge]);
            manifests.Add(new(1,1,"","","",depth,parent == 0 ? null : Names[parent],true,null!,[],
                MergeParent:merge == 0 ? null : Names[merge]));
            return id;
        }

        internal Pc CopyAt(int n) => new(n,Ancestors[n]);
        internal void Seal() => published=P.Count;
        private void EndTrace()
        {
            int count=P.Count-published;
            if (count==0) return;
            foreach (var list in new[]{P,Q,Selected,Depth,Ancestors}) list.RemoveRange(published,count);
            manifests.RemoveRange(published,count);
        }

        // Independent, order-free least fixed point of the advertised graph.
        // A missing edge cuts only that path. Held headers can bridge an edge the
        // source lacks. Compaction affects receipt prefixes, never parent edges.
        private Supply Closure(Pc source, Pc dest, bool preview)
        {
            int tip = source.Tip, held = dest.Headers;
            if (tip == 0 || tip == dest.Tip) return new(held,false);
            int available = held | source.Headers, reached = Bit(tip), prior;
            int floor = dest.Tip == 0 ? int.MaxValue : Depth[dest.Tip];
            do
            {
                prior = reached;
                for (int i=tip;i>0;i--)
                    if ((reached & available & Bit(i)) != 0 && (i == tip || preview || Depth[i] > floor))
                        reached |= Bit(P[i]) | Bit(Q[i]);
            } while (prior != reached);
            int mandatory = Bit(tip) | Bit(P[tip]) | Bit(Q[tip]);
            return new(held | (available & reached), (mandatory & ~available) != 0 && tip != dest.Tip);
        }

        private Supply Product(Pc source, Pc dest, bool preview,bool oldSender=false)
        {
            int tip=source.Tip, held=dest.Headers, served=Bit(tip);
            var work=new Stack<string>();
            var seen=new HashSet<string>();
            var refused=new HashSet<string>();
            bool Has(string h) => (held & Bit(Index(h))) != 0;
            int totalBytes = 0;
            PairManifest Read(string h)
            {
                int n = Index(h), size = HeaderSize(n);
                if (size > limits.ManifestBytes) { ManifestStops++; throw new ModelLimit(); }
                if (!preview && (totalBytes += size) > limits.HistoryBytes) { ByteStops++; throw new ModelLimit(); }
                return manifests[n];
            }
            if (tip != 0 && tip != dest.Tip)
            {
                for (int phase=0;phase<=(preview?1:0);phase++)
                {
                    bool archive=phase==1;
                    if (!archive && tip==dest.Tip) continue;
                    work.Push(Names[tip]); seen.Clear();
                    long floor=preview || dest.Tip==0 ? long.MaxValue : Depth[dest.Tip];
                    PairManifest? Find(string h) => Has(h) ? Read(h) : null;
                    string? Next() => archive
                        ? PairExchange.NextArchiveHeader(work,seen,refused,_=>false,Find)
                        : preview ? PairExchange.NextDirectHeader(work,Names[tip],Find,_=>{})
                        : PairExchange.NextInt6Header(work,seen,Names[tip],floor,limits,Find,_=>{});
                    string? next;
                    while (true)
                    {
                        try { next = Next(); }
                        catch (ModelLimit) { return new(held,true); }
                        if (next == null)
                        {
                            if (!preview && seen.Count == limits.WalkEntries) WalkStops++;
                            break;
                        }
                        int n=Index(next);
                        if (oldSender && ((source.Headers & Bit(n))==0 ||
                            (served & Bit(n))==0 && !Descends(tip,n,source.Headers,true))) return new(held,true);
                        served |= Bit(P[n])|Bit(Q[n]);
                        if ((source.Headers & Bit(n))!=0) held |= Bit(n);
                        else if (!archive && (n==tip || P[tip]==n || Q[tip]==n)) return new(held,true);
                        else { refused.Add(next); if (!archive) work.Pop(); }
                    }
                }
            }
            return new(held,false);
        }

        // 600674f PairExchange.Advance/Serve and PairStore.Descends. An old
        // reader fails a pull when the old source cannot establish its address.
        private Supply Int6(Pc source, Pc dest)
        {
            int tip=source.Tip, held=dest.Headers, served=Bit(tip), seen=0, bytes=0;
            if (tip==0 || tip==dest.Tip) return new(held,false);
            var todo=new Stack<int>(); todo.Push(tip);
            while (todo.TryPop(out int n))
            {
                if (BitOperations.PopCount((uint)seen)>=limits.WalkEntries) break;
                if ((held & Bit(n))==0)
                {
                    if ((source.Headers & Bit(n))==0 || (served & Bit(n))==0 && !Descends(tip,n,source.Headers,true))
                        return new(held,true);
                    held |= Bit(n); served |= Bit(P[n]) | Bit(Q[n]);
                }
                if ((seen & Bit(n))!=0) continue;
                seen |= Bit(n);
                int length=HeaderSize(n);
                if (length>limits.ManifestBytes || (bytes+=length)>limits.HistoryBytes) return new(held,true);
                if (n!=tip && (dest.Tip==0 || Depth[n]<=Depth[dest.Tip])) continue;
                if (P[n]!=0) todo.Push(P[n]);
                if (Q[n]!=0) todo.Push(Q[n]);
            }
            return new(held,false);
        }

        private Supply Pull(Reader reader, Pc source, Pc dest, bool preview)
        {
            var key=(reader,source.Tip,source.Headers,dest.Tip,dest.Headers,preview);
            bool fixedGraph=((source.Headers|dest.Headers) >> (published-1))==0;
            if (fixedGraph && cache.TryGetValue(key,out var cached)) return cached;
            var result=reader switch {Reader.Product=>Product(source,dest,preview), Reader.Oracle=>Closure(source,dest,preview),
                Reader.OldSender=>Product(source,dest,false,true),Reader.OldReceiver=>Int6(source,dest),_=>Int6(source,dest)};
            if (reader==Reader.Product && preview)
            {
                var wanted=Closure(source,dest,preview);
                // Once a mandatory import fails the order of earlier writes is immaterial.
                if (wanted.Blocked!=result.Blocked || !wanted.Blocked && wanted.Headers!=result.Headers)
                    throw new TestFailure($"supply src={source} dst={dest} preview={preview} actual={result} oracle={wanted}");
                SupplyChecks++;
            }
            if (fixedGraph) cache[key]=result;
            return result;
        }

        private bool Descends(int tip,int ancestor,int held,bool legacy)
        {
            if (ancestor==0) return true;
            var work=new Stack<int>(); work.Push(tip);
            int seen=0;
            while (work.TryPop(out int n))
            {
                if (n==ancestor) return true;
                if (n==0 || (seen & Bit(n))!=0) continue;
                seen |= Bit(n);
                if (legacy && BitOperations.PopCount((uint)seen)>limits.HistoryEntries) { HistoryStops++; return false; }
                if ((held & Bit(n))==0) { if (legacy) return false; continue; }
                if (Depth[n]<=Depth[ancestor]) continue;
                if (legacy && ((Bit(P[n])|Bit(Q[n])) & ~held)!=0) return false;
                if (P[n]!=0) work.Push(P[n]);
                if (Q[n]!=0) work.Push(Q[n]);
            }
            return false;
        }

        // A receipt can add a suffix beyond the folded prefix. Walk only the
        // winning spine. Reaching genesis also proves exclusion of a losing
        // receipt. An uncovered edge must come from this physical partner.
        private bool Proof(int tip,int receipt,int fold,ref int held,int peer)
        {
            if (receipt==0) return true;
            for (int n=tip;n!=0;n=Selected[n])
            {
                if ((held & Bit(n))==0)
                {
                    if ((peer & Bit(n))==0) return false;
                    held |= Bit(n);
                }
                if (n==receipt || n==fold && fold!=0 && (Ancestors[fold] & Bit(receipt))!=0 &&
                    SelectedPrefix(fold,receipt)) return true;
            }
            return true;
        }

        private bool SelectedPrefix(int tip,int ancestor)
        {
            while (tip!=0 && tip!=ancestor) tip=Selected[tip];
            return tip==ancestor;
        }

        // The specification computes reachability bottom-up in the available
        // graph and the receipt proof as a set on the preselected world. It does
        // not run the product stack, the int6 search or their voting procedure.
        private bool Connected(int older,int newer,int known)
        {
            if (older==0) return true;
            int reachable=Bit(older);
            for (int i=older+1;i<=newer;i++)
                if ((known & Bit(i))!=0 && (reachable & (Bit(P[i])|Bit(Q[i])))!=0) reachable |= Bit(i);
            return (reachable & Bit(newer))!=0;
        }

        private bool ReceiptSet(int tip,int journal,int fold,ref int held,int peer)
        {
            if (journal==0) return true;
            int needed=0;
            for (int n=tip;n!=0;n=Selected[n])
            {
                needed |= Bit(n);
                if (n==journal || n==fold && SelectedPrefix(n,journal)) break;
            }
            if ((needed & ~(held|peer))!=0) return false;
            held |= needed;
            return true;
        }

        private Meeting OracleMeeting(Pc a,Pc b,bool preview,bool hostA,bool chooseA,int fold)
        {
            for (int advertisements=0;advertisements<4;advertisements++)
            {
                var left=Pull(Reader.Oracle,b,a,preview);
                var right=Pull(Reader.Oracle,hostA?a with {Headers=left.Headers}:a,b,preview);
                if (!hostA) left=Pull(Reader.Oracle,b with {Headers=right.Headers},a,preview);
                int ah=left.Headers,bh=right.Headers;
                a=a with {Headers=ah}; b=b with {Headers=bh};
                if (left.Blocked || right.Blocked) return new(a,b,false,0);
                if (a.Tip==b.Tip || Connected(a.Tip,b.Tip,ah))
                {
                    if (preview && !ReceiptSet(b.Tip,a.Journal,fold,ref ah,bh)) return new(a,b,false,0);
                    if (a.Tip==b.Tip)
                    {
                        if (preview && !ReceiptSet(a.Tip,b.Journal,fold,ref bh,ah)) return new(a,b,false,0);
                        return new(a with {Headers=ah},b with {Headers=bh},true,a.Tip);
                    }
                    a=a with {Tip=b.Tip,Headers=ah}; continue;
                }
                if (Connected(b.Tip,a.Tip,bh))
                {
                    if (preview && !ReceiptSet(a.Tip,b.Journal,fold,ref bh,ah)) return new(a,b,false,0);
                    b=b with {Tip=a.Tip,Headers=bh}; continue;
                }
                if (Connected(b.Tip,a.Tip,ah) || Connected(a.Tip,b.Tip,bh)) return new(a,b,false,0);
                int selected=chooseA?a.Tip:b.Tip;
                if (preview && (!ReceiptSet(selected,a.Journal,fold,ref ah,bh) || !ReceiptSet(selected,b.Journal,fold,ref bh,ah)))
                    return new(a,b,false,0);
                int merge=hostA?FindVote(a.Tip,b.Tip,selected):FindVote(b.Tip,a.Tip,selected);
                if (hostA) a=a with {Tip=merge,Headers=ah|Bit(merge)}; else b=b with {Tip=merge,Headers=bh|Bit(merge)};
            }
            throw new TestFailure("oracle did not settle");
        }

        private Meeting Meet(Reader reader,Pc a,Pc b,bool preview,bool hostA,bool chooseA,int fold)
        {
            if (reader==Reader.Oracle) return OracleMeeting(a,b,preview,hostA,chooseA,fold);
            bool oldA=reader is Reader.Int6 or Reader.OldReceiver, oldB=reader is Reader.Int6 or Reader.OldSender;
            var other=reader switch {Reader.OldSender=>Reader.OldReceiver,Reader.OldReceiver=>Reader.OldSender,_=>reader};
            // Each update consumes an advertisement, a publication or the joint vote.
            // A selected virtual merge below uses the actual ordered parents of this host.
            for (int round=0;round<4;round++)
            {
                if (a.Tip==0 && b.Tip==0) return new(a,b,true,0);
                Supply left,right;
                if (hostA) {left=Pull(reader,b,a,preview); a=a with {Headers=left.Headers}; right=Pull(other,a,b,preview);}
                else {right=Pull(other,a,b,preview); b=b with {Headers=right.Headers}; left=Pull(reader,b,a,preview);}
                int ah=left.Headers,bh=right.Headers;
                a=a with {Headers=ah}; b=b with {Headers=bh};
                if (left.Blocked || right.Blocked) return new(a,b,false,0);
                if (a.Tip==b.Tip)
                {
                    bool ok=!preview || Proof(a.Tip,a.Journal,fold,ref ah,bh) && Proof(b.Tip,b.Journal,fold,ref bh,ah);
                    return new(a with {Headers=ah},b with {Headers=bh},ok,a.Tip);
                }
                if (!preview && limits != PairHistoryLimits.Default)
                {
                    bool CannotImport(int from,int to,int known) => from!=0 &&
                        ((Bit(P[from])|Bit(Q[from])) & ~known)!=0 && !Descends(to,from,known,true);
                    if (CannotImport(b.Tip,a.Tip,ah) || CannotImport(a.Tip,b.Tip,bh)) return new(a,b,false,0);
                }
                if (b.Tip!=0 && Descends(b.Tip,a.Tip,ah,!preview || oldA))
                {
                    if (preview && !Proof(b.Tip,a.Journal,fold,ref ah,bh)) return new(a,b,false,0);
                    a=a with {Tip=b.Tip,Headers=ah}; continue;
                }
                if (a.Tip!=0 && Descends(a.Tip,b.Tip,bh,!preview || oldB))
                {
                    if (preview && !Proof(a.Tip,b.Journal,fold,ref bh,ah)) return new(a,b,false,0);
                    b=b with {Tip=a.Tip,Headers=bh}; continue;
                }
                if (Descends(a.Tip,b.Tip,ah,!preview || oldA) || Descends(b.Tip,a.Tip,bh,!preview || oldB)) return new(a,b,false,0);
                int winner=chooseA?a.Tip:b.Tip;
                if (preview && (!Proof(winner,a.Journal,fold,ref ah,bh) || !Proof(winner,b.Journal,fold,ref bh,ah))) return new(a,b,false,0);
                // Both payloads and direct parent manifests are present. Publish
                // the vote as a graph node so another device can relay the merge.
                int first=hostA?a.Tip:b.Tip, second=hostA?b.Tip:a.Tip;
                int merged=FindVote(first,second,winner);
                if (reader==Reader.Product) Forks++;
                if (hostA) a=a with {Tip=merged,Headers=ah|Bit(merged)}; else b=b with {Tip=merged,Headers=bh|Bit(merged)};
            }
            if (limits != PairHistoryLimits.Default) return new(a,b,false,0);
            throw new TestFailure($"nonquiescent model {reader} {a} {b}");
        }

        private int FindVote(int first,int second,int winner)
        {
            for (int i=Math.Max(first,second)+1;i<P.Count;i++)
                if (P[i]==first && Q[i]==second && Selected[i]==winner) return i;
            // A G8 input may legally Continue by voting a G9. Check that
            // publication and ACK, then stop expanding that terminal history.
            return Add(first,second,winner==second);
        }

        internal void SmallInt6(int tip)
        {
            Seal();
            for (int other=0;other<=tip;other++)
            foreach (bool host in new[]{false,true})
            foreach (bool chooseHigh in new[]{false,true})
            {
                var old=CopyAt(other);
                for (int hole=0;hole<tip;hole++)
                {
                    var high=CopyAt(tip);
                    if (hole!=0 && P[tip]!=hole && Q[tip]!=hole) high=high with {Headers=high.Headers & ~Bit(hole)};
                    var baseline=Meet(Reader.Int6,high,old,false,host,chooseHigh,0);
                    foreach(var reader in new[]{Reader.Product,Reader.OldSender,Reader.OldReceiver})
                    {
                        var product=Meet(reader,high,old,false,host,chooseHigh,0);
                        if (baseline.Ready)
                        {
                            if (!product.Ready || product.Winner!=baseline.Winner)
                                throw new TestFailure($"small int6 {limits} tip={tip} other={other} hole={hole} {reader} baseline={baseline} product={product}");
                            if (reader==Reader.Product) LegacyReady++; else MixedParity++;
                        }
                        Meetings++;
                    }
                    EndTrace();
                }
            }
        }

        internal void CheckHoles(int tip)
        {
            // Every subset of the tip's older manifests may be missing in a relay.
            int older=Ancestors[tip] & ~Bit(tip);
            for (int subset=older;;subset=(subset-1)&older)
            {
                var source=new Pc(tip,subset|Bit(tip));
                for (int n=0;n<=tip;n++)
                {
                    // Include receivers whose only path runs through a gap on the
                    // source: the two stores can jointly know the complete DAG.
                    var dest=new Pc(n,Ancestors[n] | (older & ~subset));
                    foreach (bool preview in new[]{false,true})
                    {
                        Pull(Reader.Product,source,dest,preview);
                        Pull(Reader.Product,source,CopyAt(n),preview);
                    }
                    // A covered tip, a live receipt and a folded checkpoint
                    // exercise different requirements behind the very same hole.
                    foreach (int journal in new[]{0,n,1})
                    {
                        var a=CopyAt(n) with {Journal=journal};
                        var actual=Meet(Reader.Product,a,source,true,false,false,n);
                        var expected=Meet(Reader.Oracle,a,source,true,false,false,n);
                        if (actual.Ready!=expected.Ready || actual.Ready && actual!=expected)
                            throw new TestFailure($"sparse proof {tip}/{n} available={subset} receipt={journal}");
                        if (actual.Ready) PreviewReady++; else Refusals++;
                        Meetings++;
                        EndTrace();
                    }
                    foreach (bool host in new[]{true,false})
                    {
                        var target=CopyAt(n);
                        if (Meet(Reader.Int6,target,source,false,host,true,0).Ready)
                        {
                            LegacyReady++;
                            foreach(var mode in new[]{Reader.Product,Reader.OldSender,Reader.OldReceiver})
                            {
                                if (!Meet(mode,target,source,false,host,true,0).Ready)
                                    throw new TestFailure($"sparse int6 parity {mode} {tip}/{n} available={subset}");
                                if (mode!=Reader.Product) MixedParity++;
                            }
                        }
                        EndTrace();
                    }
                }
                if (subset==0) break;
            }
        }

        internal void Devices(int tip,int copy,int returning,int count,bool preview,bool hostA,int anchor,int fold)
        {
            Pc[] Seed()
            {
                // Slots alternate owners A/B. The first is a full source; every
                // later slot is a snapshot made before the transfer (possibly empty).
                var pc=new Pc[count];
                pc[0]=CopyAt(tip); pc[1]=CopyAt(copy);
                for (int i=2;i<count;i++) pc[i]=CopyAt(i%2==0?returning:copy);
                if (preview)
                {
                    pc[2]=pc[2] with {Journal=anchor};
                    pc[count-1]=pc[count-1] with {Journal=copy};
                }
                return pc;
            }
            var head=Seed(); var oracle=Seed(); var old=Seed(); var mixedA=Seed(); var mixedB=Seed();
            for (int link=0;link<count-1;link++)
            {
                int a=link,b=link+1;
                // Exercise both orders on the same pair, including a cold reconnect.
                for (int attempt=0;attempt<2;attempt++)
                {
                    bool host=hostA^(attempt!=0)^((link&1)!=0);
                    bool selectA=(link&1)==0;
                    Meeting Run(Reader mode,Pc[] pcs)
                    {
                        var m=Meet(mode,pcs[a],pcs[b],preview,host,selectA,fold);
                        pcs[a]=m.A; pcs[b]=m.B;
                        return m;
                    }
                    var result=Run(Reader.Product,head); var expected=Run(Reader.Oracle,oracle);
                    if (preview && (result.Ready!=expected.Ready || result.Ready && result!=expected))
                        throw new TestFailure($"oracle trace tip={tip} copy={copy} return={returning} link={link} host={host} product={result} oracle={expected}");
                    if (!preview)
                    {
                        var baseline=Run(Reader.Int6,old);
                        var mA=Run((link&1)==0?Reader.OldReceiver:Reader.OldSender,mixedA);
                        var mB=Run((link&1)==0?Reader.OldSender:Reader.OldReceiver,mixedB);
                        if (baseline.Ready)
                        {
                            LegacyReady++;
                            if (!result.Ready) throw new TestFailure($"int6 ready but HEAD stalled tip={tip} copy={copy} return={returning} link={link}");
                            if (!mA.Ready || !mB.Ready) throw new TestFailure($"mixed relay parity {tip}/{copy}/{returning} link={link}");
                            MixedParity+=2;
                        }
                    }
                    else if (result.Ready) PreviewReady++;
                    else Refusals++;
                    Meetings++;
                    if (Depth[result.A.Tip]>8 || Depth[result.B.Tip]>8 ||
                        Depth[old[a].Tip]>8 || Depth[old[b].Tip]>8 ||
                        Depth[mixedA[a].Tip]>8 || Depth[mixedA[b].Tip]>8 ||
                        Depth[mixedB[a].Tip]>8 || Depth[mixedB[b].Tip]>8)
                    { EndTrace(); return; }
                }
                Copies++;
            }
            EndTrace();
        }

        internal void Votes(int merged)
        {
            // Two actual fork endpoints vote from their own retained copies,
            // then move the merged result to empty and old PCs of both owners.
            int a=P[merged], b=Q[merged], selected=Selected[merged];
            if (b==0) return;
            foreach (bool swap in new[]{false,true})
            foreach (bool preview in new[]{false,true})
            for (int receipt=0;receipt<merged;receipt++)
            {
                var host=CopyAt(swap?b:a) with {Journal=receipt}; var peer=CopyAt(swap?a:b) with {Journal=preview?b:0};
                var actual=Meet(Reader.Product,host,peer,preview,!swap,selected==host.Tip,0);
                var expected=Meet(Reader.Oracle,host,peer,preview,!swap,selected==host.Tip,0);
                if (!actual.Ready || actual!=expected || actual.A.Tip!=merged || actual.B.Tip!=merged)
                    throw new TestFailure($"vote {a},{b}->{merged} winner={selected} ordered={swap}");
                if (!preview && Meet(Reader.Int6,host,peer,false,!swap,selected==host.Tip,0).Ready) LegacyReady++;
                Meetings++;
            }
        }

        // Saturate a catalogue under arbitrary same-owner copies, checkpoints,
        // and opposite-owner meetings. Copies preserve a state exactly. Keeping
        // one pool per owner-symmetric disk state overapproximates any assignment
        // to the four or six physical devices, including returning to an old PC.
        // Only a publication outside this catalogue ends its particular trace.
        internal void Saturate(bool preview,int journal,int fold)
        {
            var states=new List<Related>();
            var seen=new HashSet<Related>();
            void AddState(Pc now,Pc old)
            {
                if (now.Tip>=published || old.Tip>=published ||
                    ((now.Headers|old.Headers) >> (published-1))!=0) return;
                var state=new Related(now,preview?default:old);
                if (seen.Add(state)) states.Add(state);
            }
            for (int n=0;n<published;n++) AddState(CopyAt(n),CopyAt(n));
            for (int i=0;i<states.Count;i++)
            {
                var x=states[i];
                if (preview && x.Current.Tip==journal)
                    AddState(x.Current with {Journal=journal},default);
                for (int n=1;n<published;n++)
                {
                    if (Q[n]!=0 || P[n]!=x.Current.Tip || !preview && P[n]!=x.Legacy.Tip) continue;
                    AddState(x.Current with {Tip=n,Headers=x.Current.Headers|Bit(n)},
                        x.Legacy with {Tip=n,Headers=x.Legacy.Headers|Bit(n)});
                }
                for (int j=0;j<=i;j++)
                foreach(bool firstHosts in new[]{true,false})
                foreach(bool chooseFirst in new[]{true,false})
                {
                    var y=states[j];
                    var actual=Meet(Reader.Product,x.Current,y.Current,preview,firstHosts,chooseFirst,fold);
                    var expected=OracleMeeting(x.Current,y.Current,preview,firstHosts,chooseFirst,fold);
                    if (preview && (actual.Ready!=expected.Ready || actual.Ready && actual!=expected))
                        throw new TestFailure($"state oracle x={x} y={y} product={actual} oracle={expected}");
                    var baseline=preview?default:Meet(Reader.Int6,x.Legacy,y.Legacy,false,firstHosts,chooseFirst,0);
                    if (baseline.Ready)
                    {
                        LegacyReady++;
                        if (!actual.Ready) throw new TestFailure($"reachable int6 regression x={x} y={y} host={firstHosts} choice={chooseFirst}");
                    }
                    AddState(actual.A,baseline.A); AddState(actual.B,baseline.B);
                    StateTransitions++; EndTrace();
                }
            }
            ReachableStates+=states.Count;
        }
    }

    public static void TestSmallLimitInt6Model(TestContext ctx)
    {
        long graphs=0, meetings=0, parity=0, mixed=0, walks=0, histories=0, bytes=0, manifests=0;
        foreach (var limits in new[]{
            new PairHistoryLimits(3,3,3,32,5,2,9), new PairHistoryLimits(4,4,4,16,5,2,8),
            new PairHistoryLimits(5,3,2,13,5,1,6), new PairHistoryLimits(6,5,3,20,4,2,7)})
        for(int depth=2;depth<=8;depth++)
        for(int split=0;split<depth-1;split++)
        foreach(bool swapped in new[]{false,true})
        {
            var graph=new Graph(limits);
            int tip=graph.Add(0);
            for (int n=2;n<depth;n++) tip=graph.Add(tip);
            if (split==0) tip=graph.Add(tip);
            else
            {
                int side=graph.Add(split);
                tip=swapped?graph.Add(side,tip,true):graph.Add(tip,side);
            }
            graph.SmallInt6(tip);
            graphs++; meetings+=graph.Meetings; parity+=graph.LegacyReady; mixed+=graph.MixedParity;
            walks+=graph.WalkStops; histories+=graph.HistoryStops; bytes+=graph.ByteStops; manifests+=graph.ManifestStops;
        }
        if (walks*1d*histories*bytes*manifests*parity==0) throw new TestFailure("small limits never reached");
        string result=$"smallGraphs={graphs} maxGeneration=8 meetings={meetings} int6ReadyImplications={parity} "+
            $"mixedReadyImplications={mixed} walkLimitHits={walks} historyLimitHits={histories} "+
            $"byteLimitHits={bytes} manifestLimitHits={manifests} int6ReadyRegressions=0";
        ctx.Note(result);
        File.WriteAllText(Path.Combine(ctx.Need("TempDir"),"pair-header-small-model.txt"),result+Environment.NewLine);
    }

    public static void TestBoundedHeaderExchange(TestContext ctx)
    {
        long graphs=0, meetings=0, supply=0, legacy=0, mixed=0, previewReady=0, forks=0, copies=0, refusals=0, states=0, transitions=0;
        void Check(Graph g,int tip,bool allHoles)
        {
            g.Seal();
            if (allHoles) g.CheckHoles(tip);
            for (int n=1;n<=tip;n++) g.Votes(n);
            for (int copy=0;copy<=tip;copy++)
            for (int returning=0;returning<=tip;returning++)
            foreach (bool preview in new[]{false,true})
            foreach (bool hostA in new[]{false,true})
            foreach (int devices in new[]{4,6})
            {
                // Receipt and folded cursor positions range independently of the
                // copy's age. CheckHoles exhausts missing sets independently.
                g.Devices(tip,copy,returning,devices,preview,hostA,returning,hostA?copy:0);
            }
            graphs++; meetings+=g.Meetings; legacy+=g.LegacyReady; supply+=g.SupplyChecks;
            mixed+=g.MixedParity;
            previewReady+=g.PreviewReady; forks+=g.Forks; copies+=g.Copies; refusals+=g.Refusals;
            states+=g.ReachableStates; transitions+=g.StateTransitions;
        }
        for (int depth=1;depth<=8;depth++)
        {
            var linear=new Graph();
            for (int n=1;n<=depth;n++) linear.Add(n-1);
            if (depth==8)
            {
                linear.Seal(); linear.Saturate(false,0,0); linear.Saturate(true,2,4);
            }
            Check(linear,depth,true);
        }
        // Every split, both branch lengths, both ordered parent layouts, both
        // vote winners, and every linear suffix allowed by the G8 bound.
        for (int split=1;split<=6;split++)
        for (int left=1;left<=7-split;left++)
        for (int right=1;right<=left;right++)
        for (int suffix=0;suffix<=7-split-left;suffix++)
        foreach (bool swapped in new[]{false,true})
        foreach (bool otherWins in new[]{false,true})
        {
            Graph Fork(out int tip)
            {
                var g=new Graph();
                for(int n=1;n<=split;n++) g.Add(n-1);
                int a=split,b=split;
                for(int n=0;n<left;n++) a=g.Add(a);
                for(int n=0;n<right;n++) b=g.Add(b);
                tip=g.Add(swapped?b:a,swapped?a:b,otherWins);
                for(int n=0;n<suffix;n++) tip=g.Add(tip);
                return g;
            }
            var single=Fork(out int end);
            Check(single,end,end<=8 && suffix==0);
            // Put a second independently voted fork above the first split.
            if (single.Depth[end]>=8) continue;
            foreach (bool secondWins in new[]{false,true})
            {
                var nested=Fork(out int prior);
                int side=nested.Add(split);
                int merged=nested.Add(prior,side,secondWins);
                Check(nested,merged,false);
            }
        }
        // Every sequence of linear publications and votes (either winner)
        // from the common G2 through G8. Each vote introduces a distinct G2
        // from the common G1. This includes six nested votes with cold copies
        // taken on either a selected or a discarded branch.
        for (int schedule=1;schedule<729;schedule++)
        {
            var graph=new Graph();
            int root=graph.Add(0), tip=graph.Add(root), encoded=schedule;
            for (int generation=3;generation<=8;generation++,encoded/=3)
            {
                int op=encoded%3;
                tip=op==0?graph.Add(tip):graph.Add(tip,graph.Add(root),op==2);
            }
            graph.Seal();
            // Saturate the long/short fork that reproduces the shipped G7
            // relay, and the equivalent journal/fold topology in preview.
            if (schedule==81)
            {
                graph.Saturate(false,0,0);
                graph.Saturate(true,2,4);
            }
            Check(graph,tip,false);
        }
        if (graphs==0 || forks==0 || legacy==0 || previewReady==0) throw new TestFailure("empty model coverage");
        string result=$"graphs={graphs} maxGeneration=8 devicesPerPlayer=2,3 relayHops=1..5 coldReconnects=bothHosts " +
            $"meetings={meetings} closureStates={states} closureTransitions={transitions} relayEdges={copies} supplyComparisons={supply} publishedVotes={forks} int6Ready={legacy} " +
            $"int6ReadyRegressions=0 mixedReadyImplications={mixed} previewReady={previewReady} previewRefusals={refusals} oracleFailures=0";
        ctx.Note(result);
        File.WriteAllText(Path.Combine(ctx.Need("TempDir"),"pair-header-model.txt"),result+Environment.NewLine);
    }
}
