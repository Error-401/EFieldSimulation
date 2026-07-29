using System.Numerics;
using EFieldSimulation.Models;

namespace EFieldSimulation.Services;

public sealed class FieldSuperposition
{
    /// <summary>
    /// Creates a SliceGeometry that enables direct field sampling during Newton refinement.
    /// </summary>
    public static ZeroFieldFinder.SliceGeometry CreateSliceGeometry(
        SliceResult slice,
        IReadOnlyList<SceneEntry> fieldEntries)
    {
        // Capture the entry list for the closure
        var entries = fieldEntries.ToArray();

        return new ZeroFieldFinder.SliceGeometry
        {
            SliceAxis = slice.SliceAxis,
            SlicePosition = slice.SlicePosition,
            Axis0Min = slice.Axis0Min,
            Axis0Max = slice.Axis0Max,
            Axis1Min = slice.Axis1Min,
            Axis1Max = slice.Axis1Max,
            Resolution = slice.Resolution,
            Sampler = worldPos =>
            {
                Vector3 total = Vector3.Zero;
                foreach (var e in entries)
                    // MATRIX/COORDINATE PATH: SampleEntry inverse-transforms this world
                    // point into the entry's local frame, samples there, and rotates the
                    // resulting field vector back into world space. This is correct only
                    // when the stored field grid and vectors are genuinely entry-local.
                    total += SampleEntry(e, worldPos);
                return total;
            }
        };
    }

    public SliceResult ComputeSlice(
     int sliceAxis, float slicePosition,
     int resolution, IReadOnlyList<SceneEntry> fieldEntries)
    {
        if (fieldEntries.Count == 0)
            return EmptyResult(sliceAxis, slicePosition, resolution);

        // Parallel bounds computation
        var entryBounds = new (Vector3 min, Vector3 max)[fieldEntries.Count];
        Parallel.For(0, fieldEntries.Count, i =>
        {
            // MATRIX/COORDINATE PATH: GetEffectiveBounds transforms all eight corners of
            // the stored field AABB into world space. BUG RISK: CoulombSolver generates its
            // grid directly in world coordinates, so a non-identity transform retained on
            // a Coulomb-derived entry would transform these bounds a second time.
            entryBounds[i] = GetEffectiveBounds(fieldEntries[i].Field!, fieldEntries[i].Transform);
        });

        Vector3 unionMin = new(float.MaxValue), unionMax = new(float.MinValue);
        for (int i = 0; i < entryBounds.Length; i++)
        {
            unionMin = Vector3.Min(unionMin, entryBounds[i].min);
            unionMax = Vector3.Max(unionMax, entryBounds[i].max);
        }

        // BOUNDS BUG RISK: Validity is checked only on X. Degenerate, inverted, NaN, or
        // infinite Y/Z bounds are not rejected and can later create invalid Z spacing and
        // sample coordinates. This is not a matrix-order error, but it can mask one.
        if (unionMin.X >= unionMax.X)
            return EmptyResult(sliceAxis, slicePosition, resolution);

        // AXIS CALCULATION: Cyclically selects the two axes lying in the slice plane:
        // slice X -> (Y,Z), slice Y -> (Z,X), slice Z -> (X,Y). This mapping itself is
        // correct and does not accidentally exchange Y and Z.
        int ax0 = (sliceAxis + 1) % 3;
        int ax1 = (sliceAxis + 2) % 3;
        float u0Min = Comp(unionMin, ax0), u0Max = Comp(unionMax, ax0);
        float u1Min = Comp(unionMin, ax1), u1Max = Comp(unionMax, ax1);

        var result = new SliceResult
        {
            Resolution = resolution,
            SliceAxis = sliceAxis,
            SlicePosition = slicePosition,
            Axis0Min = u0Min,
            Axis0Max = u0Max,
            Axis1Min = u1Min,
            Axis1Max = u1Max,
            FieldValues = new Vector3[resolution, resolution],
            Magnitudes = new float[resolution, resolution]
        };

        // AXIS CALCULATION: Computes spacing along the two selected world-space axes.
        // If resolution is 1 this divides by zero; normally callers must require >= 2.
        float du0 = (u0Max - u0Min) / (resolution - 1);
        float du1 = (u1Max - u1Min) / (resolution - 1);

        // Parallel field sampling
        Parallel.For(0, resolution, i =>
        {
            for (int j = 0; j < resolution; j++)
            {
                // COORDINATE CALCULATION: Reassembles X/Y/Z from the slice axis plus the
                // two cyclic in-plane axes. BuildWorldPoint/Set handles axis 2 as Z, and
                // the mapping is correct; bad Z values here are more likely inherited from
                // incorrectly transformed union bounds than from an axis swap.
                Vector3 wp = BuildWorldPoint(sliceAxis, slicePosition,
                    ax0, u0Min + i * du0, ax1, u1Min + j * du1);
                Vector3 total = Vector3.Zero;
                foreach (var e in fieldEntries)
                    // MATRIX/COORDINATE PATH: Converts wp world->local and sampled E
                    // local->world inside SampleEntry. See SampleEntry comments below.
                    total += SampleEntry(e, wp);

                result.FieldValues[i, j] = total;
                result.Magnitudes[i, j] = total.Length();
            }
        });

        // Parallel max-magnitude reduction
        float maxMag = 0;
        object lockObj = new();
        Parallel.For(0, resolution, () => 0f, (i, _, localMax) =>
        {
            for (int j = 0; j < resolution; j++)
                if (result.Magnitudes[i, j] > localMax)
                    localMax = result.Magnitudes[i, j];
            return localMax;
        },
        localMax =>
        {
            lock (lockObj)
                if (localMax > maxMag) maxMag = localMax;
        });

        result.MaxMagnitude = maxMag;
        return result;
    }
    public static Vector3 SampleEntry(SceneEntry entry, Vector3 worldPos)
    {
        // MATRIX APPLICATION / PRIMARY BUG CANDIDATE: WorldToLocal constructs and inverts
        // TransformState.ToMatrix4x4(), then applies that inverse to the sample point.
        // Correct for an imported/local field that moves with the entry.
        // LIKELY COULOMB BUG: CoulombSolver creates GridPoints/GridBounds in world space.
        // If its derived SceneEntry keeps the source translation/rotation, this line applies
        // an unnecessary inverse transform. A rotation about X or Y directly corrupts Z
        // lookup positions and can make valid points appear outside the grid.
        Vector3 localPos = entry.Transform.WorldToLocal(worldPos);

        // COORDINATE CALCULATION: The structured accessor performs trilinear interpolation
        // using separate X/Y/Z spacing. Its flattening order matches GridSpec (Z fastest);
        // no intrinsic Z-index swap was found. The important question is whether localPos
        // is in the same coordinate frame as the stored grid.
        Vector3 localField = entry.FieldAccessor != null
            ? entry.FieldAccessor.Interpolate(localPos)
            : NearestLookup(entry.Field!, localPos);

        // MATRIX APPLICATION / PRIMARY BUG CANDIDATE: LocalVectorToWorld applies the same
        // X/Y/Z Euler rotation, without translation, to the sampled field direction.
        // Correct for local field vectors. For Coulomb vectors already computed in world
        // space, this rotates them a second time; X/Y rotations move components into or out
        // of Ez and are a direct explanation for a wrong field/voltage along the Z axis.
        return entry.Transform.LocalVectorToWorld(localField);
    }

    public static (Vector3 field, float chargeSign) SampleEntryWithChargeSign(SceneEntry entry, Vector3 worldPos)
    {
        // MATRIX APPLICATION: Same world->local inverse transform as SampleEntry above,
        // with the same double-transform risk for world-space Coulomb-derived grids.
        Vector3 localPos = entry.Transform.WorldToLocal(worldPos);
        Vector3 localField;

        if (entry.FieldAccessor != null)
        {
            // COORDINATE CALCULATION: Samples at the inverse-transformed position. This
            // is only correct if the accessor's grid bounds are entry-local.
            localField = entry.FieldAccessor.Interpolate(localPos);
        }
        else if (entry.Field != null)
        {
            // COORDINATE CALCULATION: Performs the same-frame nearest-neighbor search.
            // Passing a needlessly inverse-rotated position can select the wrong Z layer.
            localField = NearestLookup(entry.Field, localPos);
        }
        else
        {
            return (Vector3.Zero, 0f);
        }

        // MATRIX APPLICATION / BUG RISK: Rotates the sampled vector local->world, which
        // double-rotates world-space Coulomb vectors if their entry transform is nonzero.
        // SEPARATE LOGIC BUG: chargeSign is always returned as 0f, so despite this method's
        // name it never reports positive or negative charge.
        return (entry.Transform.LocalVectorToWorld(localField), 0f);
    }
    private static Vector3 NearestLookup(ElectricFieldData field, Vector3 pos)
    {
        float best = float.MaxValue; int idx = 0;
        for (int k = 0; k < field.PointCount; k++)
        {
            // VECTOR CALCULATION: Euclidean nearest-neighbor distance treats X/Y/Z equally.
            // There is no axis swap here, but pos and every grid point must share a frame.
            float d = Vector3.DistanceSquared(pos, field.GetGridPoint(k));
            if (d < best) { best = d; idx = k; }
        }
        return field.GetFieldVector(idx);
    }

    private static (Vector3, Vector3) GetEffectiveBounds(
        ElectricFieldData field, TransformState transform)
    {
        var (min, max) = field.GetBounds();
        // MATRIX CALCULATION: Builds local->world as RotX * RotY * RotZ * Translation
        // using System.Numerics' row-vector convention. This order agrees with
        // TransformState.WorldToLocal and LocalVectorToWorld.
        // BUG RISK: it is inappropriate when field.GetBounds() is already world-space,
        // as is the case for grids returned by CoulombSolver; a retained transform then
        // changes the bounds twice, often producing an incorrect world Z extent.
        var mat = transform.ToMatrix4x4();
        Vector3[] corners =
        {
            new(min.X,min.Y,min.Z), new(max.X,min.Y,min.Z),
            new(min.X,max.Y,min.Z), new(max.X,max.Y,min.Z),
            new(min.X,min.Y,max.Z), new(max.X,min.Y,max.Z),
            new(min.X,max.Y,max.Z), new(max.X,max.Y,max.Z),
        };
        Vector3 tMin = new(float.MaxValue), tMax = new(float.MinValue);
        foreach (var c in corners)
        // MATRIX APPLICATION: Transforming all eight corners is the correct way to obtain
        // an axis-aligned world AABB after rotation. This avoids the common min/max-only
        // bug when rotations exchange or reverse axes, including Z.
        { var tc = Vector3.Transform(c, mat); tMin = Vector3.Min(tMin, tc); tMax = Vector3.Max(tMax, tc); }
        return (tMin, tMax);
    }

    private static SliceResult EmptyResult(int ax, float pos, int res) => new()
    {
        Resolution = res,
        SliceAxis = ax,
        SlicePosition = pos,
        FieldValues = new Vector3[res, res],
        Magnitudes = new float[res, res]
    };

    // AXIS CALCULATION: Maps component 0/1/2 to X/Y/Z. Any unexpected axis value also
    // falls through to Z; current internal callers generate only 0, 1, or 2.
    private static float Comp(Vector3 v, int a) => a switch { 0 => v.X, 1 => v.Y, _ => v.Z };

    private static Vector3 BuildWorldPoint(int sa, float sp, int a0, float u0, int a1, float u1)
    {
        float x = 0, y = 0, z = 0;
        // AXIS CALCULATION: Assigns the fixed slice coordinate and both varying plane
        // coordinates by numeric axis. With valid distinct axes, each of X/Y/Z is set once.
        Set(ref x, ref y, ref z, sa, sp);
        Set(ref x, ref y, ref z, a0, u0);
        Set(ref x, ref y, ref z, a1, u1);
        return new(x, y, z);
    }

    // AXIS CALCULATION: Explicitly maps 0->X, 1->Y, 2->Z. No Y/Z reversal is present.
    // Invalid axes are silently ignored, which could hide a caller bug but is not reached
    // by ComputeSlice's modulo-based axis construction.
    private static void Set(ref float x, ref float y, ref float z, int a, float v)
    { switch (a) { case 0: x = v; break; case 1: y = v; break; case 2: z = v; break; } }
}

public sealed class SliceResult
{
    public int Resolution { get; set; }
    public int SliceAxis { get; set; }
    public float SlicePosition { get; set; }
    public float Axis0Min { get; set; }
    public float Axis0Max { get; set; }
    public float Axis1Min { get; set; }
    public float Axis1Max { get; set; }
    public Vector3[,] FieldValues { get; set; } = null!;
    public float[,] Magnitudes { get; set; } = null!;
    public float MaxMagnitude { get; set; }
}