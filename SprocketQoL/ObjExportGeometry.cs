using System.Numerics;

namespace SprocketQoL;

/// Geometry shared by the native exporter and offline tests. Matrices use System.Numerics row vectors.
public static class ObjExportGeometry
{
    public static Matrix4x4 FromBasis(Vector3 origin, Vector3 x, Vector3 y, Vector3 z) =>
        new(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, origin.X, origin.Y, origin.Z, 1);

    public static Vector3 Reflect(Vector3 point) => new(-point.X, point.Y, point.Z);

    public static Vector3 TransformNormal(Vector3 normal, Matrix4x4 localToOutput)
    {
        return ApplyNormalMatrix(normal, NormalMatrix(localToOutput));
    }

    public static Matrix4x4 NormalMatrix(Matrix4x4 localToOutput)
    {
        if (!Matrix4x4.Invert(localToOutput, out var inverse))
            throw new InvalidOperationException("A part has a zero scale and cannot be exported.");
        return Matrix4x4.Transpose(inverse);
    }

    public static Vector3 ApplyNormalMatrix(Vector3 normal, Matrix4x4 normalMatrix)
    {
        var transformed = Vector3.TransformNormal(normal, normalMatrix);
        float length = transformed.Length();
        return length > 1e-12f ? transformed / length : Vector3.Zero;
    }

    public static bool ReverseWinding(Matrix4x4 localToOutput) => localToOutput.GetDeterminant() < 0;

    public static bool HasSurface(IReadOnlyList<Vector3> points, IReadOnlyList<int> face)
    {
        for (int i = 1; i + 1 < face.Count; i++)
            if (Vector3.Cross(points[face[i]] - points[face[0]], points[face[i + 1]] - points[face[0]]).LengthSquared() > 0)
                return true;
        return false;
    }
}
