using Bfcs.Expressions;
using Bfcs.MathObjects;
using Bfcs.MathOperations;
using BoonOrg.Commands;
using BoonOrg.Geometry;
using BoonOrg.Geometry.Creators;
using BoonOrg.Geometry.Services;
using BoonOrg.Identification;
using BoonOrg.Registrations;
using BoonOrg.Registrations.Domain;
using BoonOrg.Scripting;
using BoonOrg.Storage;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BoonOrg.StreamlineBuilder;

internal sealed class BoonGeometrySource
{
    private const double BoundingBoxHalfSize = 500;
    private const double MinimumFieldMagnitude = 1e-12;

    private readonly string _file;
    private readonly IResolver _resolver;
    private readonly object _lock = new();
    private readonly Dictionary<string, Lineage> _lineages = new(StringComparer.Ordinal);
    private ulong _lastMeshId = (ulong)Random.Shared.NextInt64(1, long.MaxValue / 2);

    public BoonGeometrySource(string file)
    {
        _file = file;
        _resolver = Resolver.Builder().Build("BFCS", ["BoonOrg.Horn"]);
    }

    public void Validate()
    {
        lock (_lock)
        {
            var (document, container) = Load(0);
            if (container.FindByName<IEVector3D>("VectorField") == null &&
                (document.Get<ITrimeshCollections>()?.Count ?? 0) == 0)
                throw new InvalidOperationException("Input must define VectorField or a triangle mesh collection.");
        }
    }

    private (IDocument Document, IIdentifiableContainer Container) Load(double time)
    {
        var document = _resolver.Resolve<IDocumentServer>().Prepare(_file)
            ?? throw new InvalidOperationException("Could not prepare input document.");
        document.Initialize(_file);
        var container = document.GetOrCreate<IIdentifiableContainer>();
        container.Clear();
        var timeExpression = _resolver.Resolve<IExpression>();
        timeExpression.Identification.Rename("t");
        timeExpression.Set(time);
        container.Add(timeExpression);

        var reader = _resolver.Resolve<IScriptCommandFileReader>();
        string? error = null;
        reader.ErrorMessageHandler += message => { error = message.Text; Console.Error.WriteLine(message.Text); };
        reader.ResultMessageHandler += message => Console.WriteLine(message.Text);
        reader.Read(document, _file);
        if (error != null) throw new InvalidOperationException($"Input error: {error}");

        var handlers = _resolver.Resolve<IEnumerable<IScriptCommandHandler>>()
            .SelectMany(handler => handler.Keywords.Select(keyword => (keyword, handler)))
            .ToDictionary(pair => pair.keyword, pair => pair.handler, StringComparer.OrdinalIgnoreCase);
        var commands = reader.ScriptCommandFile.Commands.ToArray();
        var executer = _resolver.Resolve<ICommandExecuter>();
        executer.Start(reader);
        try
        {
            foreach (var command in commands)
            {
                if ((command.Key.Equals("var", StringComparison.OrdinalIgnoreCase) ||
                     command.Key.Equals("set", StringComparison.OrdinalIgnoreCase)) &&
                    command.Text.Split('=', 2)[0].Trim().Equals("t", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The variable t is supplied by the builder and cannot be redefined.");
                if (!handlers.TryGetValue(command.Key, out var handler))
                    throw new InvalidOperationException($"Unsupported input command: {command.Key}");
                if (!handler.Parse(container, reader, command) || error != null)
                    throw new InvalidOperationException($"Could not parse input command: {command.Key}: {command.Text}");
            }
            foreach (var command in commands)
            {
                if (!command.Execute(executer, document) || error != null)
                    throw new InvalidOperationException($"Could not execute input command: {command.Key}: {command.Text}");
            }
        }
        finally { executer.Stop(); }
        return (document, container);
    }

    private static IEVector3D RequireField(IIdentifiableContainer container) =>
        container.FindByName<IEVector3D>("VectorField")
        ?? throw new InvalidOperationException("Streamline requests require the vector expression VectorField.");

    public CollectionMesh[] GetCollection(string name)
    {
        lock (_lock)
        {
            var (document, _) = Load(0);
            var collection = document.Get<ITrimeshCollections>()?.Get(name)
                ?? throw new CollectionNotFoundException(name);
            return collection.Items.Select(item =>
            {
                var name = item.Mesh.Identification.Name;
                var mesh = ConvertMesh(item.Mesh)
                    ?? throw new InvalidOperationException($"Collection mesh '{name}' is invalid.");
                CollectionMaterial? material = null;
                if (item.Material != null)
                {
                    var pbr = item.Material.PbrProperty
                        ?? throw new InvalidOperationException($"Material for '{name}' has no PBR properties.");
                    var color = pbr.Colour
                        ?? throw new InvalidOperationException($"Material for '{name}' has no color.");
                    float[] values = [color.Red, color.Green, color.Blue, color.Alpha, pbr.MetallicRatio, pbr.RoughnessRatio];
                    if (values.Any(value => !float.IsFinite(value) || value < 0 || value > 1))
                        throw new InvalidOperationException($"Material for '{name}' contains invalid values.");
                    material = new CollectionMaterial(item.Material.Identification.Name, values);
                }
                return new CollectionMesh(name, mesh, material);
            }).ToArray();
        }
    }

    public MeshData GetBounds(double time, double[] seed)
    {
        lock (_lock)
        {
            var (_, container) = Load(time);
            RequireField(container);
            var radius = GetRadius(container);
            var min = seed.Select(value => (float)(value - radius)).ToArray();
            var max = seed.Select(value => (float)(value + radius)).ToArray();
            if (min.Any(value => !float.IsFinite(value)) || max.Any(value => !float.IsFinite(value)) ||
                min.Zip(max).Any(pair => pair.First >= pair.Second))
                throw new InvalidOperationException("The seed and TubeRadius cannot be represented as valid bounds.");
            return new MeshData(Array.Empty<float>(), Array.Empty<float>(), Array.Empty<uint>(), min, max);
        }
    }

    // The complete mesh of the current lineage for this name.
    public MeshData GetMesh(string name, double time, double[] seed, double stepSize, int steps)
    {
        lock (_lock) return Update(name, time, seed, stepSize, steps).GetFull();
    }

    // The part of the mesh the client does not have yet, or the complete mesh when the client's mesh cannot be extended.
    public MeshResult GetMeshDelta(string name, double time, double[] seed, double stepSize, int steps,
        ulong meshId, uint knownVertices, uint knownTriangles)
    {
        lock (_lock)
        {
            var lineage = Update(name, time, seed, stepSize, steps);
            if (meshId == lineage.Id && lineage.Boundaries.Contains((knownVertices, knownTriangles)))
                return new MeshResult(lineage.Id, false, knownVertices, knownTriangles,
                    lineage.GetDelta(knownVertices, knownTriangles));
            return new MeshResult(lineage.Id, true, 0, 0, lineage.GetFull());
        }
    }

    private Lineage Update(string name, double time, double[] seed, double stepSize, int steps)
    {
        var scaledSteps = Math.Max(1, Math.Round(steps * time / 20.0));
        if (!double.IsFinite(scaledSteps) || scaledSteps > int.MaxValue)
            throw new InvalidOperationException("The animated integration step count exceeds the supported range.");
        steps = (int)scaledSteps;
        var fileBytes = File.ReadAllBytes(_file);
        var fileHash = Convert.ToHexString(SHA256.HashData(fileBytes));
        var parameters = new MeshParameters(time, seed[0], seed[1], seed[2], stepSize, steps, fileHash);
        _lineages.TryGetValue(name, out var lineage);
        if (lineage != null && lineage.Parameters == parameters)
            return lineage;

        var script = Regex.Replace(Encoding.UTF8.GetString(fileBytes), @"(?m)^[ \t]*#[^\r\n]*", "");
        var dependsOnTime = Regex.IsMatch(script, @"\bt\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!dependsOnTime && lineage != null && lineage.Parameters == parameters with { Time = lineage.Parameters.Time })
            return lineage;
        var trajectoryParameters = new TrajectoryParameters(
            dependsOnTime ? time : null, seed[0], seed[1], seed[2], stepSize, fileHash);
        var extend = lineage is { Trajectory: not null, Continuation: not null } &&
                     lineage.TrajectoryParameters == trajectoryParameters && lineage.Steps <= steps;

        // The lineage is dropped while it is modified, so a failure never leaves a half-extended mesh in the cache.
        _lineages.Remove(name);
        var computed = ComputeMesh(time, seed, stepSize, steps,
            extend ? lineage!.Trajectory : null, extend ? lineage!.Steps : 0, extend ? lineage!.Continuation : null);
        if (computed.IsCube || !extend)
        {
            if (computed.Delta == null)
                throw new InvalidOperationException("The streamline did not produce a mesh.");
            lineage = new Lineage(NewMeshId(), trajectoryParameters);
        }
        lineage!.Parameters = parameters;
        lineage.Steps = steps;
        lineage.Trajectory = computed.Trajectory;
        lineage.Continuation = computed.Continuation;
        if (computed.Delta != null)
            lineage.Append(computed.Delta);
        if (fileHash == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_file))))
            _lineages[name] = lineage;
        return lineage;
    }

    // Identifiers start at a random value so that a restarted Builder never matches a mesh id held by a client.
    private ulong NewMeshId() => ++_lastMeshId;

    private Computed ComputeMesh(double time, double[] seed, double stepSize, int steps, ITrajectory3D? trajectory,
        int previousSteps, TubeContinuation? continuation)
    {
        var (_, container) = Load(time);
        var field = RequireField(container);
        var settings = _resolver.Resolve<IIntegrationSettings>();
        settings.StepSize = stepSize;
        settings.Steps = steps;
        var adaptive = GetNumber(container, "Adaptive", 1);
        if (adaptive != 0 && adaptive != 1) throw new InvalidOperationException("Adaptive must be 0 or 1.");
        settings.Adaptive = adaptive == 1;
        settings.AdaptiveAccuracy = GetNumber(container, "Accuracy", 0.000001);
        if (!double.IsFinite(settings.StepSize) || settings.StepSize == 0 || settings.Steps < 1 ||
            !double.IsFinite(settings.AdaptiveAccuracy) || settings.AdaptiveAccuracy <= 0)
            throw new InvalidOperationException("Invalid integration settings.");
        var radius = GetRadius(container);

        var evaluator = _resolver.Resolve<IVectorFieldEvaluatorFactory>().Create(field, container);
        var integrator = _resolver.Resolve<IIntegrator>();
        var pointCreator = _resolver.Resolve<IPointCreator>();
        var start = pointCreator.Create(seed);

        // A streamline that cannot leave its seed collapses to one point, and BoonOrg then returns a tube
        // whose triangles all repeat vertices. Blender crashes on those, so return a cube instead.
        var fieldAtSeed = evaluator.Evaluate(start.Clone())?.ToPoint();
        if (fieldAtSeed != null && fieldAtSeed.Length < MinimumFieldMagnitude)
            return new Computed(CreateCube((float)(2 * radius)), null, null, true);

        // Stops diverging fields (e.g. Lorenz integrated backwards) from escaping to infinity.
        var box = _resolver.Resolve<IBox3D>();
        box.Minimum.Set(pointCreator.Create(-BoundingBoxHalfSize, -BoundingBoxHalfSize, -BoundingBoxHalfSize));
        box.Maximum.Set(pointCreator.Create(BoundingBoxHalfSize, BoundingBoxHalfSize, BoundingBoxHalfSize));
        var clipSettings = _resolver.Resolve<IClipSettings>();
        clipSettings.Add(box);
        var clipTask = _resolver.Resolve<IClipIntegrationTask>();
        clipTask.Configure(clipSettings, evaluator);

        trajectory ??= integrator.StartIntegration(start, evaluator);
        var wasOutside = (trajectory.Properties & ETrajectoryProperties.OutsideDomain) != 0;
        clipTask.PreIntegration(null!, new[] { trajectory });
        for (var i = previousSteps; i < settings.Steps; i++)
        {
            if (!integrator.DoOneIntegrationStep(trajectory, evaluator, settings, i)) break;
            clipTask.PostIntegrationStep(null!, trajectory);
        }
        if (!wasOutside && (trajectory.Properties & ETrajectoryProperties.OutsideDomain) != 0)
        {
            if (trajectory.Count <= 1)
                throw new InvalidOperationException(
                    $"The seed ({seed[0]:G6}, {seed[1]:G6}, {seed[2]:G6}) is outside the integration bounding box of +/-{BoundingBoxHalfSize:G6}.");
            // Drop the step that left the box, so the streamline ends at the last point inside it.
            trajectory.RemoveAt(trajectory.Count - 1);
            while (trajectory.Count > 1 && !trajectory.Last.HasMarker(Marker.Step))
                trajectory.RemoveAt(trajectory.Count - 1);
        }
        trajectory.FinalizeIntegration(settings.Steps);
        // Only the part of the trajectory after the continuation is tubed. Without new steps there is nothing to add.
        if (trajectory.Count - 1 <= (continuation?.ResumePointIndex ?? 0))
            return new Computed(null, trajectory, continuation, false);
        var extending = continuation != null;
        var mesh = _resolver.Resolve<ITrajectoryToTrimeshConverter>()
            .TrajectoryToTubularTrimesh(trajectory, radius, 2, "Streamline", ref continuation);
        if (mesh == null || (extending && mesh.TriangleCount == 0))
            return new Computed(null, trajectory, continuation, false);
        var result = ConvertMesh(mesh);
        if (result == null)
            return new Computed(CreateCube((float)(2 * radius)), null, null, true);
        return new Computed(result, trajectory, continuation, false);
    }

    private MeshData? ConvertMesh(ITrimesh mesh)
    {
        var positions = mesh.Vertices.SelectMany(p => new[] { (float)p.X, (float)p.Y, (float)p.Z }).ToArray();
        var meshNormals = _resolver.Resolve<ITrimeshPropertyNormalsService>().GetNormals(mesh)
            ?? throw new InvalidOperationException("BoonOrg returned a mesh without normals.");
        var normals = meshNormals.SelectMany(n => new[] { (float)n.X, (float)n.Y, (float)n.Z }).ToArray();
        var indices = mesh.TriangleVertexIndices.Select(i => checked((uint)i)).ToArray();
        if (positions.Length == 0 || normals.Length != positions.Length || indices.Length % 3 != 0 ||
            positions.Any(x => !float.IsFinite(x)) || normals.Any(x => !float.IsFinite(x)) ||
            indices.Any(i => i >= positions.Length / 3))
            return null;
        var min = new[] { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
        var max = new[] { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
        for (var i = 0; i < positions.Length; i++)
        {
            min[i % 3] = Math.Min(min[i % 3], positions[i]);
            max[i % 3] = Math.Max(max[i % 3], positions[i]);
        }
        return new MeshData(positions, normals, indices, min, max);
    }

    private static double GetRadius(IIdentifiableContainer container)
    {
        var radius = GetNumber(container, "TubeRadius", 0.05);
        if (!double.IsFinite(radius) || radius <= 0)
            throw new InvalidOperationException("TubeRadius must be positive and finite.");
        return radius;
    }

    // Axis-aligned cube centered at the origin with flat-shaded faces (4 vertices per face).
    private static MeshData CreateCube(float side)
    {
        var h = side / 2;
        var faceNormals = new[]
        {
            new[] { 1f, 0f, 0f }, new[] { -1f, 0f, 0f },
            new[] { 0f, 1f, 0f }, new[] { 0f, -1f, 0f },
            new[] { 0f, 0f, 1f }, new[] { 0f, 0f, -1f },
        };
        var positions = new List<float>();
        var normals = new List<float>();
        var indices = new List<uint>();
        foreach (var n in faceNormals)
        {
            // Two tangent axes u, v with u x v = n keep the triangles counter-clockwise seen from outside.
            var axis = Array.FindIndex(n, c => c != 0);
            var u = new float[3];
            var v = new float[3];
            u[(axis + 1) % 3] = 1;
            v[(axis + 2) % 3] = 1;
            if (n[axis] < 0) (u, v) = (v, u);
            var baseIndex = (uint)(positions.Count / 3);
            foreach (var (a, b) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
            {
                for (var k = 0; k < 3; k++)
                {
                    positions.Add(h * (n[k] + a * u[k] + b * v[k]));
                    normals.Add(n[k]);
                }
            }
            indices.AddRange(new[] { baseIndex, baseIndex + 1, baseIndex + 2, baseIndex, baseIndex + 2, baseIndex + 3 });
        }
        return new MeshData(positions.ToArray(), normals.ToArray(), indices.ToArray(),
            new[] { -h, -h, -h }, new[] { h, h, h });
    }

    private static double GetNumber(IIdentifiableContainer container, string name, double defaultValue)
    {
        var item = container.FindByName<IIdentifiable>(name);
        if (item == null) return defaultValue;
        if (item is not IExpression expression || !expression.Evaluate(null, container, out var value))
            throw new InvalidOperationException($"Cannot evaluate {name}.");
        return value;
    }

    private sealed record MeshParameters(double Time, double X, double Y, double Z, double StepSize, int Steps, string FileHash);
    private sealed record TrajectoryParameters(double? Time, double X, double Y, double Z, double StepSize, string FileHash);
    // Delta holds new vertices and triangles with indices local to the delta, or is null when nothing was added.
    private sealed record Computed(MeshData? Delta, ITrajectory3D? Trajectory, TubeContinuation? Continuation, bool IsCube);

    // A mesh that only grows: every update appends vertices and triangles and never changes existing ones.
    private sealed class Lineage(ulong id, TrajectoryParameters trajectoryParameters)
    {
        // The tube repeats the 12 vertices of its last ring in every extension.
        private const int RingVertices = 12;

        private readonly Buffer<float> _positions = new();
        private readonly Buffer<float> _normals = new();
        private readonly Buffer<uint> _indices = new();
        private Dictionary<(float, float, float), uint>? _lastRing;
        private float[] _min = [float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity];
        private float[] _max = [float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity];
        private MeshData? _full;

        public ulong Id { get; } = id;
        public TrajectoryParameters TrajectoryParameters { get; } = trajectoryParameters;
        public MeshParameters Parameters { get; set; } = null!;
        public int Steps { get; set; }
        public ITrajectory3D? Trajectory { get; set; }
        public TubeContinuation? Continuation { get; set; }
        // Vertex and triangle counts that a client can hold after any response.
        public HashSet<(uint Vertices, uint Triangles)> Boundaries { get; } = [];
        public int VertexCount => _positions.Count / 3;
        public int TriangleCount => _indices.Count / 3;

        public MeshData GetFull() => _full ??= new MeshData(
            _positions.Slice(0), _normals.Slice(0), _indices.Slice(0), _min, _max);

        public MeshData GetDelta(uint knownVertices, uint knownTriangles) => new(
            _positions.Slice(3 * (int)knownVertices), _normals.Slice(3 * (int)knownVertices),
            _indices.Slice(3 * (int)knownTriangles), _min, _max);

        public void Append(MeshData delta)
        {
            var positions = delta.Positions.Span;
            var normals = delta.Normals.Span;
            var vertexCount = positions.Length / 3;
            var map = new uint[vertexCount];
            var newPositions = new float[positions.Length];
            var newNormals = new float[positions.Length];
            var baseVertex = VertexCount;
            var added = 0;
            for (var v = 0; v < vertexCount; v++)
            {
                // A vertex of the previous last ring is already part of the mesh.
                if (_lastRing != null && _lastRing.TryGetValue((positions[3 * v], positions[3 * v + 1], positions[3 * v + 2]), out var existing))
                {
                    map[v] = existing;
                    continue;
                }
                map[v] = checked((uint)(baseVertex + added));
                positions.Slice(3 * v, 3).CopyTo(newPositions.AsSpan(3 * added));
                normals.Slice(3 * v, 3).CopyTo(newNormals.AsSpan(3 * added));
                added++;
            }
            var indices = delta.Indices.Span;
            var newIndices = new uint[indices.Length];
            for (var i = 0; i < indices.Length; i++)
                newIndices[i] = map[indices[i]];
            _positions.Append(newPositions.AsSpan(0, 3 * added));
            _normals.Append(newNormals.AsSpan(0, 3 * added));
            _indices.Append(newIndices);
            _min = _min.Zip(delta.Min, Math.Min).ToArray();
            _max = _max.Zip(delta.Max, Math.Max).ToArray();
            _full = null;
            UpdateLastRing();
            Boundaries.Add(((uint)VertexCount, (uint)TriangleCount));
        }

        // The last row of 12 quads is (i1, i2, i3), (i3, i2, i4) per quad, where i3 and i4 lie on the last ring.
        private void UpdateLastRing()
        {
            _lastRing = null;
            if (TriangleCount < 2 * RingVertices) return;
            var indices = _indices.Slice(0).Span;
            var positions = _positions.Slice(0).Span;
            var ring = new Dictionary<(float, float, float), uint>();
            for (var triangle = TriangleCount - 2 * RingVertices; triangle < TriangleCount; triangle++)
            {
                var index = indices[3 * triangle + 2];
                ring[(positions[3 * (int)index], positions[3 * (int)index + 1], positions[3 * (int)index + 2])] = index;
            }
            _lastRing = ring;
        }
    }

    private sealed class Buffer<T>
    {
        private T[] _items = [];

        public int Count { get; private set; }

        public void Append(ReadOnlySpan<T> values)
        {
            if (Count + values.Length > _items.Length)
            {
                // Earlier slices keep pointing at the old array, which stays valid.
                var larger = new T[Math.Max(Count + values.Length, _items.Length * 2)];
                _items.AsSpan(0, Count).CopyTo(larger);
                _items = larger;
            }
            values.CopyTo(_items.AsSpan(Count));
            Count += values.Length;
        }

        public ReadOnlyMemory<T> Slice(int start) => _items.AsMemory(start, Count - start);
    }
}

internal sealed record MeshData(ReadOnlyMemory<float> Positions, ReadOnlyMemory<float> Normals,
    ReadOnlyMemory<uint> Indices, float[] Min, float[] Max);

internal sealed record CollectionMaterial(string Name, float[] Values);
internal sealed record CollectionMesh(string Name, MeshData Mesh, CollectionMaterial? Material);
internal sealed class CollectionNotFoundException(string name)
    : Exception($"Triangle mesh collection '{name}' was not found.");

// BaseVertexCount and BaseTriangleCount are what the client keeps; Mesh holds the new vertices and triangles
// (all of them when Replace is set) and the bounds of the complete mesh.
internal sealed record MeshResult(ulong MeshId, bool Replace, uint BaseVertexCount, uint BaseTriangleCount, MeshData Mesh);
