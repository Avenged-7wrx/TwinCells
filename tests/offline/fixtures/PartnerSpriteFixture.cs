// The PowerShell fixture inserts the PDB-matched production members in place of the markers.
// Only the HashLink properties and the net entry point are stand-ins.
using System;
using System.Runtime.InteropServices;

namespace dc.h2d
{
    internal class Object
    {
        public IntPtr HashlinkPointer;
        public Object Parent;
        public double EffectiveAlpha => alpha * (Parent?.EffectiveAlpha ?? 1);
        public double x, y;
        public int Writes;
        private double value = 1;
        public double alpha { get => value; set { this.value = value; Writes++; } }
    }
}

public static class PartnerSpriteFixture
{
    /*SpriteFade*/
    internal class Flags { public int length; public IntPtr bytes; }
    internal class Map { public int wid, hei; public Flags collisions; }
    internal class Level { public Map map; }
    internal class Kinghead
    {
        public dc.h2d.Object headContainer, headParticleContainer;
        private SpriteFade _worldFade;
        /*ApplyMotionFade*/
    }
    internal class GhostKing
    {
        public dc.h2d.Object spr;
        public Kinghead head;
        public bool MotionPlaced;
        public IntPtr MotionSprite;
        public SpriteFade MotionFade;
        public long MotionTransition;
        public Func<int,int,bool> MotionSolid;
    }
    internal class NetNode
    {
        public bool Fresh, Pin, Downed, Solid;
        public double Opacity;
        internal long PresentPosition(int id, long now, bool interpolate, double rawX, double rawY,
            double offset, Func<int,int,bool> solid, bool fresh, bool pin, out double x, out double y,
            out double opacity, bool downedView = false)
        {
            Fresh = fresh; Pin = pin; Downed = downedView; Solid = solid(1,0);
            x = rawX; y = rawY + offset; opacity = fresh ? 0 : Opacity;
            return 7;
        }
    }

    /*CollisionReader*/
    /*PlaceMotionSprite*/

    private static void Check(bool ok, string detail) { if (!ok) throw new Exception(detail); }

    public static void Collision()
    {
        var flags = new Flags { length = 6 };
        var map = new Map { wid=3, hei=2, collisions=flags };
        var level = new Level { map=map };
        Check(CollisionReader(new Level()) == null, "absent grid");
        map.wid++; Check(CollisionReader(level) == null, "short grid"); map.wid--;
        var solid = CollisionReader(level);
        IntPtr a=Marshal.AllocHGlobal(24), b=Marshal.AllocHGlobal(24);
        try
        {
            for (int i=0; i<6; i++)
            {
                Marshal.WriteInt32(a, i*4, i%2 == 0 ? 4 : 1 + i%3);
                Marshal.WriteInt32(b, i*4, i%2 == 0 ? 3 : 0);
            }
            flags.bytes=a;
            Check(!solid(0,0) && solid(1,0) && !solid(2,0) && solid(0,1) && !solid(1,1) && solid(2,1), "cell stride and low-bit mask");
            Check(solid(-1,0) && solid(3,0) && solid(0,-1) && solid(0,2), "bounds");
            flags.bytes=b; Check(solid(0,0) && !solid(0,1), "changed native buffer");
            flags.bytes=IntPtr.Zero; Check(solid(0,0), "absent buffer");
        }
        finally { Marshal.FreeHGlobal(a); Marshal.FreeHGlobal(b); }
    }

    public static void Alpha()
    {
        var fade=new SpriteFade();
        var body=new dc.h2d.Object { HashlinkPointer=(IntPtr)1, alpha=.8 };
        fade.Apply(null,0);
        fade.Apply(body,0); fade.Apply(body,.5);
        Check(body.alpha==.4,"proportional reveal");
        body.alpha=.6; fade.Apply(body,.75);
        Check(Math.Abs(body.alpha-.45)<1e-10,"external alpha during reveal");
        fade.Apply(body,1); Check(body.alpha==.6,"external alpha restored");
        int writes=body.Writes;
        fade.Apply(body,1); Check(writes==body.Writes,"opaque frame writes alpha");
    }

    private static GhostKing Ghost()
    {
        var body = new dc.h2d.Object { HashlinkPointer=(IntPtr)1, alpha=.8 };
        var attachRoot = new dc.h2d.Object { Parent=body };
        return new GhostKing {
            spr=body, head=new Kinghead { headParticleContainer=new dc.h2d.Object { HashlinkPointer=(IntPtr)3, Parent=attachRoot, alpha=.6 } },
            MotionSolid=(x,y)=>x==1 && y==0
        };
    }

    public static void Replacement()
    {
        var king=Ghost();
        var net=new NetNode { Opacity=.5 };
        PlaceMotionSprite(net,2,king,0,20,40,-.2,true,false);
        Check(net.Fresh && net.Solid && king.MotionTransition==7 && king.spr.alpha==0 && king.spr.x==20 && king.spr.y==39.8,"first landing or tile delegate");
        PlaceMotionSprite(net,2,king,1,20,40,0,false,true);
        Check(!net.Fresh && net.Pin && king.spr.alpha==.4,"second placement restarted reveal");
        king.spr=new dc.h2d.Object { HashlinkPointer=(IntPtr)2, alpha=.5 };
        PlaceMotionSprite(net,2,king,2,20,40,0,false,false);
        Check(net.Fresh && king.spr.alpha==0,"replacement body at same slot did not reveal");
        PlaceMotionSprite(net,2,king,3,20,40,0,false,false);
        Check(king.spr.alpha==.25,"replacement lost its own alpha");
    }

    public static void WorldHead()
    {
        var king=Ghost();
        var net=new NetNode { Opacity=.5 };
        PlaceMotionSprite(net,2,king,0,0,0,0,false,false);
        var particles=king.head.headParticleContainer;
        Check(particles.EffectiveAlpha==0,"world head remains visible on a hidden landing");
        PlaceMotionSprite(net,2,king,1,0,0,0,false,false);
        Check(Math.Abs(particles.EffectiveAlpha-.24)<1e-10,"half reveal must multiply the body and particle base alpha once, effective="+particles.EffectiveAlpha);
        net.Opacity=1; PlaceMotionSprite(net,2,king,2,0,0,0,false,false);
        Check(Math.Abs(particles.EffectiveAlpha-.48)<1e-10,"world head alpha restoration");
        king.head.headContainer=new dc.h2d.Object { Parent=king.spr };
        particles.Parent=king.head.headContainer;
        int writes=king.head.headParticleContainer.Writes;
        net.Opacity=.5; PlaceMotionSprite(net,2,king,3,0,0,0,false,false);
        Check(king.head.headParticleContainer.Writes==writes,"child head receives the fade twice");
    }

    public static long Allocations(int frames)
    {
        var king=Ghost();
        var net=new NetNode();
        var flags=new Flags { length=4, bytes=Marshal.AllocHGlobal(16) };
        try
        {
            Marshal.WriteInt32(flags.bytes,4,1);
            king.MotionSolid=CollisionReader(new Level { map=new Map { wid=2, hei=2, collisions=flags } });
            long before=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0; i<frames; i++)
            {
                net.Opacity=Math.Min((i%120)/10.0,1);
                PlaceMotionSprite(net,2,king,i,i,-i,0,true,false);
            }
            return GC.GetAllocatedBytesForCurrentThread()-before;
        }
        finally { Marshal.FreeHGlobal(flags.bytes); }
    }
}
