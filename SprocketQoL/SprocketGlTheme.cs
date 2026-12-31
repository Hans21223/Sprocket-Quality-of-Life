using UnityEngine;

namespace SprocketQoL;

/// Single shared Battle Editor (`Ui.cs`) GL renderer & widget toolkit for Sprocket QoL 2.0.
/// Pure GL.TRIANGLES + GL.LINES + GUI.Label — zero `GUI.DrawTexture` or `GUI.TextField` calls
/// so every overlay is 100% safe on Sprocket's stripped Unity 6 IL2CPP build.
internal static class SprocketGlTheme
{
    // Base-game / Battle Editor palette
    internal static readonly Color Back = new(0.020f, 0.022f, 0.021f, 0.94f);
    internal static readonly Color Raised = new(0.120f, 0.122f, 0.120f, 0.96f);
    internal static readonly Color Hover = new(0.220f, 0.222f, 0.218f, 0.98f);
    internal static readonly Color Field = new(0.180f, 0.182f, 0.180f, 0.96f);
    internal static readonly Color Edge = new(1f, 1f, 1f, 0.12f);
    internal static readonly Color Amber = new(0.93f, 0.62f, 0.30f, 1f);
    internal static readonly Color AmberFill = new(0.93f, 0.62f, 0.30f, 0.32f);
    internal static readonly Color OnAmber = new(0.10f, 0.07f, 0.02f, 1f);
    internal static readonly Color Ink = new(0.95f, 0.95f, 0.93f, 1f);
    internal static readonly Color Dim = new(0.62f, 0.62f, 0.60f, 1f);
    internal static readonly Color Error = new(0.92f, 0.32f, 0.26f, 1f);

    static Material? glMaterial;

    internal static bool EnsureMaterial()
    {
        if (glMaterial != null) return true;
        var shader = Shader.Find("Hidden/Internal-Colored") ?? Shader.Find("Sprites/Default") ?? Shader.Find("UI/Default");
        if (shader == null) return false;
        glMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        glMaterial.mainTexture = Texture2D.whiteTexture;
        glMaterial.SetInt("_SrcBlend", 5);  // SrcAlpha
        glMaterial.SetInt("_DstBlend", 10); // OneMinusSrcAlpha
        glMaterial.SetInt("_Cull", 0);
        glMaterial.SetInt("_ZWrite", 0);
        glMaterial.SetInt("_ZTest", 8);
        return true;
    }

    internal static bool BeginGlPass() => EnsureMaterial() && glMaterial!.SetPass(0);

    internal static void DrawQuad(Rect r, Color color)
    {
        GL.Begin(GL.TRIANGLES);
        GL.Color(color);
        GL.Vertex3(r.xMin, r.yMin, 0); GL.Vertex3(r.xMax, r.yMin, 0); GL.Vertex3(r.xMax, r.yMax, 0);
        GL.Vertex3(r.xMin, r.yMin, 0); GL.Vertex3(r.xMax, r.yMax, 0); GL.Vertex3(r.xMin, r.yMax, 0);
        GL.End();
    }

    internal static void DrawRectOutline(Rect r, Color color)
    {
        GL.Begin(GL.LINES);
        GL.Color(color);
        GL.Vertex3(r.xMin, r.yMin, 0); GL.Vertex3(r.xMax, r.yMin, 0);
        GL.Vertex3(r.xMax, r.yMin, 0); GL.Vertex3(r.xMax, r.yMax, 0);
        GL.Vertex3(r.xMax, r.yMax, 0); GL.Vertex3(r.xMin, r.yMax, 0);
        GL.Vertex3(r.xMin, r.yMax, 0); GL.Vertex3(r.xMin, r.yMin, 0);
        GL.End();
    }

    /// Sprocket / Battle Editor 4-corner L-brackets around an active tab, button, or card.
    internal static void DrawCornerBrackets(Rect r, Color color, float len = 6f)
    {
        float lx = Math.Min(len, r.width * 0.45f);
        float ly = Math.Min(len, r.height * 0.45f);
        GL.Begin(GL.LINES);
        GL.Color(color);
        // Top-left
        GL.Vertex3(r.xMin, r.yMin, 0); GL.Vertex3(r.xMin + lx, r.yMin, 0);
        GL.Vertex3(r.xMin, r.yMin, 0); GL.Vertex3(r.xMin, r.yMin + ly, 0);
        // Top-right
        GL.Vertex3(r.xMax, r.yMin, 0); GL.Vertex3(r.xMax - lx, r.yMin, 0);
        GL.Vertex3(r.xMax, r.yMin, 0); GL.Vertex3(r.xMax, r.yMin + ly, 0);
        // Bottom-left
        GL.Vertex3(r.xMin, r.yMax, 0); GL.Vertex3(r.xMin + lx, r.yMax, 0);
        GL.Vertex3(r.xMin, r.yMax, 0); GL.Vertex3(r.xMin, r.yMax - ly, 0);
        // Bottom-right
        GL.Vertex3(r.xMax, r.yMax, 0); GL.Vertex3(r.xMax - lx, r.yMax, 0);
        GL.Vertex3(r.xMax, r.yMax, 0); GL.Vertex3(r.xMax, r.yMax - ly, 0);
        GL.End();
    }

    /// Saves/restores `GUI.color` and `GUI.contentColor` around IMGUI label drawing so external mods can never tint text black.
    internal static void WithCleanGuiColor(Action draw)
    {
        var prevColor = GUI.color;
        var prevContent = GUI.contentColor;
        try
        {
            GUI.color = Color.white;
            GUI.contentColor = Color.white;
            draw();
        }
        finally
        {
            GUI.color = prevColor;
            GUI.contentColor = prevContent;
        }
    }

    /// Draws Battle Editor's value-bar scrubber (Field background, 32% Amber progress fill, 2px vertical Amber needle,
    /// left/right `-` / `+` stepper caps, and hover/typing Amber border). Call inside an active GL pixel-matrix pass.
    internal static void DrawScrubber(Rect field, float norm01, bool hovered, bool scrubbing, bool typing, bool minusHover, bool plusHover)
    {
        float f = Math.Clamp(norm01, 0f, 1f);
        bool hasSteppers = field.width >= 76f;
        float capW = hasSteppers ? 22f : 0f;
        var bar = hasSteppers
            ? new Rect(field.x + capW, field.y, field.width - capW * 2f, field.height)
            : field;

        // Value bar background
        DrawQuad(bar, typing ? new Color(0.14f, 0.142f, 0.14f, 0.98f) : Field);

        // 32% Amber progress fill + crisp 2px vertical Amber needle
        if (!typing && f > 0.001f)
        {
            float fillW = Math.Max(3f, bar.width * f);
            Color fillCol = (hovered || scrubbing)
                ? new Color(Amber.r, Amber.g, Amber.b, 0.42f)
                : AmberFill;
            DrawQuad(new Rect(bar.x, bar.y, fillW, bar.height), fillCol);
            float needleX = Math.Clamp(bar.x + bar.width * f - 1f, bar.x, bar.xMax - 2f);
            DrawQuad(new Rect(needleX, bar.y + 2f, 2f, Math.Max(2f, bar.height - 4f)), Amber);
        }

        // Left (-) and Right (+) stepper buttons
        if (hasSteppers)
        {
            var minusRect = new Rect(field.x, field.y, capW, field.height);
            var plusRect = new Rect(field.xMax - capW, field.y, capW, field.height);
            DrawQuad(minusRect, minusHover ? Hover : Raised);
            DrawQuad(plusRect, plusHover ? Hover : Raised);
            DrawRectOutline(minusRect, minusHover ? Amber : Edge);
            DrawRectOutline(plusRect, plusHover ? Amber : Edge);
        }

        Color border = (typing || scrubbing || hovered) ? Amber : Edge;
        DrawRectOutline(bar, border);
    }

    /// Projected 3D world-space circle with near-plane clipping (for Proportional Editing falloff ring).
    /// Call from an `OnGUI` `EventType.Repaint` pass.
    internal static void DrawCircle3D(Camera cam, Vector3 centerWorld, Vector3 normalWorld, float radiusMeters, Color color, int segs = 48)
    {
        if (Event.current?.type != EventType.Repaint || cam == null || radiusMeters <= 1e-4f || segs < 8 || !EnsureMaterial()) return;

        Vector3 n = normalWorld.sqrMagnitude > 1e-6f ? normalWorld.normalized : cam.transform.forward;
        Vector3 refAxis = MathF.Abs(Vector3.Dot(n, Vector3.up)) < 0.92f ? Vector3.up : Vector3.right;
        Vector3 u = Vector3.Cross(n, refAxis).normalized * radiusMeters;
        Vector3 v = Vector3.Cross(n, u).normalized * radiusMeters;
        float near = cam.nearClipPlane * 1.01f;

        bool begun = false, pushed = false;
        try
        {
            GL.PushMatrix(); pushed = true;
            GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
            if (!BeginGlPass()) return;
            GL.Begin(GL.LINES); begun = true;
            GL.Color(color);

            for (int i = 0; i < segs; i++)
            {
                float a0 = MathF.Tau * (i / (float)segs);
                float a1 = MathF.Tau * ((i + 1) / (float)segs);
                Vector3 w0 = centerWorld + u * MathF.Cos(a0) + v * MathF.Sin(a0);
                Vector3 w1 = centerWorld + u * MathF.Cos(a1) + v * MathF.Sin(a1);
                Vector3 p0 = cam.WorldToScreenPoint(w0);
                Vector3 p1 = cam.WorldToScreenPoint(w1);
                if (p0.z < near && p1.z < near) continue;
                if (p0.z < near)
                {
                    float t = (near - p0.z) / Math.Max(1e-5f, p1.z - p0.z);
                    p0 = cam.WorldToScreenPoint(Vector3.Lerp(w0, w1, t));
                }
                else if (p1.z < near)
                {
                    float t = (near - p1.z) / Math.Max(1e-5f, p0.z - p1.z);
                    p1 = cam.WorldToScreenPoint(Vector3.Lerp(w1, w0, t));
                }
                if (!float.IsFinite(p0.x) || !float.IsFinite(p0.y) || !float.IsFinite(p1.x) || !float.IsFinite(p1.y)) continue;
                GL.Vertex3(p0.x, Screen.height - p0.y, 0);
                GL.Vertex3(p1.x, Screen.height - p1.y, 0);
            }
        }
        finally
        {
            if (begun) GL.End();
            if (pushed) GL.PopMatrix();
        }
    }

    /// Subtle screen-space drag guide line with small arrowhead in GUI coordinates (Y down).
    /// Call from an `OnGUI` `EventType.Repaint` pass.
    internal static void DrawScreenArrow(Vector2 fromGui, Vector2 toGui, Color color)
    {
        if (Event.current?.type != EventType.Repaint || !EnsureMaterial()) return;
        Vector2 diff = toGui - fromGui;
        float len = diff.magnitude;
        if (len < 6f) return;
        Vector2 dir = diff / len;
        Vector2 perp = new(-dir.y, dir.x);
        float head = Math.Min(9f, len * 0.35f);

        bool begun = false, pushed = false;
        try
        {
            GL.PushMatrix(); pushed = true;
            GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
            if (!BeginGlPass()) return;
            GL.Begin(GL.LINES); begun = true;
            GL.Color(color);
            GL.Vertex3(fromGui.x, fromGui.y, 0); GL.Vertex3(toGui.x, toGui.y, 0);
            Vector2 wingL = toGui - dir * head + perp * (head * 0.5f);
            Vector2 wingR = toGui - dir * head - perp * (head * 0.5f);
            GL.Vertex3(toGui.x, toGui.y, 0); GL.Vertex3(wingL.x, wingL.y, 0);
            GL.Vertex3(toGui.x, toGui.y, 0); GL.Vertex3(wingR.x, wingR.y, 0);
        }
        finally
        {
            if (begun) GL.End();
            if (pushed) GL.PopMatrix();
        }
    }
}
