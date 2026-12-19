using System;
using System.Numerics;

namespace Navmesh;

internal readonly struct AvoidanceCircle
{
    public readonly Vector3 Center;
    private readonly double _minDistanceSq;
    public bool Active => _minDistanceSq > 0;
    public float Radius => (float)Math.Sqrt(_minDistanceSq);

    public AvoidanceCircle(Vector3 start, Vector3? center, float radius)
    {
        if (center is not { } c || radius <= 0)
            return;
        Center = c;
        // Starting inside permits escape, but no later segment can come closer than the start.
        var x = (double)start.X - c.X;
        var z = (double)start.Z - c.Z;
        _minDistanceSq = Math.Min((double)radius * radius, x * x + z * z);
    }

    public bool Crosses(Vector3 from, Vector3 to)
    {
        if (!Active)
            return false;
        var x = (double)from.X - Center.X;
        var z = (double)from.Z - Center.Z;
        var dx = (double)to.X - from.X;
        var dz = (double)to.Z - from.Z;
        var lengthSq = dx * dx + dz * dz;
        var t = lengthSq == 0 ? 0 : Math.Clamp(-(x * dx + z * dz) / lengthSq, 0, 1);
        x += t * dx;
        z += t * dz;
        return x * x + z * z < _minDistanceSq;
    }
}
