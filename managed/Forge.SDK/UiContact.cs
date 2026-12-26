namespace Forge.UI;

/// <summary>A single primary tap on an action. Resolve hits against the current layout at both ends.</summary>
public sealed class UiContact
{
    (int Id,string Action)? active;

    public bool Owns(int id) => active?.Id==id;

    public bool Begin(int id,string? action,bool primary)
    {
        if (!primary || active!=null || action==null) return false;
        active=(id,action);
        return true;
    }

    public string? End(int id,string? releasedOver)
    {
        if (active is not { } target || target.Id!=id) return null;
        active=null;
        return target.Action==releasedOver?releasedOver:null;
    }

    public void Cancel() => active=null;
}
