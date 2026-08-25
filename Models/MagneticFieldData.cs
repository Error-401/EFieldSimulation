using System.Numerics;

namespace EFieldSimulation.Models;

/// <summary>
/// Magnetic counterpart to <see cref="ElectricFieldData"/>.
/// FieldVectors stores (Bx, By, Bz) in tesla.
/// </summary>
public sealed class MagneticFieldData
{
    public float[,] GridPoints { get; set; } = null!;
    public float[,] FieldVectors { get; set; } = null!;
    public float[] GridBounds { get; set; } = null!;
    public int[]? GridShape { get; set; }
    public float[,]? MeshVertices { get; set; }
    public int[,]? MeshFaces { get; set; }
    public double? SourceDensity { get; set; }
    public string? CreationTime { get; set; }
    public string? Description { get; set; }

    public int PointCount => GridPoints.GetLength(0);

    public Vector3 GetGridPoint(int i) =>
        new(GridPoints[i, 0], GridPoints[i, 1], GridPoints[i, 2]);

    public Vector3 GetFieldVector(int i) =>
        new(FieldVectors[i, 0], FieldVectors[i, 1], FieldVectors[i, 2]);

    public (Vector3 min, Vector3 max) GetBounds() => (
        new Vector3(GridBounds[0], GridBounds[2], GridBounds[4]),
        new Vector3(GridBounds[1], GridBounds[3], GridBounds[5]));

    /// <summary>
    /// Creates the existing display/interpolation carrier. This keeps magnetic
    /// data distinct while allowing the shared field renderer to visualize it.
    /// </summary>
    public ElectricFieldData AsDisplayField() => new()
    {
        GridPoints = GridPoints,
        FieldVectors = FieldVectors,
        GridBounds = GridBounds,
        GridShape = GridShape,
        MeshVertices = MeshVertices,
        MeshFaces = MeshFaces,
        CreationTime = CreationTime,
        Description = Description
    };
}
