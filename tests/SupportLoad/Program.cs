using Depot;
using Forge;

// Independent direct simulation. Every profile has a distinct input schedule.
for(int start=0; start<64; start++)
for(int delay=40; delay<104; delay++)
{
    int clear=start+delay;
    var world=World.Create(42,"bfs");
    world.Step(start);
    world.Command("dispatch",0,0);
    world.Step(clear);
    world.Command("clear",0,0);
    world.Step(240);
    if(world.Delivered!=1) throw new InvalidOperationException("Bad fixture");
    Console.WriteLine(Wire.Text(new {start,clear,hash=world.Hash()}));
}
