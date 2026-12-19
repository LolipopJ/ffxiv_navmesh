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

    private VoxelMap _volume;
    private List<Node> _nodes = new(); // grow only (TODO: consider chunked vector)
    private Dictionary<ulong, int> _nodeLookup = new(); // voxel -> node index
    private List<int> _openList = new(); // heap containing node indices
    private int _bestNodeIndex;
    private ulong _goalVoxel;
    private Vector3 _goalPos;
    private bool _useRaycast;
    private bool _allowReopen = false; // this is extremely expensive and doesn't seem to actually improve the result
    private float _raycastLimitSq = float.MaxValue;
    private AvoidanceCircle _avoid;
    private bool _allowPerturbation;
    private bool _hasCruiseAltitudeBias;
    private float _cruiseTargetY;
    private float _altitudePenaltyMaxDiff;
    private Vector3 _startPos;
    private float _totalHorizDistSq;

    public VoxelMap Volume => _volume;
    public Span<Node> NodeSpan => CollectionsMarshal.AsSpan(_nodes);

    public VoxelPathfind(VoxelMap volume)
    {
        _volume = volume;
    }

    public List<(ulong voxel, Vector3 p)> FindPath(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool useRaycast, bool returnIntermediatePoints, CancellationToken cancel, Vector3? avoidCenter = null, float avoidRadius = 0, bool allowPerturbation = false)
    {
        cancel.ThrowIfCancellationRequested();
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
        _allowPerturbation = allowPerturbation;
        var dx = toPos.X - fromPos.X;
        var dz = toPos.Z - fromPos.Z;
        _totalHorizDistSq = dx * dx + dz * dz;
        if (allowPerturbation && Service.Config.VarietyFactor > 0f && _totalHorizDistSq >= 225f)
        {
            var maxBias = (Service.Config.VarietyFactor * 12.0f);
            var minBias = MathF.Min(1.5f, maxBias * 0.5f);
            var deltaY = minBias + (float)_rng.NextDouble() * (maxBias - minBias);
            _cruiseTargetY = MathF.Max(fromPos.Y, toPos.Y) + deltaY;
            _altitudePenaltyMaxDiff = MathF.Max(15f, maxBias);
            _startPos = fromPos;
            _hasCruiseAltitudeBias = true;
        }
        else
        {
            _hasCruiseAltitudeBias = false;
        }

        if (_avoid.Crosses(fromPos, toPos) && TryFindPathAroundAvoid(fromVoxel, toVoxel, fromPos, toPos, returnIntermediatePoints, cancel) is { } around)
            return around;

        return FindLeg(fromVoxel, toVoxel, fromPos, toPos, returnIntermediatePoints, cancel);
    }

    private List<(ulong voxel, Vector3 p)> FindLeg(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool returnIntermediatePoints, CancellationToken cancel)
    {
        Start(fromVoxel, toVoxel, fromPos, toPos);
        Execute(cancel);
        var path = BuildPathToVisitedNode(_bestNodeIndex, returnIntermediatePoints);
        return _avoid.Active && PathViolatesAvoid(path) ? [] : path;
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

            // prefer LoS along the geometric corridor, otherwise pathfind and make sure it still clears
            List<(ulong voxel, Vector3 p)> leg;
            if (!_avoid.Crosses(curPos, nextPos) && VoxelSearch.LineOfSight(_volume, curVoxel, nextVoxel, curPos, nextPos))
            {
                leg = [(nextVoxel, nextPos)];
            }
            else
            {
                leg = FindLeg(curVoxel, nextVoxel, curPos, nextPos, returnIntermediatePoints, cancel);
                if (leg.Count == 0)
                    return null;
                leg.RemoveAt(0); // already have curPos in merged
            }

            merged.AddRange(leg);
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
    }

    // returns whether search is to be terminated; on success, first node of the open list would contain found goal
    public bool ExecuteStep()
    {
        var nodeSpan = NodeSpan;
        if (_openList.Count == 0 || nodeSpan[_bestNodeIndex].HScore <= 0)
            return false;

        var curNodeIndex = PopMinOpen();
        ref var curNode = ref nodeSpan[curNodeIndex];
        //Service.Log.Debug($"volume pathfind: considering {curNode.Voxel:X} (#{curNodeIndex}), g={curNode.GScore:f3}, h={curNode.HScore:f3}");

        var curVoxel = curNode.Voxel;
        foreach (var dest in EnumerateNeighbours(curVoxel, 0, -1, 0))
            VisitNeighbour(curNodeIndex, dest);
        foreach (var dest in EnumerateNeighbours(curVoxel, 0, +1, 0))
            VisitNeighbour(curNodeIndex, dest);
        foreach (var dest in EnumerateNeighbours(curVoxel, -1, 0, 0))
            VisitNeighbour(curNodeIndex, dest);
        foreach (var dest in EnumerateNeighbours(curVoxel, +1, 0, 0))
            VisitNeighbour(curNodeIndex, dest);
        foreach (var dest in EnumerateNeighbours(curVoxel, 0, 0, -1))
            VisitNeighbour(curNodeIndex, dest);
        foreach (var dest in EnumerateNeighbours(curVoxel, 0, 0, +1))
            VisitNeighbour(curNodeIndex, dest);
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
                //Service.Log.Debug($"volume pathfind: backpath next {nextNode.Voxel:X} (#{nextIndex})");
                if (prevNode.TurnVoxel != VoxelMap.InvalidVoxel)
                {
                    AddBackSegment(res, prevNode.Voxel, prevNode.Position, prevNode.TurnVoxel, prevNode.TurnPosition, returnIntermediatePoints, keepEnd: true);
                    AddBackSegment(res, prevNode.TurnVoxel, prevNode.TurnPosition, nextNode.Voxel, nextNode.Position, returnIntermediatePoints, keepEnd: false);
                }
                else
                {
                    AddBackSegment(res, prevNode.Voxel, prevNode.Position, nextNode.Voxel, nextNode.Position, returnIntermediatePoints, keepEnd: false);
                }
                nodeIndex = nextIndex;
            }
            res.Reverse();
            // The remaining segment is entirely inside the same empty leaf.
            if (res[^1].p != _goalPos)
                res.Add((_goalVoxel, _goalPos));
        }
        return res;
    }

    private void AddBackSegment(List<(ulong voxel, Vector3 p)> res, ulong fromVoxel, Vector3 fromPos, ulong toVoxel, Vector3 toPos, bool returnIntermediatePoints, bool keepEnd)
    {
        if (!returnIntermediatePoints)
        {
            res.Add((toVoxel, toPos));
            return;
        }

        if (fromVoxel != toVoxel)
        {
            var delta = toPos - fromPos;
            foreach (var v in VoxelSearch.EnumerateVoxelsInLine(_volume, fromVoxel, toVoxel, fromPos, toPos))
                res.Add((v.voxel, fromPos + v.t * delta));
        }
        if ((keepEnd || fromVoxel == toVoxel) && (res.Count == 0 || res[^1].p != toPos))
            res.Add((toVoxel, toPos));
    }

    private IEnumerable<ulong> EnumerateNeighbours(ulong voxel, int dx, int dy, int dz)
    {
        var l0Desc = _volume.Levels[0];
        var l1Desc = _volume.Levels[1];
        var l2Desc = _volume.Levels[2];
        var l0Index = VoxelMap.DecodeIndex(ref voxel); // should always be valid
        var l1Index = VoxelMap.DecodeIndex(ref voxel);
        var l2Index = VoxelMap.DecodeIndex(ref voxel);
        var l0Coords = l0Desc.IndexToVoxel(l0Index);
        var l1Coords = l1Desc.IndexToVoxel(l1Index); // not valid if l1 is invalid
        var l2Coords = l2Desc.IndexToVoxel(l2Index); // not valid if l2 is invalid

        if (l2Index != VoxelMap.IndexLevelMask)
        {
            // starting from L2 node
            var l2Neighbour = (l2Coords.x + dx, l2Coords.y + dy, l2Coords.z + dz);
            if (l2Desc.InBounds(l2Neighbour))
            {
                // L2->L2 in same L1 tile
                var neighbourVoxel = VoxelMap.EncodeIndex(l2Desc.VoxelToIndex(l2Neighbour));
                neighbourVoxel = VoxelMap.EncodeIndex(l1Index, neighbourVoxel);
                neighbourVoxel = VoxelMap.EncodeIndex(l0Index, neighbourVoxel);
                //Service.Log.Debug($"L2->L2 within L1: {voxel:X4}{l2Index:X4}{l1Index:X4}{l0Index:X4}->{neighbourVoxel:X}");
                if (_volume.IsEmpty(neighbourVoxel))
                {
                    yield return neighbourVoxel;
                }
                // else: L2 is occupied, so we can't go there
                yield break;
            }
        }

        if (l1Index != VoxelMap.IndexLevelMask)
        {
            // starting from L1 node -or- L2 node at the boundary
            var l1Neighbour = (l1Coords.x + dx, l1Coords.y + dy, l1Coords.z + dz);
            if (l1Desc.InBounds(l1Neighbour))
            {
                // L1/L2->L1 in same L0 tile
                var neighbourVoxel = VoxelMap.EncodeIndex(l1Desc.VoxelToIndex(l1Neighbour));
                neighbourVoxel = VoxelMap.EncodeIndex(l0Index, neighbourVoxel);
                //Service.Log.Debug($"L1/L2->L1 within L0: {voxel:X4}{l2Index:X4}{l1Index:X4}{l0Index:X4}->{neighbourVoxel:X}");
                if (_volume.IsEmpty(neighbourVoxel))
                {
                    // destination L1 is fully empty
                    yield return neighbourVoxel;
                }
                else if (l2Index != VoxelMap.IndexLevelMask)
                {
                    // L2->L2 across L1 border (but in same L0)
                    int l2X = dx == 0 ? l2Coords.x : dx > 0 ? 0 : l2Desc.NumCellsX - 1;
                    int l2Y = dy == 0 ? l2Coords.y : dy > 0 ? 0 : l2Desc.NumCellsY - 1;
                    int l2Z = dz == 0 ? l2Coords.z : dz > 0 ? 0 : l2Desc.NumCellsZ - 1;
                    var l2NeighbourVoxel = VoxelMap.EncodeSubIndex(neighbourVoxel, l2Desc.VoxelToIndex(l2X, l2Y, l2Z), 2);
                    //Service.Log.Debug($"- L2->L1 within L0: {voxel:X4}{l2Index:X4}{l1Index:X4}{l0Index:X4}->{l2NeighbourVoxel:X}");
                    if (_volume.IsEmpty(l2NeighbourVoxel))
                    {
                        yield return l2NeighbourVoxel;
                    }
                }
                else
                {
                    // L1->L2 is same L0, enumerate all empty border voxels
                    foreach (var v in EnumerateBorder(neighbourVoxel, 2, dx, dy, dz))
                    {
                        //Service.Log.Debug($"- L1->L2 within L0: {voxel:X4}{l2Index:X4}{l1Index:X4}{l0Index:X4}->{v:X}");
                        if (_volume.IsEmpty(v))
                        {
                            yield return v;
                        }
                    }
                }
                yield break;
            }
        }

        //if (l0Index != VoxelMap.IndexLevelMask) - this is always true
        {
            // starting from L0 node -or- L1/L2 node at the boundary
            var l0Neighbour = (l0Coords.x + dx, l0Coords.y + dy, l0Coords.z + dz);
            if (l0Desc.InBounds(l0Neighbour))
            {
                var neighbourVoxel = VoxelMap.EncodeIndex(l0Desc.VoxelToIndex(l0Neighbour));
                //Service.Log.Debug($"L0/L1/L2->L0: {voxel:X4}{l2Index:X4}{l1Index:X4}{l0Index:X4}->{neighbourVoxel:X}");
                if (_volume.IsEmpty(neighbourVoxel))
                {
                    // destination L0 is fully empty
                    yield return neighbourVoxel;
                }
                else if (l1Index != VoxelMap.IndexLevelMask)
                {
                    // L1/L2 across L0 border
                    int l1X = dx == 0 ? l1Coords.x : dx > 0 ? 0 : l1Desc.NumCellsX - 1;
                    int l1Y = dy == 0 ? l1Coords.y : dy > 0 ? 0 : l1Desc.NumCellsY - 1;
                    int l1Z = dz == 0 ? l1Coords.z : dz > 0 ? 0 : l1Desc.NumCellsZ - 1;
                    var l1NeighbourVoxel = VoxelMap.EncodeSubIndex(neighbourVoxel, l1Desc.VoxelToIndex(l1X, l1Y, l1Z), 1);
                    //Service.Log.Debug($"- L1/L2->L1: {voxel:X4}{l2Index:X4}{l1Index:X4}{l0Index:X4}->{l1NeighbourVoxel:X}");
                    if (_volume.IsEmpty(l1NeighbourVoxel))
                    {
                        // L1/L2 -> L1
                        yield return l1NeighbourVoxel;
                    }
                    else if (l2Index != VoxelMap.IndexLevelMask)
                    {
                        // L2->L2 across L0 border
                        int l2X = dx == 0 ? l2Coords.x : dx > 0 ? 0 : l2Desc.NumCellsX - 1;
                        int l2Y = dy == 0 ? l2Coords.y : dy > 0 ? 0 : l2Desc.NumCellsY - 1;
                        int l2Z = dz == 0 ? l2Coords.z : dz > 0 ? 0 : l2Desc.NumCellsZ - 1;
                        var l2NeighbourVoxel = VoxelMap.EncodeSubIndex(l1NeighbourVoxel, l2Desc.VoxelToIndex(l2X, l2Y, l2Z), 2);
                        //Service.Log.Debug($"- L2->L2: {voxel:X4}{l2Index:X4}{l1Index:X4}{l0Index:X4}->{l2NeighbourVoxel:X}");
                        if (_volume.IsEmpty(l2NeighbourVoxel))
                        {
                            yield return l2NeighbourVoxel;
                        }
                    }
                    else
                    {
                        // L1->L2 across L0 border
                        foreach (var v in EnumerateBorder(l1NeighbourVoxel, 2, dx, dy, dz))
                        {
                            //Service.Log.Debug($"- L1->L2: {voxel:X4}{l2Index:X4}{l1Index:X4}{l0Index:X4}->{v:X}");
                            if (_volume.IsEmpty(v))
                            {
                                yield return v;
                            }
                        }
                    }
                }
                else
                {
                    // L0->L1/L2
                    foreach (var v1 in EnumerateBorder(neighbourVoxel, 1, dx, dy, dz))
                    {
                        //Service.Log.Debug($"- L0->L1: {voxel:X4}{l2Index:X4}{l1Index:X4}{l0Index:X4}->{v1:X}");
                        if (_volume.IsEmpty(v1))
                        {
                            // L0->L1
                            yield return v1;
                        }
                        else
                        {
                            foreach (var v2 in EnumerateBorder(v1, 2, dx, dy, dz))
                            {
                                //Service.Log.Debug($"-- L0->L2: {voxel:X4}{l2Index:X4}{l1Index:X4}{l0Index:X4}->{v2:X}");
                                if (_volume.IsEmpty(v2))
                                {
                                    // L0->L2
                                    yield return v2;
                                }
                            }
                        }
                    }
                }
                yield break;
            }
        }
    }

    private IEnumerable<ulong> EnumerateBorder(ulong voxel, int level, int dx, int dy, int dz)
    {
        var ld = _volume.Levels[level];
        var (xmin, xmax) = dx == 0 ? (0, ld.NumCellsX - 1) : dx > 0 ? (0, 0) : (ld.NumCellsX - 1, ld.NumCellsX - 1);
        var (ymin, ymax) = dy == 0 ? (0, ld.NumCellsY - 1) : dy > 0 ? (0, 0) : (ld.NumCellsY - 1, ld.NumCellsY - 1);
        var (zmin, zmax) = dz == 0 ? (0, ld.NumCellsZ - 1) : dz > 0 ? (0, 0) : (ld.NumCellsZ - 1, ld.NumCellsZ - 1);
        //Service.Log.Debug($"enum border: {voxel:X} @ {level} + ({dx}, {dy}, {dz}): {xmin}-{xmax}, {ymin}-{ymax}, {zmin}-{zmax}");
        for (int z = zmin; z <= zmax; ++z)
        {
            for (int x = xmin; x <= xmax; ++x)
            {
                for (int y = ymin; y <= ymax; ++y)
                {
                    yield return VoxelMap.EncodeSubIndex(voxel, ld.VoxelToIndex(x, y, z), level);
                }
            }
        }
    }

    private void VisitNeighbour(int parentIndex, ulong nodeVoxel)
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
            && VoxelSearch.LineOfSight(_volume, parentNode.Voxel, nodeVoxel, parentNode.Position, _goalPos);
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

    private Random _rng = new();

    private bool TryResolveTransition(Span<Node> nodeSpan, int parentIndex, ulong destVoxel, Vector3 destPos, bool directFromParent, out int incomingParent, out ulong turnVoxel, out Vector3 turnPos, out float gScore)
    {
        incomingParent = parentIndex;
        turnVoxel = VoxelMap.InvalidVoxel;
        turnPos = default;
        gScore = 0;

        ref var parent = ref nodeSpan[parentIndex];
        var grandParentIndex = parent.ParentIndex;
        var hasGrandParent = _useRaycast && grandParentIndex != parentIndex;
        var applyAltitudeBias = _hasCruiseAltitudeBias && destVoxel != _goalVoxel && _totalHorizDistSq > 1e-4f;
        float randomFactor = _allowPerturbation ? (float)_rng.NextDouble() * Service.Config.VarietyFactor : 0f;

        if (hasGrandParent)
        {
            ref var grandParent = ref nodeSpan[grandParentIndex];
            var distSq = (grandParent.Position - destPos).LengthSquared();
            if (distSq <= _raycastLimitSq
                && !_avoid.Crosses(grandParent.Position, destPos)
                && VoxelSearch.LineOfSight(_volume, grandParent.Voxel, destVoxel, grandParent.Position, destPos))
            {
                incomingParent = grandParentIndex;
                gScore = grandParent.GScore + SegmentCost(grandParent.Position, destPos, MathF.Sqrt(distSq), applyAltitudeBias) + randomFactor;
                return true;
            }
        }

        if (!_avoid.Crosses(parent.Position, destPos)
            && (directFromParent || VoxelSearch.LineOfSight(_volume, parent.Voxel, destVoxel, parent.Position, destPos)))
        {
            gScore = parent.GScore + SegmentCost(parent.Position, destPos, (parent.Position - destPos).Length(), applyAltitudeBias) + randomFactor;
            return true;
        }

        // Entering a finer neighbour at an angle can clip a solid sibling; turn inside the open parent voxel first, then cross straight through the opening.
        var pivot = VoxelSearch.FindClosestVoxelPoint(_volume, parent.Voxel, destPos);
        if (pivot == parent.Position
            || _avoid.Crosses(pivot, destPos)
            || !VoxelSearch.LineOfSight(_volume, parent.Voxel, destVoxel, pivot, destPos))
            return false;

        var entryCost = SegmentCost(pivot, destPos, (pivot - destPos).Length(), applyAltitudeBias);
        if (hasGrandParent)
        {
            ref var grandParent = ref nodeSpan[grandParentIndex];
            var distSq = (grandParent.Position - pivot).LengthSquared();
            if (distSq <= _raycastLimitSq
                && !_avoid.Crosses(grandParent.Position, pivot)
                && VoxelSearch.LineOfSight(_volume, grandParent.Voxel, parent.Voxel, grandParent.Position, pivot))
            {
                incomingParent = grandParentIndex;
                turnVoxel = parent.Voxel;
                turnPos = pivot;
                gScore = grandParent.GScore + SegmentCost(grandParent.Position, pivot, MathF.Sqrt(distSq), applyAltitudeBias) + entryCost + randomFactor;
                return true;
            }
        }

        if (_avoid.Crosses(parent.Position, pivot))
            return false;

        turnVoxel = parent.Voxel;
        turnPos = pivot;
        gScore = parent.GScore + SegmentCost(parent.Position, pivot, (parent.Position - pivot).Length(), applyAltitudeBias) + entryCost + randomFactor;
        return true;
    }

    private float SegmentCost(Vector3 fromPos, Vector3 toPos, float baseDistance, bool applyAltitudeBias)
    {
        float verticalPenalty = 0.2f * MathF.Abs(fromPos.Y - toPos.Y);
        float altitudePenalty = 0f;
        if (applyAltitudeBias)
        {
            var mid = (fromPos + toPos) * 0.5f;
            var dx = _goalPos.X - _startPos.X;
            var dz = _goalPos.Z - _startPos.Z;
            var t = Math.Clamp(((mid.X - _startPos.X) * dx + (mid.Z - _startPos.Z) * dz) / _totalHorizDistSq, 0f, 1f);
            var bell = 4f * t * (1f - t);
            var lineY = _startPos.Y + (_goalPos.Y - _startPos.Y) * t;
            var desiredY = lineY + (_cruiseTargetY - lineY) * bell;
            altitudePenalty = MathF.Min(MathF.Abs(mid.Y - desiredY), _altitudePenaltyMaxDiff) * 0.025f * baseDistance;
        }
        return baseDistance + verticalPenalty + altitudePenalty;
    }

    private float HeuristicDistance(ulong nodeVoxel, Vector3 v) => nodeVoxel != _goalVoxel ? (v - _goalPos).Length() * 0.999f : 0;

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
