using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using E=ShrineLateDeathGuard.Evidence;

public static class GuardChecks
{
    static readonly Dictionary<string,bool> Checks=new();
    static E Valid()=>new E {RetirementCalls=1,RetirementReturns=1,RetirementCompleted=1,PresentationCalls=1,PresentationReturns=1};
    static bool Eligible(E e,params bool[] predicates)=>ShrineLateDeathGuard.Eligible(e,predicates[0],predicates[1],predicates[2],predicates[3],predicates[4],predicates[5],predicates[6]);
    static void Require(bool value,string name){Checks.Add(name,value);if(!value)throw new InvalidOperationException(name);}
    sealed class FaultDictionary:IDictionary
    {
        readonly Hashtable Inner=new();public bool ThrowBefore,ThrowAfter;
        public object this[object key]{get=>Inner[key];set=>Inner[key]=value;}
        public ICollection Keys=>Inner.Keys;public ICollection Values=>Inner.Values;public int Count=>Inner.Count;
        public bool IsReadOnly=>false;public bool IsFixedSize=>false;public bool IsSynchronized=>false;public object SyncRoot=>Inner.SyncRoot;
        public void Add(object key,object value){if(ThrowBefore)throw new InvalidOperationException("before-add");Inner.Add(key,value);if(ThrowAfter)throw new InvalidOperationException("after-add");}
        public void Clear()=>Inner.Clear();public bool Contains(object key)=>Inner.Contains(key);public void Remove(object key)=>Inner.Remove(key);
        public IDictionaryEnumerator GetEnumerator()=>Inner.GetEnumerator();IEnumerator IEnumerable.GetEnumerator()=>GetEnumerator();public void CopyTo(Array a,int index)=>Inner.CopyTo(a,index);
    }
    public static object Run()
    {
        var yes=Enumerable.Repeat(true,7).ToArray();Require(Eligible(Valid(),yes),"fully proven receipt admitted");
        for(int i=0;i<7;i++){var gates=(bool[])yes.Clone();gates[i]=false;Require(!Eligible(Valid(),gates),"required actual-world predicate "+i);}
        foreach(var name in new[]{"RetirementCalls","RetirementReturns","RetirementCompleted","PresentationCalls","PresentationReturns"})
        {
            var e=Valid();typeof(E).GetField(name).SetValue(e,0);Require(!Eligible(e,yes),name+" missing rejected");
            e=Valid();typeof(E).GetField(name).SetValue(e,2);Require(!Eligible(e,yes),name+" duplicate rejected");
        }
        foreach(var name in new[]{"RetirementFaults","OriginalPlainCalls","ObserverErrors","PresentationFaults"})
        {var e=Valid();typeof(E).GetField(name).SetValue(e,1);Require(!Eligible(e,yes),name+" blocks delivery");}
        foreach(var name in new[]{"Enrolled","Terminal"})
        {var e=Valid();typeof(E).GetField(name).SetValue(e,true);Require(!Eligible(e,yes),name+" prevents another enrollment");}
        Require(!ShrineLateDeathGuard.PlainRetiredWithoutNativeDeath(null),"null receipt refused");
        var actor=new object();var foreign=new object();var pending=new HashSet<object>(ReferenceEqualityComparer.Instance);var frames=new Hashtable();
        pending.Add(foreign);frames.Add(foreign,9d);
        Require(ShrineLateDeathGuard.Commit(pending,frames,actor,17d)&&pending.Contains(actor)&&(double)frames[actor]==17d&&pending.Contains(foreign)&&(double)frames[foreign]==9d,"single queue transaction preserves other actor");
        Require(!ShrineLateDeathGuard.Commit(pending,frames,actor,19d)&&(double)frames[actor]==17d,"repeat queue enrollment cannot overwrite original frame");
        foreach(double frame in new[]{double.NaN,double.PositiveInfinity,double.NegativeInfinity,-1d})
        {var target=new object();Require(!ShrineLateDeathGuard.Commit(pending,frames,target,frame)&&!pending.Contains(target)&&!frames.Contains(target),"invalid frame "+frame);}
        foreach(bool after in new[]{false,true})
        {
            var target=new object();var original=new object();var set=new HashSet<object>(ReferenceEqualityComparer.Instance){original};var map=new FaultDictionary();map.Add(original,3d);
            map.ThrowAfter=after;map.ThrowBefore=!after;bool thrown=false;try{ShrineLateDeathGuard.Commit(set,map,target,7d);}catch(InvalidOperationException){thrown=true;}
            Require(thrown&&!set.Contains(target)&&!map.Contains(target)&&set.Contains(original)&&(double)map[original]==3d,"transaction rollback "+(after?"after":"before")+" original dictionary write");
        }
        var preexisting=new object();var onlyMap=new Hashtable{{preexisting,5d}};var emptySet=new HashSet<object>(ReferenceEqualityComparer.Instance);
        Require(!ShrineLateDeathGuard.Commit(emptySet,onlyMap,preexisting,6d)&&emptySet.Count==0&&(double)onlyMap[preexisting]==5d,"preexisting orphan frame is not stolen");
        return new{result="PASS",count=Checks.Count,checks=Checks,nativeExecuted=false,scope="Actual production eligibility and queue transaction with before/after dictionary-write fault controls; no VM."};
    }
}
