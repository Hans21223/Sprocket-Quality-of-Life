using Sprocket.MeshEditing;
using Sprocket.Vehicles.PlateStructures.Design;

namespace SprocketQoL;

/// Context-aware tabbed inspector workspace for PlateStructureEditor (QoL 2.0 default layout).
/// Consolidates 12+ stacked sections into contextual top banners (Restore, Turret to Add-on) plus one compact
/// tabbed "Quality of Life" card (Build, Shape, Paint, Studio) whose Build tab filters tools to Sprocket's active
/// Points / Edges / Faces / Corners mode (with an optional "Show all build tools" toggle).
internal static class InspectorWorkspace
{
    static readonly string[] TabLabels = { "Build", "Shape", "Paint", "Studio" };
    static int activeTab;

    internal static bool IsShapeTabActive => Plugin.InspectorLayout?.Value == "Classic" || activeTab == 1;

    internal static void DrawStructure(PlateStructureEditor editor, Panel panel)
    {
        Hotkeys.Seen(editor);

        // Contextual top banners (only render when applicable: backup restore or turret-on-ring).
        RestoreSection.Draw(editor, panel);
        InspectorSection.Structure(editor, panel);

        bool freeform = editor.TryCast<FreeformPlateStructureEditor>() != null;
        var selectType = freeform && editor.meshEditor != null ? editor.meshEditor.SelectType : MeshEditType.None;
        bool showAll = Plugin.InspectorShowAllBuild?.Value ?? false;
        string modeLabel = selectType switch
        {
            MeshEditType.Vertex => "Points",
            MeshEditType.Edge => "Edges",
            MeshEditType.Face => "Faces",
            _ => freeform ? "Corners / Structure" : "Structure",
        };

        Ui.Inspector("Quality of Life", panel, () =>
        {
            var ui = Ui.Drawer(panel);
            if (ui == null) return;
            Ui.Section(panel, "Quality of Life");
            if (StatusPills.AnyMeshModeActive(out var activeModes))
                ui.InfoField("Active: " + activeModes, 1);
            ui.Tabs(TabLabels, activeTab, idx =>
            {
                activeTab = Math.Clamp(idx, 0, TabLabels.Length - 1);
                editor.RequestRedraw();
            });

            if (activeTab == 0 && freeform)
            {
                ui.InfoField($"Mode: {modeLabel}  ·  Quick menu: Ctrl+Click  ·  Repeat: Shift+R", 1);
                ui.ToggleField("Show all build tools", showAll, Ui.BoolCallback(v =>
                {
                    if (Plugin.InspectorShowAllBuild != null) Plugin.InspectorShowAllBuild.Value = v;
                    editor.RequestRedraw();
                }), "Off: show only tools matching your active Points / Edges / Faces / Corners mode. On: show every build tool section.");
            }
            else if (activeTab == 0)
            {
                ui.InfoField("Quick menu: Ctrl+Click  ·  Switch to Shape, Paint, or Studio tabs above.", 1);
            }
            else if (activeTab == 1)
            {
                ui.InfoField("Add-on Booleans, Merge, Scatter, Cloth drape, Mirror & OBJ tools.", 1);
            }
            else if (activeTab == 2)
            {
                ui.InfoField("Per-part Own Paint presets, camo, copy & paste.", 1);
            }
            else if (activeTab == 3)
            {
                ui.InfoField("Drawing Sheet Studio, blueprint views & OBJ export/import.", 1);
            }

            if (Plugin.QuickMenuStyle?.Value != "Classic List")
            {
                ui.Button("Customize Radial Wheel...", Ui.Callback(RadialWheelCustomizer.OpenWindow),
                    new Tip("Customize Radial Wheel", "Open the wheel-shaped bind editor to rearrange or customize slices on each context ring."));
            }
        });

        // Draw only the active tab's sections to keep the inspector calm and compact.
        switch (activeTab)
        {
            case 0: // Build
                if (showAll)
                {
                    if (selectType == MeshEditType.Face)
                    {
                        HoleQuality.Draw(editor, panel);
                        MergeFaces.Draw(editor, panel);
                        MeshTools.DrawForMode(editor, panel, selectType, showAll: true);
                    }
                    else
                    {
                        MeshTools.DrawForMode(editor, panel, selectType, showAll: true);
                        HoleQuality.Draw(editor, panel);
                        MergeFaces.Draw(editor, panel);
                    }
                }
                else
                {
                    MeshTools.DrawForMode(editor, panel, selectType, showAll: false);
                    if (selectType == MeshEditType.Face)
                    {
                        HoleQuality.Draw(editor, panel);
                        MergeFaces.Draw(editor, panel);
                    }
                }
                break;

            case 1: // Shape
                ShapeTools.Draw(editor, panel);
                ObjTransfer.Inspector(panel);
                break;

            case 2: // Paint
                PartPaint.Draw(editor, panel);
                break;

            case 3: // Studio
                DrawingSettings.Structure(editor, panel);
                ObjTransfer.Inspector(panel);
                break;
        }
    }
}
