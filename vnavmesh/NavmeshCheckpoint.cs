using DotRecast.Detour;
using Navmesh.NavVolume;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;

namespace Navmesh;

// Append-only per-tile build checkpoint stored as <cacheKey>.navmesh.part.
// Validates Navmesh.Version, effective customization/settings version, tiling, and flyability before resuming.
public sealed class NavmeshCheckpoint : IDisposable
{
    private const uint Magic = 0x504D564E; // 'NVMP'
    private const uint FormatVersion = 1;

    private readonly FileInfo _file;
    private readonly int _customizationVersion;
    private readonly int _numTilesX;
    private readonly int _numTilesZ;
    private readonly bool _flyable;
    private readonly int[] _tilesPerLevel;
    private readonly Vector3 _boundsMin;
    private readonly Vector3 _boundsMax;
    private readonly object _writeLock = new();
    private readonly Dictionary<(int x, int z), (DtMeshData? Mesh, VoxelMap? Volume)> _tiles = new();
    private FileStream? _appendStream;

    public int CompletedCount => _tiles.Count;

    private NavmeshCheckpoint(FileInfo file, int customizationVersion, int numTilesX, int numTilesZ, bool flyable, int[] tilesPerLevel, Vector3 boundsMin, Vector3 boundsMax)
    {
        _file = file;
        _customizationVersion = customizationVersion;
        _numTilesX = numTilesX;
        _numTilesZ = numTilesZ;
        _flyable = flyable;
        _tilesPerLevel = [.. tilesPerLevel];
        _boundsMin = boundsMin;
        _boundsMax = boundsMax;
    }

    public static NavmeshCheckpoint OpenOrCreate(FileInfo file, int customizationVersion, int numTilesX, int numTilesZ, bool flyable, int[] tilesPerLevel, Vector3 boundsMin, Vector3 boundsMax, bool allowResume)
    {
        var cp = new NavmeshCheckpoint(file, customizationVersion, numTilesX, numTilesZ, flyable, tilesPerLevel, boundsMin, boundsMax);
        if (!allowResume)
        {
            TryDelete(file);
            cp.CreateFreshStream();
            return cp;
        }

        if (file.Exists && cp.TryLoadAndAttach())
            return cp;

        TryDelete(file);
        cp.CreateFreshStream();
        return cp;
    }

    public bool HasTile(int x, int z) => _tiles.ContainsKey((x, z));

    public bool TryGetTile(int x, int z, out (DtMeshData? Mesh, VoxelMap? Volume) data) => _tiles.TryGetValue((x, z), out data);

    public void RecordTile(int x, int z, DtMeshData? mesh, VoxelMap? volume)
    {
        byte[] payload;
        using (var ms = new MemoryStream())
        {
            using (var brotli = new BrotliStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            using (var writer = new BinaryWriter(brotli))
            {
                writer.Write(x);
                writer.Write(z);
                writer.Write(mesh != null);
                if (mesh != null)
                    Navmesh.SerializeMeshTile(writer, mesh);
                writer.Write(_flyable && volume != null);
                if (_flyable && volume != null)
                    Navmesh.SerializeVolumeTile(writer, volume.RootTile);
            }
            payload = ms.ToArray();
        }

        lock (_writeLock)
        {
            if (_appendStream == null)
                return;
            long recordStart = _appendStream.Position;
            try
            {
                Span<byte> lenBuf = stackalloc byte[4];
                BitConverter.TryWriteBytes(lenBuf, payload.Length);
                _appendStream.Write(lenBuf);
                _appendStream.Write(payload, 0, payload.Length);
                _appendStream.Flush();
            }
            catch (Exception ex)
            {
                Service.Log.Warning($"[NavmeshCheckpoint] Failed to append tile {x}x{z} to '{_file.FullName}': {ex.Message}");
                try
                {
                    _appendStream.SetLength(recordStart);
                    _appendStream.Position = recordStart;
                }
                catch
                {
                    _appendStream.Dispose();
                    _appendStream = null;
                }
            }
        }
    }

    public void Delete()
    {
        Dispose();
        TryDelete(_file);
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            _appendStream?.Dispose();
            _appendStream = null;
        }
    }

    public static bool TryDelete(FileInfo file)
    {
        if (!file.Exists)
            return false;
        try
        {
            file.Delete();
            return true;
        }
        catch (Exception ex)
        {
            Service.Log.Warning($"[NavmeshCheckpoint] Failed to delete '{file.FullName}': {ex.Message}");
            return false;
        }
    }

    private void CreateFreshStream()
    {
        try
        {
            _file.Directory?.Create();
            var stream = _file.Open(FileMode.Create, FileAccess.Write, FileShare.None);
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                WriteHeader(writer);
            stream.Flush();
            _appendStream = stream;
        }
        catch (Exception ex)
        {
            Service.Log.Warning($"[NavmeshCheckpoint] Failed to create checkpoint '{_file.FullName}': {ex.Message}");
            _appendStream = null;
        }
    }

    private bool TryLoadAndAttach()
    {
        FileStream? stream = null;
        try
        {
            stream = _file.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using (var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                if (!ReadAndValidateHeader(reader))
                {
                    Service.Log.Debug($"[NavmeshCheckpoint] Invalidating outdated checkpoint '{_file.Name}'");
                    stream.Dispose();
                    return false;
                }

                while (stream.Position < stream.Length)
                {
                    long recordStart = stream.Position;
                    if (stream.Length - recordStart < sizeof(int))
                    {
                        stream.SetLength(recordStart);
                        break;
                    }

                    int recordLen = reader.ReadInt32();
                    if (recordLen <= 0 || recordLen > stream.Length - stream.Position)
                    {
                        stream.SetLength(recordStart);
                        break;
                    }

                    var payload = reader.ReadBytes(recordLen);
                    if (!TryDeserializeTileRecord(payload, out var x, out var z, out var mesh, out var volume))
                    {
                        stream.SetLength(recordStart);
                        break;
                    }

                    _tiles[(x, z)] = (mesh, volume);
                }
            }

            stream.Seek(0, SeekOrigin.End);
            _appendStream = stream;
            Service.Log.Debug($"[NavmeshCheckpoint] Resumed '{_file.Name}' with {_tiles.Count}/{_numTilesX * _numTilesZ} tile(s)");
            return true;
        }
        catch (Exception ex)
        {
            Service.Log.Warning($"[NavmeshCheckpoint] Failed to load checkpoint '{_file.FullName}': {ex.Message}");
            stream?.Dispose();
            _tiles.Clear();
            return false;
        }
    }

    private void WriteHeader(BinaryWriter writer)
    {
        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write(Navmesh.Version);
        writer.Write(_customizationVersion);
        writer.Write(_numTilesX);
        writer.Write(_numTilesZ);
        writer.Write(_flyable);
        writer.Write(_tilesPerLevel.Length);
        foreach (var n in _tilesPerLevel)
            writer.Write(n);
    }

    private bool ReadAndValidateHeader(BinaryReader reader)
    {
        if (reader.BaseStream.Length < 4 + 4 + 4 + 4 + 4 + 4 + 1 + 4)
            return false;
        if (reader.ReadUInt32() != Magic)
            return false;
        if (reader.ReadUInt32() != FormatVersion)
            return false;
        if (reader.ReadUInt32() != Navmesh.Version)
            return false;
        if (reader.ReadInt32() != _customizationVersion)
            return false;
        if (reader.ReadInt32() != _numTilesX || reader.ReadInt32() != _numTilesZ)
            return false;
        if (reader.ReadBoolean() != _flyable)
            return false;
        int numLevels = reader.ReadInt32();
        if (numLevels != _tilesPerLevel.Length)
            return false;
        var levels = new int[numLevels];
        for (int i = 0; i < numLevels; ++i)
            levels[i] = reader.ReadInt32();
        return levels.SequenceEqual(_tilesPerLevel);
    }

    private bool TryDeserializeTileRecord(byte[] payload, out int x, out int z, out DtMeshData? mesh, out VoxelMap? volume)
    {
        x = z = 0;
        mesh = null;
        volume = null;
        try
        {
            using var ms = new MemoryStream(payload, writable: false);
            using var brotli = new BrotliStream(ms, CompressionMode.Decompress);
            using var reader = new BinaryReader(brotli);

            x = reader.ReadInt32();
            z = reader.ReadInt32();
            if (x < 0 || x >= _numTilesX || z < 0 || z >= _numTilesZ)
                return false;

            if (reader.ReadBoolean())
                mesh = Navmesh.DeserializeMeshTile(reader);

            if (reader.ReadBoolean())
            {
                if (!_flyable)
                    return false;
                volume = new VoxelMap(_boundsMin, _boundsMax, _tilesPerLevel);
                Navmesh.DeserializeVolumeTile(reader, volume.RootTile);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
