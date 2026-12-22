using System.Numerics;
using SprocketQoL;

static class ObjExportGeometryTests
{
    public static void Run()
    {
        int checks = 0;
        void Check(bool ok, string why) { checks++; if (!ok) throw new Exception("OBJ export: " + why); }
        bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 1e-5f;

        // Base-game prebuilt models (no plateStructure component) must never be exportable.
        foreach (var stock in new[]
        {
            new[] { "combustionEngine", "model" },
            new[] { "powertrain", "model" },
            new[] { "powertrainSteering", "model" },
            new[] { "transmission", "model" },
            new[] { "ammoRack", "ammoRackModel" },
            new[] { "fuelTank", "model" },
            new[] { "crewSeat", "postureUnityArmature" },
            new[] { "sight", "model" },
            new[] { "traverseMotor", "traverseMotorModel" },
            new[] { "layingDrive", "model" },
            new[] { "trackAssembly", "powertrainNode", "trackBelt" },
            new[] { "cannon", "trunnions", "model" },
            new[] { "vent", "exhaust", "antenna", "projectedDecal" },
            new[] { "turretRing", "model" },
            Array.Empty<string>(),
        })
        {
            Check(!ObjExportPolicy.IsPlayerStructure(stock), "base-game part rejected: " + string.Join(",", stock));
            Check(ObjExportPolicy.Classify(stock, false) == null, "base-game part returns null category: " + string.Join(",", stock));
            Check(ObjExportPolicy.Classify(stock, true) == null, "non-plateStructure root returns null category: " + string.Join(",", stock));
        }

        // Player-built plate structures are exportable and classified cleanly.
        Check(ObjExportPolicy.IsPlayerStructure(new[] { "plateStructure" }), "player plateStructure accepted");
        Check(ObjExportPolicy.Classify(new[] { "plateStructure" }, isVehicleRoot: true) == ObjExportCategory.Hull, "root plateStructure -> Hull");
        Check(ObjExportPolicy.Classify(new[] { "plateStructure", "turretRing" }, isVehicleRoot: false) == ObjExportCategory.Turrets, "turret plateStructure -> Turrets");
        Check(ObjExportPolicy.Classify(new[] { "plateStructure" }, isVehicleRoot: false) == ObjExportCategory.Addons, "addon plateStructure -> Addons");
        foreach (var category in Enum.GetValues<ObjExportCategory>())
            Check(ObjExportPolicy.DefaultIncluded(category), "player structure category included by default: " + category);

        var origin = new Vector3(14, -2, 9);
        var basis = ObjExportGeometry.FromBasis(origin, Vector3.UnitZ * 2, Vector3.UnitY * 3, -Vector3.UnitX * 4);
        Check(Near(Vector3.Transform(Vector3.Zero, basis), origin), "common frame has its own origin");
        Check(Near(Vector3.Transform(new(1, 1, 1), basis), origin + Vector3.UnitZ * 2 + Vector3.UnitY * 3 - Vector3.UnitX * 4), "basis preserves translation rotation and nonuniform scale");
        Vector3 point = new(2, 3, 4), other = new(-7, 8, -5);
        Check(Near(ObjExportGeometry.Reflect(ObjExportGeometry.Reflect(point)), point), "OBJ handedness conversion is reversible");
        Check(Math.Abs(Vector3.Distance(point, other) - Vector3.Distance(ObjExportGeometry.Reflect(point), ObjExportGeometry.Reflect(other))) < 1e-5f, "parts preserve distances without individual centering");
        var transform = Matrix4x4.CreateScale(2, 4, 0.5f) * Matrix4x4.CreateRotationY(0.7f) * Matrix4x4.CreateTranslation(30, 0, -10);
        var tangent = Vector3.Normalize(new Vector3(1, 1, 0));
        var normal = Vector3.Normalize(new Vector3(1, -1, 0));
        Check(Math.Abs(Vector3.Dot(ObjExportGeometry.TransformNormal(normal, transform), Vector3.TransformNormal(tangent, transform))) < 1e-5f, "inverse transpose keeps nonuniformly scaled normal perpendicular");
        Check(!ObjExportGeometry.ReverseWinding(transform), "ordinary transform keeps winding");
        Check(ObjExportGeometry.ReverseWinding(transform * Matrix4x4.CreateScale(-1, 1, 1)), "OBJ reflection reverses winding once");
        Check(!ObjExportGeometry.ReverseWinding(Matrix4x4.CreateScale(-1, 1, 1) * transform * Matrix4x4.CreateScale(-1, 1, 1)), "native mirrored part plus OBJ reflection cancel winding flips");
        bool rejected = false;
        try { ObjExportGeometry.NormalMatrix(Matrix4x4.CreateScale(0)); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "zero scale rejected before file creation");
        var padding = new[] { Vector3.Zero, Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitX * 2 };
        Check(!ObjExportGeometry.HasSurface(padding, new[] { 0, 1, 2 }), "separate UV seam vertices at the same point are invisible padding");
        Check(!ObjExportGeometry.HasSurface(padding, new[] { 0, 2, 4 }), "collinear triangle padding has no visible surface");
        Check(ObjExportGeometry.HasSurface(padding, new[] { 0, 2, 3 }), "visible triangles retained");

        Console.WriteLine("OBJ_EXPORT_TESTS_OK " + checks + " checks");
    }
}
