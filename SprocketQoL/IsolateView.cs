using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Sprocket.Vehicles;
using Sprocket.Vehicles.Overlays;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace SprocketQoL;

/// Part visibility (F2 / F3 / F4): hide selected parts (stackable), isolate selected parts (local view), or show all.
/// Hidden parts' colliders and decals are always disabled so clicks pass straight through; when Hidden part opacity is
/// above 0% in Mod Options, hidden parts render with a shared semi-transparent HDRP ghost material instead of vanishing.
internal static class IsolateView
{
    sealed class SavedRenderer
    {
        public readonly Renderer Renderer;
        public readonly Il2CppReferenceArray<Material> SharedMaterials;
        public readonly ShadowCastingMode ShadowMode;
        public bool Ghosted;

        public SavedRenderer(Renderer renderer, Il2CppReferenceArray<Material> sharedMaterials, ShadowCastingMode shadowMode)
        {
            Renderer = renderer;
            SharedMaterials = sharedMaterials;
            ShadowMode = shadowMode;
        }
    }

    static readonly PartVisibilityState state = new();
    static readonly Dictionary<IntPtr, SavedRenderer> renderers = new();
    static readonly Dictionary<IntPtr, Collider> colliders = new();
    static readonly Dictionary<IntPtr, DecalProjector> projectors = new();
    static readonly string[] GhostColorNames =
    {
        "_BaseColor", "_Color", "_UnlitColor", "_UnlitColour", "_Unlit_Colour",
        "_Unlit_Outside_Colour", "_LitColour", "_Lit_Colour", "_Lit_Outside_Colour"
    };
    static readonly List<(string Prop, Color BaseColor)> ghostColorProps = new();
    static Material? ghostMaterial;
    static float appliedOpacity = -1f;
    static float lastModeOpacity = -1f;
    static IntPtr target;
    static int session;
    static float next;
    internal static bool Active => state.HasHidden;

    static float CurrentOpacity() => PartVisibilityState.ClampOpacity(Plugin.HiddenPartOpacity?.Value ?? 0f);

    internal static void Keys()
    {
        if (MeshTools.Typing()) return;
        if (Keybinds.Pressed("hideParts")) HideSelected();
        if (Keybinds.Pressed("isolate")) Toggle();
        if (Keybinds.Pressed("showAllParts")) ShowAllWithFeedback();
    }

    internal static void HideSelected()
    {
        var editor = DesignEditor.Instance;
        if (editor == null || editor.CaptureBlocked()) return;
        if (!editor.IsReady || editor.IsBusy || editor.Core?.Editor?.OperationInProgress == true) return;
        var selected = editor.SelectedParts();
        if (selected.Count == 0) { editor.Say("Select parts to hide first.", 4); return; }
        var currentTarget = editor.Core?.Target?.Pointer ?? IntPtr.Zero;
        if (currentTarget == IntPtr.Zero) return;
        if (target != IntPtr.Zero && (target != currentTarget || session != editor.Session)) Show();
        target = currentTarget;
        session = editor.Session;
        int added = state.HideSelected(selected);
        if (added == 0) { editor.Say("Selected parts are already hidden.", 3); return; }
        try { ApplyHidden(editor); }
        catch { Show(); throw; }
        next = Time.unscaledTime + .5f;
        editor.Say($"Hidden {state.Hidden.Count} part{(state.Hidden.Count == 1 ? "" : "s")}. {Keybinds.Shown("showAllParts")} shows all.", 4);
    }

    internal static void Toggle()
    {
        var editor = DesignEditor.Instance;
        if (editor == null || editor.CaptureBlocked()) return;
        if (!editor.IsReady || editor.IsBusy || editor.Core?.Editor?.OperationInProgress == true) return;
        var currentTarget = editor.Core?.Target?.Pointer ?? IntPtr.Zero;
        if (currentTarget == IntPtr.Zero) return;
        if (target != IntPtr.Zero && (target != currentTarget || session != editor.Session)) Show();
        var selected = editor.SelectedParts();
        var allIds = editor.AllParts().Select(p => (int)p.VUID).ToList();
        var result = state.IsolateSelected(allIds, selected);
        switch (result)
        {
            case PartVisibilityState.IsolateResult.NoOp:
                editor.Say("Select the parts to keep in view first.", 4);
                return;
            case PartVisibilityState.IsolateResult.NothingToHide:
                editor.Say("Nothing else to hide.", 3);
                return;
            case PartVisibilityState.IsolateResult.Cleared:
                RestoreAll();
                editor.Say("Showing all parts.", 3);
                return;
            case PartVisibilityState.IsolateResult.Isolated:
                target = currentTarget;
                session = editor.Session;
                try { ApplyHidden(editor); }
                catch { Show(); throw; }
                next = Time.unscaledTime + .5f;
                editor.Say($"Showing only the selected parts. {Keybinds.Shown("isolate")} or {Keybinds.Shown("showAllParts")} shows the rest.", 5);
                return;
        }
    }

    internal static void ShowAllWithFeedback()
    {
        var editor = DesignEditor.Instance;
        if (editor == null || editor.CaptureBlocked()) return;
        if (!Active) { editor.Say("No hidden parts.", 3); return; }
        Show();
        editor.Say("Showing all parts.", 3);
    }

    internal static void Tick()
    {
        if (!Active) return;
        var editor = DesignEditor.Instance;
        if (editor?.IsReady != true || editor.Session != session || editor.Core?.Target?.Pointer != target) { Show(); return; }
        float opacity = CurrentOpacity();
        if (MathF.Abs(opacity - lastModeOpacity) > 1e-3f) RefreshOpacity();
        if (Time.unscaledTime < next || editor.IsBusy || PhotoShot.Capturing || DrawingSheet.Capturing) return;
        next = Time.unscaledTime + .5f;
        // Mesh edits can rebuild renderers/colliders without replacing the vehicle.
        // Newly built hidden parts must remain hidden/unpickable until shown again.
        try { ApplyHidden(editor); }
        catch { Show(); throw; }
    }

    internal static void RefreshOpacity()
    {
        if (!Active) return;
        float opacity = CurrentOpacity();
        lastModeOpacity = opacity;
        bool ghost = PartVisibilityState.IsGhostMode(opacity);
        var mat = ghost ? EnsureGhostMaterial(opacity) : null;
        if (ghost && mat == null) ghost = false;
        foreach (var entry in renderers.Values)
            ApplyRendererMode(entry, ghost, mat);
    }

    static Material? EnsureGhostMaterial(float opacityPercent)
    {
        if (ghostMaterial == null)
        {
            ghostColorProps.Clear();
            Material? template = null;
            try
            {
                foreach (var obj in Resources.FindObjectsOfTypeAll(Il2CppType.Of<InteriorOverlayDefinition>()))
                {
                    if (obj?.TryCast<InteriorOverlayDefinition>() is { xRayMaterial: { } xray })
                    {
                        template = xray;
                        break;
                    }
                }
            }
            catch { }

            if (template != null)
            {
                ghostMaterial = new Material(template) { hideFlags = HideFlags.HideAndDontSave };
            }
            else
            {
                var shader = Shader.Find("Shader Graphs/FresnelTransparentUnlit")
                    ?? Shader.Find("HDRP/Unlit")
                    ?? Shader.Find("Sprites/Default");
                if (shader == null) return null;
                ghostMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            }

            foreach (var prop in GhostColorNames)
                if (ghostMaterial.HasProperty(prop))
                    ghostColorProps.Add((prop, ghostMaterial.GetColor(prop)));
            appliedOpacity = -1f;
        }

        if (MathF.Abs(appliedOpacity - opacityPercent) > 1e-3f)
        {
            float alpha = PartVisibilityState.OpacityAlpha(opacityPercent);
            foreach (var (prop, baseColor) in ghostColorProps)
                ghostMaterial.SetColor(prop, new Color(baseColor.r, baseColor.g, baseColor.b, alpha));
            appliedOpacity = opacityPercent;
        }
        return ghostMaterial;
    }

    static void ApplyRendererMode(SavedRenderer entry, bool ghost, Material? mat)
    {
        try
        {
            var r = entry.Renderer;
            if (r == null) return;
            if (ghost && mat != null)
            {
                if (!entry.Ghosted)
                {
                    int count = Math.Max(1, entry.SharedMaterials?.Length ?? 1);
                    var arr = new Il2CppReferenceArray<Material>(count);
                    for (int i = 0; i < count; i++) arr[i] = mat;
                    r.sharedMaterials = arr;
                    r.shadowCastingMode = ShadowCastingMode.Off;
                    entry.Ghosted = true;
                }
                r.enabled = true;
            }
            else
            {
                if (entry.Ghosted)
                {
                    if (entry.SharedMaterials != null) r.sharedMaterials = entry.SharedMaterials;
                    r.shadowCastingMode = entry.ShadowMode;
                    entry.Ghosted = false;
                }
                r.enabled = false;
            }
        }
        catch { }
    }

    static void RestoreRenderer(SavedRenderer entry)
    {
        try
        {
            var r = entry.Renderer;
            if (r == null) return;
            if (entry.Ghosted)
            {
                if (entry.SharedMaterials != null) r.sharedMaterials = entry.SharedMaterials;
                r.shadowCastingMode = entry.ShadowMode;
                entry.Ghosted = false;
            }
            r.enabled = true;
        }
        catch { }
    }

    static void ApplyHidden(DesignEditor editor)
    {
        var design = editor.AllParts().Select(p => p.Pointer).ToHashSet();
        // A part's own renderers, colliders and decals: those whose nearest part is it (a part's children are parts too).
        bool ShouldHide(Component c) =>
            c != null && c.GetComponentInParent<VehicleObject>() is { } part && design.Contains(part.Pointer) && state.IsHidden((int)part.VUID);

        // Restore any previously hidden components whose part is no longer in the hidden set (e.g. re-isolating a different subset).
        foreach (var ptr in renderers.Keys.ToList())
        {
            var entry = renderers[ptr];
            bool keepHidden = false;
            try { keepHidden = entry.Renderer != null && ShouldHide(entry.Renderer); } catch { }
            if (!keepHidden) { RestoreRenderer(entry); renderers.Remove(ptr); }
        }
        foreach (var ptr in colliders.Keys.ToList())
        {
            var c = colliders[ptr];
            bool keepHidden = false;
            try { keepHidden = c != null && ShouldHide(c); } catch { }
            if (!keepHidden) { try { if (c != null) c.enabled = true; } catch { } colliders.Remove(ptr); }
        }
        foreach (var ptr in projectors.Keys.ToList())
        {
            var d = projectors[ptr];
            bool keepHidden = false;
            try { keepHidden = d != null && ShouldHide(d); } catch { }
            if (!keepHidden) { try { if (d != null) d.enabled = true; } catch { } projectors.Remove(ptr); }
        }

        float opacity = CurrentOpacity();
        lastModeOpacity = opacity;
        bool ghost = PartVisibilityState.IsGhostMode(opacity);
        var mat = ghost ? EnsureGhostMaterial(opacity) : null;
        if (ghost && mat == null) ghost = false;

        foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Renderer>()))
        {
            if (o?.TryCast<Renderer>() is not { } r || !ShouldHide(r)) continue;
            if (!renderers.TryGetValue(r.Pointer, out var entry))
            {
                if (!r.enabled) continue;
                entry = new SavedRenderer(r, r.sharedMaterials, r.shadowCastingMode);
                renderers[r.Pointer] = entry;
            }
            ApplyRendererMode(entry, ghost, mat);
        }
        foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Collider>()))
        {
            if (o?.TryCast<Collider>() is { enabled: true } c && ShouldHide(c))
            {
                if (!colliders.ContainsKey(c.Pointer)) colliders[c.Pointer] = c;
                c.enabled = false;
            }
        }
        foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<DecalProjector>()))
        {
            if (o?.TryCast<DecalProjector>() is { enabled: true } d && ShouldHide(d))
            {
                if (!projectors.ContainsKey(d.Pointer)) projectors[d.Pointer] = d;
                d.enabled = false;
            }
        }
    }

    static void RestoreAll()
    {
        // A destroyed component must not prevent restoring the other parts.
        foreach (var entry in renderers.Values) RestoreRenderer(entry);
        foreach (var c in colliders.Values) try { if (c != null) c.enabled = true; } catch { }
        foreach (var d in projectors.Values) try { if (d != null) d.enabled = true; } catch { }
        renderers.Clear(); colliders.Clear(); projectors.Clear();
        target = IntPtr.Zero; next = 0; lastModeOpacity = -1f;
    }

    /// Everything hidden back on (parts the game has since rebuilt are new objects, shown already).
    internal static void Show()
    {
        state.ShowAll();
        RestoreAll();
    }

    /// Editor closed or component destroyed: restore everything and release the cloned ghost material.
    internal static void LeftEditor()
    {
        Show();
        if (ghostMaterial != null)
        {
            try { UnityEngine.Object.Destroy(ghostMaterial); } catch { }
            ghostMaterial = null;
            ghostColorProps.Clear();
            appliedOpacity = -1f;
        }
    }
}
