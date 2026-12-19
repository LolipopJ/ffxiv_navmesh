using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Navmesh.NavVolume;

public class VoxelPathfind
{
    public struct Node
    {
        public float GScore;
        public float HScore;
        public ulong Voxel; // voxel map index corresponding to this node
        public int ParentIndex; // index in the node list of the node we entered from
        public int OpenHeapIndex; // -1 if in closed list, otherwise index in open list
        public Vector3 Position;
        public ulong TurnVoxel; // voxel containing the open-side turn point, or InvalidVoxel if direct
        public Vector3 TurnPosition;
    }

    private const float HeuristicWeight = 1.25f;
    private const float MaxShortcutDistance = 64;

    private readonly VoxelMap _volume;
    private List<Node> _nodes = new(); // grow only (TODO: consider chunked vector)
    private Dictionary<ulong, int> _nodeLookup = new(); // voxel -> node index
    private List<int> _openList = new(); // heap containing node indices
    private int _bestNodeIndex;
    private ulong _goalVoxel;
    private Vector3 _goalPos;
    private bool _useRaycast;
    private float _nextGoalProbe;
    private bool _allowReopen = false; // this is extremely expensive and doesn't seem to actually improve the result
    private AvoidanceCircle _avoid;
    private readonly Random _rng = new();

    public VoxelMap Volume => _volume;
    public Span<Node> NodeSpan => CollectionsMarshal.AsSpan(_nodes);
    internal int ExpandedNodes { get; private set; }
    internal int Raycasts { get; private set; }
    internal bool HitSearchLimit { get; private set; }

    public VoxelPathfind(VoxelMap volume)
    {
        _volume = volume;
    }

    public List<(ulong voxel, Vector3 p)> FindPath(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool useRaycast, bool returnIntermediatePoints, CancellationToken cancel, Vector3? avoidCenter = null, float avoidRadius = 0, bool allowPerturbation = false)
    {
        cancel.ThrowIfCancellationRequested();
        ExpandedNodes = Raycasts = 0;
        HitSearchLimit = false;
        if (fromVoxel == VoxelMap.InvalidVoxel || toVoxel == VoxelMap.InvalidVoxel || !_volume.IsEmpty(fromVoxel) || !_volume.IsEmpty(toVoxel))
            return [];
        _avoid = new(fromPos, avoidCenter, avoidRadius);
        if (VoxelAt(fromPos) != fromVoxel)
        {
            var projected = VoxelSearch.FindClosestVoxelPoint(_volume, fromVoxel, fromPos);
            if (_avoid.Crosses(fromPos, projected))
                return [];
            fromPos = projected;
        }
        if (VoxelAt(toPos) != toVoxel)
        {
            var projected = VoxelSearch.FindClosestVoxelPoint(_volume, toVoxel, toPos);
            if (_avoid.Crosses(projected, toPos))
                return [];
            toPos = projected;
        }
        else if (_avoid.Crosses(toPos, toPos))
        {
            return [];
        }

        _useRaycast = useRaycast;
        var around = _avoid.Crosses(fromPos, toPos)
            ? TryFindPathAroundAvoid(fromVoxel, toVoxel, fromPos, toPos, returnIntermediatePoints, cancel)
            : null;
        var path = around ?? FindLeg(fromVoxel, toVoxel, fromPos, toPos, returnIntermediatePoints, cancel);
        cancel.ThrowIfCancellationRequested();
        var variety = allowPerturbation && !returnIntermediatePoints ? Service.Config.VarietyFactor : 0;
        if (variety > 0 && path.Count > 1)
            VaryFlight(path, variety);
        return path;
    }

    // Bend one long segment without moving endpoints, mandatory turns or avoidance tangents.
    private void VaryFlight(List<(ulong voxel, Vector3 p)> path, float factor)
    {
        int longest = 0;
        float lengthSq = 0;
        for (int i = 1; i < path.Count; ++i)
        {
            var d = Vector3.DistanceSquared(path[i - 1].p, path[i].p);
            if (d > lengthSq)
            {
                longest = i;
                lengthSq = d;
            }
        }
        if (lengthSq < 1)
            return;

        var a = path[longest - 1].p;
        var b = path[longest].p;
        var side = new Vector3(a.Z - b.Z, 0, b.X - a.X);
        side = side == Vector3.Zero ? Vector3.UnitX : Vector3.Normalize(side);
        var mid = Vector3.Lerp(a, b, 0.4f + 0.2f * _rng.NextSingle());
        var distance = MathF.Min(12, MathF.Sqrt(lengthSq) * 0.06f) * factor;
        var lateral = distance * (2 * _rng.NextSingle() - 1);
        var lift = distance * (0.25f + 0.75f * _rng.NextSingle());
        for (int i = 0; i < 5; ++i)
        {
            var p = mid + lateral * side + lift * Vector3.UnitY;
            if (CanFlyStraight(a, p) && CanFlyStraight(p, b))
            {
                path.Insert(longest, (VoxelAt(p), p));
                return;
            }
            lateral *= -0.5f;
            lift *= 0.5f;
        }
    }

    private List<(ulong voxel, Vector3 p)> FindLeg(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool returnIntermediatePoints, CancellationToken cancel)
    {
        // Starting higher avoids expanding the dense layer of voxels along an uphill slope.
        var shortcuts = _useRaycast && !returnIntermediatePoints;
        var reverse = shortcuts && fromPos.Y < toPos.Y && !_avoid.Active;
        if (reverse)
            Start(toVoxel, fromVoxel, toPos, fromPos);
        else
            Start(fromVoxel, toVoxel, fromPos, toPos);
        // Climbing cannot clear a horizontal exclusion circle.
        if (shortcuts && fromVoxel != toVoxel && !_avoid.Crosses(fromPos, toPos))
        {
            if (HasLineOfSight(fromVoxel, toVoxel, fromPos, toPos))
                return [(fromVoxel, fromPos), (toVoxel, toPos)];
            if (TryCruise(fromVoxel, toVoxel, fromPos, toPos, cancel) is { } cruise)
                return cruise;
        }

        Execute(cancel);
        var path = BuildPathToVisitedNode(_bestNodeIndex, returnIntermediatePoints);
        if (reverse)
            path.Reverse();
        if (shortcuts && path.Count > 1 && !Straighten(path, cancel))
            return [];
        return _avoid.Active && PathViolatesAvoid(path) ? [] : path;
    }

    // Remove local search bends and verify retained segments in the actual direction of flight.
    private bool Straighten(List<(ulong voxel, Vector3 p)> path, CancellationToken cancel)
    {
        int last = 0;
        for (int i = 1; i < path.Count; ++i)
        {
            cancel.ThrowIfCancellationRequested();
            if (i + 1 < path.Count && CanFlyStraight(path[last].p, path[i + 1].p))
                continue;
            if (!CanFlyStraight(path[last].p, path[i].p))
                return false;
            path[++last] = path[i];
        }
        path.RemoveRange(last + 1, path.Count - last - 1);
        return true;
    }

    private bool HasLineOfSight(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, List<(ulong voxel, Vector3 p)>? crossings = null)
    {
        ++Raycasts;
        return VoxelSearch.LineOfSight(_volume, fromVoxel, toVoxel, fromPos, toPos, crossings);
    }

    private bool CanFlyStraight(Vector3 from, Vector3 to)
    {
        var a = VoxelAt(from);
        var b = VoxelAt(to);
        return a != VoxelMap.InvalidVoxel && b != VoxelMap.InvalidVoxel && !_avoid.Crosses(from, to)
            && HasLineOfSight(a, b, from, to);
    }

    private List<(ulong voxel, Vector3 p)>? TryCruise(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, CancellationToken cancel)
    {
        ReadOnlySpan<float> rises = [0, 8, 16, 32, 64, 128];
        foreach (var rise in rises)
        {
            cancel.ThrowIfCancellationRequested();
            var height = MathF.Max(fromPos.Y, toPos.Y) + rise;
            var entry = fromPos with { Y = height };
            var exit = toPos with { Y = height };
            if (!CanFlyStraight(fromPos, entry) || !CanFlyStraight(exit, toPos))
                break; // Higher flights would cross the same vertical obstruction.
            if (!CanFlyStraight(entry, exit))
                continue;

            // Replace vertical legs with the longest clear diagonals along the cruise segment.
            for (int i = 7; i > 0; --i)
            {
                var p = Vector3.Lerp(entry, exit, i / 8f);
                if (CanFlyStraight(fromPos, p) && CanFlyStraight(p, exit))
                {
                    entry = p;
                    break;
                }
            }
            for (int i = 0; i < 8; ++i)
            {
                var p = Vector3.Lerp(entry, exit, i / 8f);
                if (CanFlyStraight(entry, p) && CanFlyStraight(p, toPos))
                {
                    exit = p;
                    break;
                }
            }

            // Prefer searching around a nearby obstacle to a disproportionately high climb.
            var length = Vector3.Distance(fromPos, entry) + Vector3.Distance(entry, exit) + Vector3.Distance(exit, toPos);
            if (length > Vector3.Distance(fromPos, toPos) * 1.15f)
                continue;

            List<(ulong voxel, Vector3 p)> path = [(fromVoxel, fromPos)];
            if (entry != fromPos)
                path.Add((VoxelAt(entry), entry));
            if (exit != entry && exit != toPos)
                path.Add((VoxelAt(exit), exit));
            path.Add((toVoxel, toPos));
            return path;
        }
        return null;
    }

    private List<(ulong voxel, Vector3 p)>? TryFindPathAroundAvoid(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool returnIntermediatePoints, CancellationToken cancel)
    {
        if (BuildAroundAvoidWaypoints(fromPos, toPos) is not { Count: > 1 } corners)
            return null;

        var merged = new List<(ulong voxel, Vector3 p)> { (fromVoxel, fromPos) };
        var curPos = fromPos;
        var curVoxel = fromVoxel;
        for (var i = 1; i < corners.Count; ++i)
        {
            cancel.ThrowIfCancellationRequested();
            var nextPos = corners[i];
            var nextVoxel = i == corners.Count - 1 ? toVoxel : VoxelAt(nextPos);
            if (nextVoxel == VoxelMap.InvalidVoxel)
                return null;

            var leg = FindLeg(curVoxel, nextVoxel, curPos, nextPos, returnIntermediatePoints, cancel);
            if (leg.Count == 0)
                return null;
            for (int j = 1; j < leg.Count; ++j)
                merged.Add(leg[j]);
            curPos = nextPos;
            curVoxel = nextVoxel;
        }

        return PathViolatesAvoid(merged) ? null : merged;
    }

    private bool PathViolatesAvoid(List<(ulong voxel, Vector3 p)> path)
    {
        for (var i = 1; i < path.Count; ++i)
        {
            if (_avoid.Crosses(path[i - 1].p, path[i].p))
                return true;
        }
        return false;
    }

    private List<Vector3>? BuildAroundAvoidWaypoints(Vector3 from, Vector3 to)
    {
        var r = _avoid.Radius * 1.02f;
        if (r < 0.1f)
            return null;

        var c = _avoid.Center;

        if (!TryCircleTangentsXZ(from, c, r, out var s1, out var s2))
            return null;
        if (!TryCircleTangentsXZ(to, c, r, out var e1, out var e2))
            return null;

        // match Y along the corridor
        s1.Y = from.Y;
        s2.Y = from.Y;
        e1.Y = to.Y;
        e2.Y = to.Y;

        List<Vector3>? best = null;
        var bestLen = float.MaxValue;
        foreach (var (ts, te) in new[] { (s1, e1), (s1, e2), (s2, e1), (s2, e2) })
        {
            var path = new List<Vector3> { from, ts };
            SampleCircleArc(ts, te, c, r, from.Y, to.Y, path);
            path.Add(te);
            path.Add(to);

            // only keep corridors whose straight legs stay outside the disc
            var ok = true;
            for (var i = 1; i < path.Count; ++i)
            {
                if (_avoid.Crosses(path[i - 1], path[i]))
                {
                    ok = false;
                    break;
                }
            }
            if (!ok)
                continue;

            var len = 0f;
            for (var i = 1; i < path.Count; ++i)
                len += (path[i] - path[i - 1]).Length();
            if (len < bestLen)
            {
                bestLen = len;
                best = path;
            }
        }
        return best;
    }



    private static bool TryCircleTangentsXZ(Vector3 p, Vector3 c, float r, out Vector3 t1, out Vector3 t2)
    {
        t1 = t2 = default;
        var dx = p.X - c.X;
        var dz = p.Z - c.Z;
        var dSq = dx * dx + dz * dz;
        if (dSq <= r * r + 1e-3f)
            return false;

        var inv = r * r / dSq;
        var h = r * MathF.Sqrt(dSq - r * r) / dSq;
        var mx = c.X + inv * dx;
        var mz = c.Z + inv * dz;
        t1 = new Vector3(mx - h * dz, p.Y, mz + h * dx);
        t2 = new Vector3(mx + h * dz, p.Y, mz - h * dx);
        return true;
    }

    private static void SampleCircleArc(Vector3 from, Vector3 to, Vector3 c, float r, float y0, float y1, List<Vector3> path)
    {
        var a0 = MathF.Atan2(from.Z - c.Z, from.X - c.X);
        var a1 = MathF.Atan2(to.Z - c.Z, to.X - c.X);
        var dccw = a1 - a0;
        while (dccw < 0)
            dccw += MathF.PI * 2;
        var dcw = dccw - MathF.PI * 2;
        var delta = MathF.Abs(dcw) < dccw ? dcw : dccw;
        // keep chords outside the avoid radius: r*cos(δ/2) >= r/1.02 -> δ ~< 22°, use 15°
        var steps = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(delta) / (MathF.PI / 12)));
        for (var i = 1; i < steps; ++i)
        {
            var t = (float)i / steps;
            var a = a0 + delta * t;
            path.Add(new Vector3(c.X + r * MathF.Cos(a), y0 + (y1 - y0) * t, c.Z + r * MathF.Sin(a)));
        }
    }

    private ulong VoxelAt(Vector3 p)
    {
        var leaf = _volume.FindLeafVoxel(p);
        return leaf.empty ? leaf.voxel : VoxelMap.InvalidVoxel;
    }

    public void Start(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos)
    {
        _nodes.Clear();
        _nodeLookup.Clear();
        _openList.Clear();
        _bestNodeIndex = 0;
        _nextGoalProbe = float.MaxValue;
        if (fromVoxel == VoxelMap.InvalidVoxel || toVoxel == VoxelMap.InvalidVoxel)
        {
            Service.Log.Error($"Bad input cells: {fromVoxel:X} -> {toVoxel:X}");
            return;
        }

        _goalVoxel = toVoxel;
        _goalPos = toPos;

        _nodes.Add(new() { HScore = HeuristicDistance(fromVoxel, fromPos), Voxel = fromVoxel, ParentIndex = 0, OpenHeapIndex = -1, Position = fromPos, TurnVoxel = VoxelMap.InvalidVoxel }); // start's parent is self
        _nodeLookup[fromVoxel] = 0;
        AddToOpen(0);
        //Service.Log.Debug($"volume pathfind: {fromPos} ({fromVoxel:X}) to {toPos} ({toVoxel:X})");
    }

    public void Execute(CancellationToken cancel, int maxSteps = 1000000)
    {
        for (int i = 0; i < maxSteps; ++i)
        {
            if (!ExecuteStep())
                return;
            if ((i & 0x3ff) == 0)
                cancel.ThrowIfCancellationRequested();
        }
        HitSearchLimit = _openList.Count > 0 && _nodes[_bestNodeIndex].Voxel != _goalVoxel;
    }

    // Returns true while further expansion is needed.
    public bool ExecuteStep()
    {
        var nodeSpan = NodeSpan;
        if (_openList.Count == 0 || nodeSpan[_bestNodeIndex].HScore <= 0)
            return false;

        var curNodeIndex = PopMinOpen();
        ++ExpandedNodes;
        ref var curNode = ref nodeSpan[curNodeIndex];
        //Service.Log.Debug($"volume pathfind: considering {curNode.Voxel:X} (#{curNodeIndex}), g={curNode.GScore:f3}, h={curNode.HScore:f3}");

        var curVoxel = curNode.Voxel;
        // Long rays to the goal are worthwhile only after making new progress.
        if (_useRaycast && curNodeIndex != 0 && curNode.HScore < _nextGoalProbe)
        {
            _nextGoalProbe = curNode.HScore - 16 * HeuristicWeight;
            VisitNeighbour(curNodeIndex, _goalVoxel, requireDirect: true);
            if (_nodes[_bestNodeIndex].Voxel == _goalVoxel)
                return false;
        }
        Span<(int x, int y, int z)> cells = stackalloc (int, int, int)[_volume.Levels.Length];
        var remaining = curVoxel;
        int depth = 0;
        while (depth < cells.Length)
        {
            var index = VoxelMap.DecodeIndex(ref remaining);
            if (index == VoxelMap.IndexLevelMask)
                break;
            cells[depth] = _volume.Levels[depth].IndexToVoxel(index);
            ++depth;
        }
        cells = cells[..depth];
        VisitNeighbours(curNodeIndex, curVoxel, cells, 0, -1, 0);
        VisitNeighbours(curNodeIndex, curVoxel, cells, 0, +1, 0);
        VisitNeighbours(curNodeIndex, curVoxel, cells, -1, 0, 0);
        VisitNeighbours(curNodeIndex, curVoxel, cells, +1, 0, 0);
        VisitNeighbours(curNodeIndex, curVoxel, cells, 0, 0, -1);
        VisitNeighbours(curNodeIndex, curVoxel, cells, 0, 0, +1);
        return true;
    }

    private List<(ulong voxel, Vector3 p)> BuildPathToVisitedNode(int nodeIndex, bool returnIntermediatePoints)
    {
        var res = new List<(ulong voxel, Vector3 p)>();
        if (nodeIndex < _nodes.Count && _nodes[nodeIndex].Voxel == _goalVoxel)
        {
            var nodeSpan = NodeSpan;
            ref var lastNode = ref nodeSpan[nodeIndex];
            res.Add((lastNode.Voxel, lastNode.Position));
            //Service.Log.Debug($"volume pathfind: backpath from {lastNode.Voxel:X} (#{nodeIndex})");
            while (nodeSpan[nodeIndex].ParentIndex != nodeIndex)
            {
                ref var prevNode = ref nodeSpan[nodeIndex];
                var nextIndex = prevNode.ParentIndex;
                ref var nextNode = ref nodeSpan[nextIndex];
                // Avoidance legs share an exact endpoint, even when returning voxel crossings.
                var atStart = nextNode.ParentIndex == nextIndex;
                //Service.Log.Debug($"volume pathfind: backpath next {nextNode.Voxel:X} (#{nextIndex})");
                var voxel = prevNode.Voxel;
                var position = prevNode.Position;
                if (prevNode.TurnVoxel != VoxelMap.InvalidVoxel)
                {
                    if (!AddBackSegment(res, voxel, position, prevNode.TurnVoxel, prevNode.TurnPosition, returnIntermediatePoints, keepEnd: true))
                        return [];
                    voxel = prevNode.TurnVoxel;
                    position = prevNode.TurnPosition;
                }
                if (!AddBackSegment(res, voxel, position, nextNode.Voxel, nextNode.Position, returnIntermediatePoints, keepEnd: atStart))
                    return [];
                nodeIndex = nextIndex;
            }
            res.Reverse();
            // The remaining segment is entirely inside the same empty leaf.
            if (res[^1].p != _goalPos)
                res.Add((_goalVoxel, _goalPos));
        }
        return res;
    }

    private bool AddBackSegment(List<(ulong voxel, Vector3 p)> res, ulong fromVoxel, Vector3 fromPos, ulong toVoxel, Vector3 toPos, bool returnIntermediatePoints, bool keepEnd)
    {
        if (returnIntermediatePoints && !HasLineOfSight(fromVoxel, toVoxel, fromPos, toPos, res))
            return false;
        if ((!returnIntermediatePoints || keepEnd || fromVoxel == toVoxel) && res[^1].p != toPos)
            res.Add((toVoxel, toPos));
        return true;
    }

    private void VisitNeighbours(int parentIndex, ulong voxel, ReadOnlySpan<(int x, int y, int z)> cells, int dx, int dy, int dz)
    {
        // Cross the face at the finest level that still contains the neighbour.
        for (int level = cells.Length - 1; level >= 0; --level)
        {
            var ld = _volume.Levels[level];
            var (x, y, z) = cells[level];
            var next = (x + dx, y + dy, z + dz);
            if (ld.InBounds(next))
            {
                voxel = VoxelMap.EncodeSubIndex(voxel, ld.VoxelToIndex(next), level);
                VisitFace(parentIndex, voxel, level + 1, cells, dx, dy, dz);
                return;
            }
            voxel = VoxelMap.EncodeSubIndex(voxel, VoxelMap.IndexLevelMask, level);
        }
    }

    private void VisitFace(int parentIndex, ulong voxel, int level, ReadOnlySpan<(int x, int y, int z)> cells, int dx, int dy, int dz)
    {
        if (_volume.IsEmpty(voxel))
        {
            VisitNeighbour(parentIndex, voxel);
            return;
        }
        if (level == _volume.Levels.Length)
            return;

        // Match the source coordinates until the destination subdivides more finely.
        var ld = _volume.Levels[level];
        if (level < cells.Length)
        {
            var (x, y, z) = cells[level];
            int nx = dx == 0 ? x : dx > 0 ? 0 : ld.NumCellsX - 1;
            int ny = dy == 0 ? y : dy > 0 ? 0 : ld.NumCellsY - 1;
            int nz = dz == 0 ? z : dz > 0 ? 0 : ld.NumCellsZ - 1;
            var next = VoxelMap.EncodeSubIndex(voxel, ld.VoxelToIndex(nx, ny, nz), level);
            VisitFace(parentIndex, next, level + 1, cells, dx, dy, dz);
            return;
        }

        for (int z = dz < 0 ? ld.NumCellsZ - 1 : 0; z < (dz > 0 ? 1 : ld.NumCellsZ); ++z)
            for (int x = dx < 0 ? ld.NumCellsX - 1 : 0; x < (dx > 0 ? 1 : ld.NumCellsX); ++x)
                for (int y = dy < 0 ? ld.NumCellsY - 1 : 0; y < (dy > 0 ? 1 : ld.NumCellsY); ++y)
                {
                    var next = VoxelMap.EncodeSubIndex(voxel, ld.VoxelToIndex(x, y, z), level);
                    VisitFace(parentIndex, next, level + 1, cells, dx, dy, dz);
                }
    }

    private void VisitNeighbour(int parentIndex, ulong nodeVoxel, bool requireDirect = false)
    {
        var nodeIndex = _nodeLookup.GetValueOrDefault(nodeVoxel, -1);
        if (nodeIndex >= 0 && !_allowReopen && _nodes[nodeIndex].OpenHeapIndex < 0)
        {
            // in closed list already - TODO: is it possible to visit again with lower cost?..
            return;
        }

        var nodeSpan = NodeSpan;
        ref var parentNode = ref nodeSpan[parentIndex];
        var directGoal = nodeVoxel == _goalVoxel
            && !_avoid.Crosses(parentNode.Position, _goalPos)
            && HasLineOfSight(parentNode.Voxel, nodeVoxel, parentNode.Position, _goalPos);
        if (requireDirect && !directGoal)
            return;
        var enterPos = directGoal ? _goalPos : VoxelSearch.FindClosestVoxelPoint(_volume, nodeVoxel, parentNode.Position);
        if (nodeVoxel == _goalVoxel && enterPos != _goalPos && _avoid.Crosses(enterPos, _goalPos))
            return;

        if (!TryResolveTransition(nodeSpan, parentIndex, nodeVoxel, enterPos, directGoal, out var incomingParent, out var turnVoxel, out var turnPos, out var nodeG))
            return;

        if (nodeIndex < 0)
        {
            // first time we're visiting this node, calculate heuristic
            nodeIndex = _nodes.Count;
            _nodes.Add(new() { GScore = float.MaxValue, HScore = float.MaxValue, Voxel = nodeVoxel, ParentIndex = incomingParent, OpenHeapIndex = -1, TurnVoxel = VoxelMap.InvalidVoxel });
            _nodeLookup[nodeVoxel] = nodeIndex;
            nodeSpan = NodeSpan;
        }

        ref var curNode = ref nodeSpan[nodeIndex];
        if (nodeG + 0.00001f < curNode.GScore)
        {
            // new path is better
            curNode.GScore = nodeG;
            curNode.HScore = HeuristicDistance(nodeVoxel, enterPos);
            curNode.ParentIndex = incomingParent;
            curNode.Position = enterPos;
            curNode.TurnVoxel = turnVoxel;
            curNode.TurnPosition = turnPos;
            AddToOpen(nodeIndex);
            //Service.Log.Debug($"volume pathfind: adding {nodeVoxel:X} (#{nodeIndex}), parent={incomingParent}, g={nodeG:f3}, h={_nodes[nodeIndex].HScore:f3}");

            if (curNode.HScore < _nodes[_bestNodeIndex].HScore)
                _bestNodeIndex = nodeIndex;
        }
    }


    private bool TryResolveTransition(Span<Node> nodeSpan, int parentIndex, ulong destVoxel, Vector3 destPos, bool directFromParent, out int incomingParent, out ulong turnVoxel, out Vector3 turnPos, out float gScore)
    {
        incomingParent = parentIndex;
        turnVoxel = VoxelMap.InvalidVoxel;
        turnPos = default;
        gScore = 0;

        ref var parent = ref nodeSpan[parentIndex];
        var grandParentIndex = parent.ParentIndex;
        var hasGrandParent = _useRaycast && grandParentIndex != parentIndex;

        if (hasGrandParent)
        {
            ref var grandParent = ref nodeSpan[grandParentIndex];
            if (Vector3.DistanceSquared(grandParent.Position, destPos) <= MaxShortcutDistance * MaxShortcutDistance
                && !_avoid.Crosses(grandParent.Position, destPos)
                && HasLineOfSight(grandParent.Voxel, destVoxel, grandParent.Position, destPos))
            {
                incomingParent = grandParentIndex;
                gScore = grandParent.GScore + SegmentCost(grandParent.Position, destPos);
                return true;
            }
        }

        if (!_avoid.Crosses(parent.Position, destPos)
            && (directFromParent || HasLineOfSight(parent.Voxel, destVoxel, parent.Position, destPos)))
        {
            gScore = parent.GScore + SegmentCost(parent.Position, destPos);
            return true;
        }

        // Entering a finer neighbour at an angle can clip a solid sibling; turn inside the open parent voxel first, then cross straight through the opening.
        var pivot = VoxelSearch.FindClosestVoxelPoint(_volume, parent.Voxel, destPos);
        if (pivot == parent.Position
            || _avoid.Crosses(pivot, destPos)
            || !HasLineOfSight(parent.Voxel, destVoxel, pivot, destPos))
            return false;

        var entryCost = SegmentCost(pivot, destPos);
        if (hasGrandParent)
        {
            ref var grandParent = ref nodeSpan[grandParentIndex];
            if (Vector3.DistanceSquared(grandParent.Position, pivot) <= MaxShortcutDistance * MaxShortcutDistance
                && !_avoid.Crosses(grandParent.Position, pivot)
                && HasLineOfSight(grandParent.Voxel, parent.Voxel, grandParent.Position, pivot))
            {
                incomingParent = grandParentIndex;
                turnVoxel = parent.Voxel;
                turnPos = pivot;
                gScore = grandParent.GScore + SegmentCost(grandParent.Position, pivot) + entryCost;
                return true;
            }
        }

        if (_avoid.Crosses(parent.Position, pivot))
            return false;

        turnVoxel = parent.Voxel;
        turnPos = pivot;
        gScore = parent.GScore + SegmentCost(parent.Position, pivot) + entryCost;
        return true;
    }

    private static float SegmentCost(Vector3 fromPos, Vector3 toPos)
        => Vector3.Distance(fromPos, toPos) + 0.2f * MathF.Abs(fromPos.Y - toPos.Y);

    // Weighted A* favors progress toward the goal over exploring a wide band of similar-cost detours.
    private float HeuristicDistance(ulong nodeVoxel, Vector3 v) => nodeVoxel != _goalVoxel ? Vector3.Distance(v, _goalPos) * HeuristicWeight : 0;

    private void AddToOpen(int nodeIndex)
    {
        ref var node = ref NodeSpan[nodeIndex];
        if (node.OpenHeapIndex < 0)
        {
            node.OpenHeapIndex = _openList.Count;
            _openList.Add(nodeIndex);
        }
        // update location
        PercolateUp(node.OpenHeapIndex);
    }

    // remove first (minimal) node from open heap and mark as closed
    private int PopMinOpen()
    {
        var nodeSpan = NodeSpan;
        int nodeIndex = _openList[0];
        _openList[0] = _openList[_openList.Count - 1];
        _openList.RemoveAt(_openList.Count - 1);
        nodeSpan[nodeIndex].OpenHeapIndex = -1;
        if (_openList.Count > 0)
        {
            nodeSpan[_openList[0]].OpenHeapIndex = 0;
            PercolateDown(0);
        }
        return nodeIndex;
    }

    private void PercolateUp(int heapIndex)
    {
        var nodeSpan = NodeSpan;
        int nodeIndex = _openList[heapIndex];
        int parent = (heapIndex - 1) >> 1;
        while (heapIndex > 0 && HeapLess(ref nodeSpan[nodeIndex], ref nodeSpan[_openList[parent]]))
        {
            _openList[heapIndex] = _openList[parent];
            nodeSpan[_openList[heapIndex]].OpenHeapIndex = heapIndex;
            heapIndex = parent;
            parent = (heapIndex - 1) >> 1;
        }
        _openList[heapIndex] = nodeIndex;
        nodeSpan[nodeIndex].OpenHeapIndex = heapIndex;
    }

    private void PercolateDown(int heapIndex)
    {
        var nodeSpan = NodeSpan;
        int nodeIndex = _openList[heapIndex];
        int maxSize = _openList.Count;
        while (true)
        {
            int child1 = (heapIndex << 1) + 1;
            if (child1 >= maxSize)
                break;
            int child2 = child1 + 1;
            if (child2 == maxSize || HeapLess(ref nodeSpan[_openList[child1]], ref nodeSpan[_openList[child2]]))
            {
                if (HeapLess(ref nodeSpan[_openList[child1]], ref nodeSpan[nodeIndex]))
                {
                    _openList[heapIndex] = _openList[child1];
                    nodeSpan[_openList[heapIndex]].OpenHeapIndex = heapIndex;
                    heapIndex = child1;
                }
                else
                {
                    break;
                }
            }
            else if (HeapLess(ref nodeSpan[_openList[child2]], ref nodeSpan[nodeIndex]))
            {
                _openList[heapIndex] = _openList[child2];
                nodeSpan[_openList[heapIndex]].OpenHeapIndex = heapIndex;
                heapIndex = child2;
            }
            else
            {
                break;
            }
        }
        _openList[heapIndex] = nodeIndex;
        nodeSpan[nodeIndex].OpenHeapIndex = heapIndex;
    }

    private bool HeapLess(ref Node nodeL, ref Node nodeR)
    {
        var fl = nodeL.GScore + nodeL.HScore;
        var fr = nodeR.GScore + nodeR.HScore;
        if (fl + 0.00001f < fr)
            return true;
        else if (fr + 0.00001f < fl)
            return false;
        else
            return nodeL.GScore > nodeR.GScore; // tie-break towards larger g-values
    }
}
