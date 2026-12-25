using System.Numerics;
using System.Runtime.InteropServices;
namespace Forge;

[StructLayout(LayoutKind.Sequential)]
public readonly record struct Drop(float X,float Y,float Vx,float Vy,float HalfWidth,float Finish,float Radius,float Gravity);
[StructLayout(LayoutKind.Sequential)]
public readonly record struct Pin(float X,float Y,float Radius);
[StructLayout(LayoutKind.Sequential)]
public readonly record struct BallFrame(float X,float Y,uint Hits);
public interface IDropSolver
{
    BallFrame[] Trace(Drop shot, Pin[] pins);
}
public static class Physics2D
{
    public static IDropSolver Create(string solver)=>solver switch
    {
        "rapier"=>new Rapier(), "simple"=>new Impulses(),
        _=>throw new InvalidDataException("Expected rapier or simple physics")
    };
    sealed class Rapier:IDropSolver
    {
        [DllImport("forge_modules")] static extern unsafe int forge_trace(Drop* s, Pin* pins,nuint count,BallFrame* frames,nuint capacity);
        public unsafe BallFrame[] Trace(Drop shot,Pin[] pins)
        {
            Rules.CheckAbi();
            BallFrame[] samples=new BallFrame[400];
            fixed(Pin* p=pins)fixed(BallFrame* dst=samples)
            {
                int n=forge_trace(&shot,p,(nuint)pins.Length,dst,(nuint)samples.Length);
                if(n is <2 or >400) throw new InvalidDataException($"Invalid drop or no landing within 20 seconds ({n})");
                return samples[..n];
            }
        }
    }

    // Independent frictionless reference solver. Six substeps per game tick.
    sealed class Impulses:IDropSolver
    {
        public BallFrame[] Trace(Drop s,Pin[] pins)
        {
            if(pins.Length>512||s.Gravity<=0||s.Radius<=0||s.HalfWidth<=s.Radius+Math.Abs(s.X)||s.Y<=s.Finish||
                pins.Any(k=>!float.IsFinite(k.X+k.Y+k.Radius)||k.Radius<=0))throw new InvalidDataException("Invalid drop");
            Vector2 p=new(s.X,s.Y),v=new(s.Vx,s.Vy);
            var result=new List<BallFrame>{new(p.X,p.Y,0)};
            uint hits=0;
            const float dt=1f/120;
            for(int step=1;step<400;step++)
            {
                for(int sub=0;sub<6;sub++)
                {
                    v.Y-=dt*s.Gravity; p+=v*dt;
                    if(Math.Abs(p.X)>s.HalfWidth-s.Radius)
                    {
                        p.X=MathF.CopySign(s.HalfWidth-s.Radius,p.X);
                        v.X=-MathF.CopySign(Math.Abs(v.X)*.71f,p.X);
                    }
                    foreach(var pin in pins)
                    {
                        Vector2 d=p-new Vector2(pin.X,pin.Y);
                        float r=s.Radius+pin.Radius;
                        if(d.LengthSquared()>=r*r)continue;
                        Vector2 normal=d==Vector2.Zero?Vector2.UnitY:Vector2.Normalize(d);
                        p+=normal*(r-d.Length());
                        float vn=Vector2.Dot(v,normal);
                        if(vn<0){v-=normal*(1.62f*vn); hits++;}
                    }
                }
                result.Add(new(p.X,p.Y,hits));
                if(p.Y<=s.Finish) return result.ToArray();
            }
            throw new InvalidDataException("No landing in 20 seconds");
        }
    }
}

public sealed class Rules
{
    [DllImport("forge_modules")] static extern uint forge_modules_abi();
    [DllImport("forge_modules")] static extern unsafe int forge_score(uint language,byte* bytes,nuint length,int points,int hits,int turn);
    internal static void CheckAbi()
    {
        if(forge_modules_abi()!=1)throw new NotSupportedException("Unsupported Forge module ABI");
    }
    readonly uint kind;
    public string Language=>kind switch{1=>"lua",2=>"wasm",_=>"off"};
    readonly byte[] code;
    public Rules(string language,byte[] source,int abi=1)
    {
        if(abi!=1)throw new NotSupportedException("Unsupported scoring ABI");
        kind=language switch{"off"=>0u,"lua"=>1u,"wasm"=>2u,_=>throw new InvalidDataException("Unknown score language")};
        code=source.ToArray();
        if(kind!=0){CheckAbi();Evaluate(10,2,1);}
    }
    public unsafe int Evaluate(int points,int hits,int turn)
    {
        if(kind==0)return points;
        fixed(byte* ptr=code)
        {
            int value=forge_score(kind,ptr,(nuint)code.Length,points,hits,turn);
            if(value<0)throw new InvalidDataException("Invalid scoring module, result or resource budget");
            return value;
        }
    }
}
