using Forge;
using System.Numerics;
using System.Text.Json;

internal static class FrameArchiveTests
{
    internal static void Check(FrameRenderer renderer, Shot shot, Vertex[] actor)
    {
        string project = Directory.CreateTempSubdirectory("forge-frames-").FullName;
        try
        {
            const int w=1920, h=1080;
            renderer.Draw(w,h,shot,actor);
            var p=renderer.Project(actor.Select(v=>v.Position).Aggregate(Vector3.Add)/3);
            int x=(int)p.X, y=(int)p.Y;
            if(renderer.IdAt(x,y)!=77 || renderer.Normals.Length!=0) throw new Exception("Test needs an ordinary draw");
            var expected=renderer.SurfaceAt(x,y)!.Value;
            var hud=new byte[w*h*4];
            hud[4*(y*w+x+1)+3]=255;
            var color=renderer.Pixels.ToArray();
            color[4*(y*w+x)+2]=119;
            string state="arriving";
            var a=renderer.Archive(project,"side","main",17,id=>new { id, state },color,hud,
                [new FrameControl("front",x,y,3,1),new FrameControl("back",x,y,3,1)]);
            if(renderer.CaptureLayers || renderer.Normals.Length!=w*h || !a.Pixels.ContainsKey(77))
                throw new Exception("Layer replay lost the actor or changed subsequent capture settings");
            state="reused";
            renderer.Draw(w,h,shot,actor);
            var b=renderer.Archive(project,"side","main",17,id=>new { id,state },ui:[new("map",x,y,1,1)]);
            renderer.Draw(w,h,shot);
            if(a.Frame==b.Frame || renderer.IdAt(x,y)==77)throw new Exception("Scene did not change");
            JsonElement Pixel(SavedFrame f,int px,int py) => JsonSerializer.SerializeToElement(
                FrameArchive.Inspect(project,"side",f.Frame,px,py,"main"),Wire.Json);
            var old=Pixel(a,x,y);
            float[] xyz=old.GetProperty("position").Deserialize<float[]>()!;
            if(old.GetProperty("id").GetUInt32()!=77 ||
               old.GetProperty("surface").GetProperty("rgb")[0].GetInt32()!=119 ||
               old.GetProperty("observation").GetProperty("state").GetString()!="arriving" ||
               Vector3.Distance(expected,new(xyz[0],xyz[1],xyz[2]))>.001f ||
               Pixel(a,x+1,y).GetProperty("observation").GetProperty("bounds").GetProperty("name").GetString()!="front" ||
               Pixel(b,x,y).GetProperty("observation").GetProperty("kind").GetString()!="ui" ||
               Pixel(b,x+1,y).GetProperty("observation").GetProperty("state").GetString()!="reused")
                throw new Exception("Historical projection, HUD mask or game observation changed");
            var region=FrameArchive.InspectRegion(project,"side",a.Frame,new(x,y,3,1),"main");
            var sel=region.Selection;
            if (region.Tick!=17 || region.Branch!="main" || sel.ObjectPixels!=2 || sel.UiPixels!=1 ||
                sel.Background+sel.Unassigned!=0 || sel.Objects.Single() is not { Id:77, State:"arriving" } actorHit ||
                actorHit.Point!=new FramePoint(x,y,2) || actorHit.Visible!=new FrameBox(x,y,3,1) ||
                sel.Controls.Single() is not { Index:0,Name:"front" } button ||
                button.Point!=new FramePoint(x+1,y,1))
                throw new Exception("HUD hole, stacking order or representative pixel lost");
            var full=FrameArchive.InspectRegion(project,"side",a.Frame,new(0,0,w,h)).Selection;
            if (full.TotalObjects!=a.Pixels.Count || full.ObjectPixels!=a.Pixels.Values.Sum(p=>p.Count) ||
                full.Objects.Any(o=>Pixel(a,o.Point.X,o.Point.Y).GetProperty("id").GetUInt32()!=o.Id))
                throw new Exception("Area disagrees with visible pixel observations");
            var partial=FrameArchive.InspectRegion(project,"side",a.Frame,new(0,0,w,h),limit:1).Selection;
            if (partial.Objects.Length!=1 || partial.TotalObjects!=full.TotalObjects ||
                partial.ObjectPixels!=full.ObjectPixels || partial.Objects[0]!=full.Objects[0])
                throw new Exception("Hit limit changed totals");
            var live=FrameArchive.Select(w,h,new("scene",13,1,6,1),[3,7,9,7,3,0],
                [new("same",15,1,1,1),new("same",18,1,3,1)],new(13,1,9,1));
            if (live.ObjectPixels!=4 || live.UiPixels!=4 || live.Background!=1 ||
                live.Objects.Length!=2 || live.Objects[0].Id!=3 || live.Controls[0].Index!=1 ||
                live.Objects[0].Point!=new FramePoint(17,1,2))
                throw new Exception("Live screen offset, equal-area sorting or duplicate captions");
            foreach (var box in new[]{new FrameBox(x,y,int.MaxValue,1),new(-1,y,2,2),new(w,0,1,1),new(0,0,1,0)})
                try { FrameArchive.InspectRegion(project,"side",a.Frame,box); throw new Exception("Invalid region"); }
                catch(ArgumentOutOfRangeException) { }
            foreach(var (id,point) in a.Pixels)
                if(Pixel(a,point.X,point.Y).GetProperty("id").GetUInt32()!=id)throw new Exception("Sample hidden");
            try { FrameArchive.Inspect(project,"side",a.Frame,x,y,"wrong"); throw new Exception("Wrong branch accepted"); }
            catch(InvalidDataException) { }
            try { Pixel(a,w,0); throw new Exception("Outside image accepted"); }
            catch(ArgumentOutOfRangeException) { }
            try { FrameArchive.Inspect(project,"side","..",0,0); throw new Exception("Invalid frame ID accepted"); }
            catch(ArgumentException) { }
            var invalid=renderer.Depth.ToArray();
            invalid[y*w+x]=float.NaN;
            renderer.CaptureLayers=true;
            renderer.ReadPicking();
            renderer.CaptureLayers=false;
            try
            {
                FrameArchive.Save(project,"side","main",18,Matrix4x4.Identity,
                    new FrameImage(w,h,color,renderer.Ids,invalid,renderer.Normals,renderer.LightMap),_=>null);
                throw new Exception("Invalid depth accepted");
            }
            catch(InvalidDataException) { }
            if(Directory.GetDirectories(Path.GetDirectoryName(a.Directory)!).Length!=2)
                throw new Exception("Published an incomplete archive");
            Console.WriteLine("Standalone archives: immutable state, world projection, HUD mask and failure cleanup passed");
        }
        finally { Directory.Delete(project,true); }
    }
}
