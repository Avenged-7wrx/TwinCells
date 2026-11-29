using System;
using System.Collections.Generic;
using R=ChainRules;

// Managed checks of the pure rules of the hook chain cache. No game needed.
public static class ChainChecks
{
    static void A(){} static void B(){}
    public static List<string> Run(out int total)
    {
        var failed=new List<string>();int count=0;
        void Check(string name,bool ok){count++;if(!ok)failed.Add(name);}
        Action a=new Action(A),b=new Action(B),a2=new Action(A);     // a and a2 are equal delegates but different objects

        // ---- same handlers ----
        Check("same-empty",R.SameHandlers(new List<Delegate>(),new Delegate[0]));
        Check("same-one",R.SameHandlers(new List<Delegate>{a},new Delegate[]{a}));
        Check("same-two-in-order",R.SameHandlers(new List<Delegate>{a,b},new Delegate[]{a,b}));
        Check("same-two-swapped-differs",!R.SameHandlers(new List<Delegate>{b,a},new Delegate[]{a,b}));
        Check("same-added-differs",!R.SameHandlers(new List<Delegate>{a,b},new Delegate[]{a}));
        Check("same-removed-differs",!R.SameHandlers(new List<Delegate>{a},new Delegate[]{a,b}));
        Check("same-all-removed-differs",!R.SameHandlers(new List<Delegate>(),new Delegate[]{a}));
        Check("same-replaced-last-differs",!R.SameHandlers(new List<Delegate>{a,a},new Delegate[]{a,b}));
        Check("same-replaced-first-differs",!R.SameHandlers(new List<Delegate>{b,b},new Delegate[]{a,b}));
        Check("same-equal-but-other-object-differs",a.Equals(a2)&&!ReferenceEquals(a,a2)&&!R.SameHandlers(new List<Delegate>{a2},new Delegate[]{a}));
        Check("same-null-live",!R.SameHandlers(null,new Delegate[]{a}));
        Check("same-null-cached",!R.SameHandlers(new List<Delegate>{a},null));
        Check("same-null-element-both",R.SameHandlers(new List<Delegate>{null},new Delegate[]{null}));
        Check("same-null-element-one",!R.SameHandlers(new List<Delegate>{a},new Delegate[]{null}));

        // ---- entry addresses of handler methods ----
        Check("entry-own-address-instance-handler",R.HasOwnEntryAddress(true,true));
        Check("entry-static-handler-shared",!R.HasOwnEntryAddress(true,false));
        Check("entry-combined-delegate-shared",!R.HasOwnEntryAddress(false,true)&&!R.HasOwnEntryAddress(false,false));
        Check("entry-same",R.SameEntryAddresses(new[]{new IntPtr(1),new IntPtr(2)},new[]{new IntPtr(1),new IntPtr(2)}));
        Check("entry-first-changed",!R.SameEntryAddresses(new[]{new IntPtr(1),new IntPtr(2)},new[]{new IntPtr(9),new IntPtr(2)}));
        Check("entry-last-changed",!R.SameEntryAddresses(new[]{new IntPtr(1),new IntPtr(2)},new[]{new IntPtr(1),new IntPtr(9)}));
        Check("entry-swapped",!R.SameEntryAddresses(new[]{new IntPtr(1),new IntPtr(2)},new[]{new IntPtr(2),new IntPtr(1)}));
        Check("entry-length-differs",!R.SameEntryAddresses(new[]{new IntPtr(1)},new[]{new IntPtr(1),new IntPtr(1)})&&!R.SameEntryAddresses(new[]{new IntPtr(1),new IntPtr(1)},new[]{new IntPtr(1)}));
        Check("entry-empty",R.SameEntryAddresses(new IntPtr[0],new IntPtr[0]));
        Check("entry-null",!R.SameEntryAddresses(null,new IntPtr[0])&&!R.SameEntryAddresses(new IntPtr[0],null));
        Check("entry-zero-vs-nonzero",!R.SameEntryAddresses(new[]{IntPtr.Zero},new[]{new IntPtr(1)}));

        // ---- sampling ----
        Check("sample-first-call",R.ShouldSample(1,false));
        Check("sample-eighth-call",R.ShouldSample(R.WarmSamples,false));
        Check("sample-ninth-call-not",!R.ShouldSample(R.WarmSamples+1,false));
        Check("sample-before-period-not",!R.ShouldSample(R.SamplePeriod-1,false));
        Check("sample-at-period",R.ShouldSample(R.SamplePeriod,false));
        Check("sample-after-period-not",!R.ShouldSample(R.SamplePeriod+1,false));
        Check("sample-second-period",R.ShouldSample(2L*R.SamplePeriod,false));
        Check("sample-zero-not",!R.ShouldSample(0,false));
        Check("sample-negative-not",!R.ShouldSample(-5,false)&&!R.ShouldSample(-R.SamplePeriod,false));
        Check("sample-all-mode",R.ShouldSample(9,true)&&R.ShouldSample(1000003,true));
        Check("sample-all-mode-zero-not",!R.ShouldSample(0,true));
        Check("sample-warm-is-eight",R.WarmSamples==8&&R.SamplePeriod==2048);

        // ---- which handler lists are cached ----
        Check("cache-delegate-first",R.Cacheable(0,false));
        Check("cache-delegate-later",R.Cacheable(1,false)&&R.Cacheable(5,false));
        Check("cache-closure-first",R.Cacheable(0,true));
        Check("cache-closure-later-not",!R.Cacheable(1,true)&&!R.Cacheable(2,true));
        Check("cache-negative-index-not",!R.Cacheable(-1,false)&&!R.Cacheable(-1,true));
        Check("count-one",R.CacheableCount(1));
        Check("count-max",R.CacheableCount(R.MaxHandlers)&&R.MaxHandlers==8);
        Check("count-over-max-not",!R.CacheableCount(R.MaxHandlers+1));
        Check("count-zero-not",!R.CacheableCount(0)&&!R.CacheableCount(-1));

        // ---- fingerprints ----
        object o1=new object(),o2=new object();
        Check("fp-empty",R.SameFingerprint(new List<object>(),new List<object>()));
        Check("fp-same-objects",R.SameFingerprint(new List<object>{o1,o2},new List<object>{o1,o2}));
        Check("fp-other-object-differs",!R.SameFingerprint(new List<object>{o1},new List<object>{o2}));
        Check("fp-order-matters",!R.SameFingerprint(new List<object>{o1,o2},new List<object>{o2,o1}));
        Check("fp-length-differs",!R.SameFingerprint(new List<object>{o1},new List<object>{o1,o1}));
        Check("fp-equal-pointers",R.SameFingerprint(new List<object>{new IntPtr(42)},new List<object>{new IntPtr(42)}));
        Check("fp-different-pointers",!R.SameFingerprint(new List<object>{new IntPtr(42)},new List<object>{new IntPtr(43)}));
        Check("fp-equal-strings",R.SameFingerprint(new List<object>{new string('x',3)},new List<object>{new string('x',3)}));
        Check("fp-types",R.SameFingerprint(new List<object>{typeof(int)},new List<object>{typeof(int)})&&!R.SameFingerprint(new List<object>{typeof(int)},new List<object>{typeof(long)}));
        Check("fp-methods",R.SameFingerprint(new List<object>{a.Method},new List<object>{a2.Method})&&!R.SameFingerprint(new List<object>{a.Method},new List<object>{b.Method}));
        Check("fp-int-vs-long-differs",!R.SameFingerprint(new List<object>{1},new List<object>{1L}));
        Check("fp-pointer-vs-int-differs",!R.SameFingerprint(new List<object>{new IntPtr(1)},new List<object>{1}));
        Check("fp-null-vs-object-differs",!R.SameFingerprint(new List<object>{null},new List<object>{o1})&&!R.SameFingerprint(new List<object>{o1},new List<object>{null}));
        Check("fp-null-both",R.SameFingerprint(new List<object>{null},new List<object>{null}));
        Check("fp-equal-delegates-other-objects-differ",!R.SameFingerprint(new List<object>{a},new List<object>{a2}));
        Check("fp-null-lists",!R.SameFingerprint(null,new List<object>())&&!R.SameFingerprint(new List<object>(),null));
        Check("value-like",R.IsValueLike(typeof(int))&&R.IsValueLike("s")&&R.IsValueLike(new IntPtr(1))&&R.IsValueLike(5)&&R.IsValueLike(true)&&R.IsValueLike(a.Method)&&R.IsValueLike(DayOfWeek.Friday));
        Check("value-like-not",!R.IsValueLike(null)&&!R.IsValueLike(o1)&&!R.IsValueLike(a)&&!R.IsValueLike(new List<object>())&&!R.IsValueLike(1.5m));

        total=count;return failed;
    }
}
