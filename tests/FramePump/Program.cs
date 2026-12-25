using Forge;
using System.Diagnostics;

using var pump = new FramePump<long>();
long elapsed=0;
long Advance(long us) => elapsed+=us;
long expected=0;
var timer=Stopwatch.StartNew();
for (var i=0;i<2000;i++)
{
    int dt=i*991%100000;
    expected+=dt;
    if (i%2==0)
    {
        pump.Start(dt,Advance);
        try { pump.Step(1,Advance); throw new Exception("second writer"); }
        catch (InvalidOperationException) {}
        if (pump.Join()!=expected) throw new Exception("worker time drift");
    }
    else if (pump.Step(dt,Advance)!=expected) throw new Exception("frame time drift");
    string command="{\"z\":1,\"a\":\"é\",\"n\":"+i+"}";
    if(pump.Dispatch(command,s=>s)!=command) throw new Exception("wire changed payload");
}
if(pump.Commands!=2000 || pump.Dispatched!=1000 || pump.Sequence!=4000) throw new Exception("cursor mismatch");
pump.Start(0,_=>throw new ArithmeticException());
try { pump.Join(); throw new Exception("worker exception lost"); }
catch (ArithmeticException) {}
if (pump.Pending || pump.Step(0,Advance)!=expected) throw new Exception("failed recovery");
Console.WriteLine($"{pump.Sequence} ordered inputs and frames, {timer.Elapsed.TotalMilliseconds:F1} ms");
