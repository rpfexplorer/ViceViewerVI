using System.Windows;
using System.Windows.Controls;
using ViceViewerVI.Core;

namespace ViceViewerVI;

// A character's kit: a chooser of its outfits (full outfits first, then the shared sets) over the model view of the
// chosen one put together; a line under the chooser names the parts not drawn.
public sealed class OutfitView : DockPanel
{
    readonly PsoResource _kit;
    readonly ExplorerContext _ctx;
    readonly TextBlock _note = new() { Margin = new Thickness(8, 0, 8, 4), TextTrimming = TextTrimming.CharacterEllipsis };
    int _shown;   // the latest choice; a slower earlier build is dropped

    public OutfitView(PsoResource kit, List<(uint Id, int Links, float Scale)> outfits, ExplorerContext ctx)
    {
        _kit = kit; _ctx = ctx;
        var pick = new ComboBox { Margin = new Thickness(8, 6, 8, 4), MaxDropDownHeight = 600 };
        foreach (var o in outfits)
            pick.Items.Add(new ComboBoxItem { Tag = o.Id, Content = $"{ctx.Names.Joaat(o.Id) ?? o.Id.ToString("x8")}  ({(o.Scale > 0.5f ? "outfit" : "set")}, {o.Links} items)" });
        pick.SelectionChanged += (_, _) => { if (pick.SelectedItem is ComboBoxItem { Tag: uint id, Content: string label }) _ = Show(id, label); };
        SetDock(pick, Dock.Top); Children.Add(pick);
        SetDock(_note, Dock.Top); Children.Add(_note);
        Children.Add(new TextBlock { Text = "Loading...", Margin = new Thickness(8) });
        if (outfits.Count > 0) pick.SelectedIndex = 0;
    }

    // puts the outfit together on a worker thread, then swaps the model view in
    async Task Show(uint id, string label)
    {
        int me = ++_shown;
        _note.Text = "Putting the outfit together...";
        var missing = new List<string>();
        Drawable dr;
        try { dr = await Task.Run(() => Outfits.Join(Outfits.Parts(_kit, id, _ctx, missing), label)); }
        catch (Exception ex) { if (me == _shown) _note.Text = "Cannot put this outfit together: " + ex.Message; return; }
        if (me != _shown) return;
        _note.Text = missing.Count == 0 ? "All parts drawn." : $"Not drawn ({missing.Count}): {string.Join(", ", missing)}";
        _note.ToolTip = missing.Count == 0 ? null : string.Join("\n", missing);
        Children.RemoveAt(Children.Count - 1);
        Children.Add(new ModelView(dr, label, _ctx));
    }
}
