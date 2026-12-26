using System.Text.Json;
using Forge.UI;

namespace Forge;

/// <summary>Data for one order panel. Fixtures and running worlds share the same binding and paint path.</summary>
internal sealed record PanelState(string Goal,string Label,string Status,string Hint,int Score,
    bool Waiting,string Details,string Source,int Disabled)
{
    internal static PanelState From(IGame game,StudioDesign design,uint selected,bool developer,JsonElement actor)
    {
        JsonElement info=default;
        if (developer)
        {
            if (selected==game.Info.Actor) info=actor;
            else try { info=JsonSerializer.SerializeToElement(game.Inspect(selected),Wire.Json); }
                 catch (ArgumentException) { }
        }
        string Field(string key)=>info.ValueKind==JsonValueKind.Object && info.TryGetProperty(key,out var v)
            ?v.ToString():"";
        string obstacle=Field("blockedBy"), target=Field("target");
        string details=!developer ? "" : obstacle!="" ? design.Text("obstacle")+"  ·  ID "+obstacle :
            target!="" ? design.Text("target")+"  ·  ID "+target : design.Text("object")+"  ·  ID "+selected;
        int disabled=0;
        for(int i=0;i<design.Card.Actions.Length;i++)
            if (!game.CanApply(design.Card.Actions[i])) disabled|=1<<i;
        return new(game.Info.Goal,game.Label(selected),game.Status,
            selected==game.Info.Cargo ? design.Text("tip.cargo") : game.Hint,
            game.Score,game.Waiting,details,Field("source"),disabled);
    }
}

internal sealed partial class OrderPanel
{
    internal const int X=1078, Y=85, Width=344, Height=619;
    internal static UiLayout Bind(StudioDesign design,PanelState state,float scale,
        IReadOnlyList<ActionSpec> actions,Func<string,string> translate, UiTemplate? fallback=null)
    {
        var card=design.Card;
        var template=design.Panel ?? fallback ?? throw new InvalidDataException("Expected ui/order.json panel");
        if (template.Theme==null || !template.Theme.ContainsKey("warning"))
            throw new InvalidDataException("UI theme requires warning");
        var colors=new Dictionary<string,string>(template.Theme)
        {
            ["accent"]=card.Accent,["status"]=state.Waiting?template.Theme["warning"]:card.Accent
        };
        var controls=new UiNode[card.Actions.Length];
        for(int i=0;i<controls.Length;i++)
        {
            string id=card.Actions[i];
            var action=actions.Single(a=>a.Id==id);
            bool enabled=(state.Disabled&(1<<i))==0;
            bool primary=enabled && id==(state.Waiting?card.Waiting:card.Primary);
            controls[i]=new("action."+id,"button")
            {
                Action=id,Enabled=enabled,Text=action.Key==""?action.Title:action.Title+"    "+action.Key,Size=card.ActionSize,
                Align="center",Bold=true,Length=card.ActionHeight,PadX=9,Radius=8,
                Fill=primary?"accent":enabled?"button":"inactive",Color=primary?"paper":enabled?"ink":"quiet"
            };
        }
        var slots=new Dictionary<string,UiNode>
        {
            ["actions"]=new("buttons","column"){Gap=card.ActionGap,Children=controls},
            ["details"]=state.Details=="" ? new("space.details","box") :
                new("diagnostics","column")
                {
                    Fill="inactive",Radius=8,PadX=9,PadY=5,Children=[
                        new("target","text"){Text="$details",Color="ink",Size=14,Bold=true},
                        new("source","text"){Text="$source",Color="quiet",Size=13}
                    ]
                }
        };
        var values=new Dictionary<string,string>
        {
            ["goal"]=state.Goal,["label"]=state.Label,["hint"]=state.Hint,["score"]=state.Score.ToString("D2"),
            ["status"]=state.Status,["details"]=state.Details,["source"]=state.Source
        };
        return new(template with {Theme=colors},(int)Math.Round(Width*scale),(int)Math.Round(Height*scale),
            scale,values,translate,slots,card.Focus);
    }
}
