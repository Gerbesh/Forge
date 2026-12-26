namespace Forge.UI;

/// <summary>Logical menu controls after mapping device buttons. No platform or controller ids.</summary>
[Flags]
public enum UiButtons { None=0, Previous=1, Next=2, Confirm=4, Back=8 }

/// <summary>One tracker per controller. A missing sample disconnects the device.</summary>
public sealed class UiGamepad
{
    UiButtons? previous;

    public UiButtons Read(UiButtons? current)
    {
        var before=previous;
        previous=current;
        // A button already down at connection or focus gain was pressed somewhere else.
        if (before is null || current is null) return UiButtons.None;
        var pressed=current.Value & ~before.Value;
        if (pressed.HasFlag(UiButtons.Back)) return UiButtons.Back;
        if (current.Value.HasFlag(UiButtons.Back)) return UiButtons.None;
        const UiButtons directions=UiButtons.Previous|UiButtons.Next;
        if ((current.Value & directions)==directions) return UiButtons.None;
        if ((pressed & directions)!=0) return pressed & directions;
        return pressed & UiButtons.Confirm;
    }
}
