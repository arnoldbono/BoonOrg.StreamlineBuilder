using Bfcs.Expressions;
using Bfcs.MathObjects;
using Bfcs.MathOperations;
using BoonOrg.Commands;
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
    private readonly Dictionary<string, CachedMesh> _meshes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedTrajectory> _trajectories = new(StringComparer.Ordinal);

    public BoonGeometrySource(string file)
    {
        _file = file;
        _resolver = Resolver.Builder().Build("BFCS");
    }

    public void Validate()
    {
        lock (_lock) Load(0);
    }

    private IIdentifiableContainer Load(double time)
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
        if (container.FindByName<IEVector3D>("VectorField") == null)
            throw new InvalidOperationException("Input must define the vector expression VectorField.");
        return container;
    }

    public MeshData GetBounds(double time, double[] seed)
    {
        lock (_lock)
        {
            var radius = GetRadius(Load(time));
            var min = seed.Select(value => (float)(value - radius)).ToArray();
            var max = seed.Select(value => (float)(value + radius)).ToArray();
            if (min.Any(value => !float.IsFinite(value)) || max.Any(value => !float.IsFinite(value)) ||
                min.Zip(max).Any(pair => pair.First >= pair.Second))
                throw new InvalidOperationException("The seed and TubeRadius cannot be represented as valid bounds.");
            return new MeshData([], [], [], min, max);
        }
    }

    public MeshData GetMesh(string name, double time, double[] seed, double stepSize, int steps)
    {
        lock (_lock)
        {
            var scaledSteps = Math.Max(1, Math.Round(steps * time / 20.0));
            if (!double.IsFinite(scaledSteps) || scaledSteps > int.MaxValue)
                throw new InvalidOperationException("The animated integration step count exceeds the supported range.");
            steps = (int)scaledSteps;
            var fileBytes = File.ReadAllBytes(_file);
            var fileHash = Convert.ToHexString(SHA256.HashData(fileBytes));
            var parameters = new MeshParameters(time, seed[0], seed[1], seed[2], stepSize, steps, fileHash);
            _meshes.TryGetValue(name, out var cached);
            if (cached != null && cached.Parameters == parameters)
                return cached.Mesh;

            var script = Regex.Replace(Encoding.UTF8.GetString(fileBytes), @"(?m)^[ \t]*#[^\r\n]*", "");
            var dependsOnTime = Regex.IsMatch(script, @"\bt\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!dependsOnTime && cached != null && cached.Parameters == parameters with { Time = cached.Parameters.Time })
                return cached.Mesh;
            var trajectoryParameters = new TrajectoryParameters(
                dependsOnTime ? time : null, seed[0], seed[1], seed[2], stepSize, fileHash);
            _trajectories.Remove(name, out var previous);
            if (previous != null && (previous.Parameters != trajectoryParameters || previous.Steps > steps))
                previous = null;
            var (mesh, trajectory) = ComputeMesh(time, seed, stepSize, steps, previous?.Trajectory, previous?.Steps ?? 0);
            if (fileHash == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_file))))
            {
                _meshes[name] = new CachedMesh(parameters, mesh);
                if (trajectory != null)
                    _trajectories[name] = new CachedTrajectory(trajectoryParameters, steps, trajectory);
            }
            else
                _meshes.Remove(name);
            return mesh;
        }
    }

    private (MeshData Mesh, ITrajectory3D? Trajectory) ComputeMesh(
        double time, double[] seed, double stepSize, int steps, ITrajectory3D? trajectory, int previousSteps)
    {
        var container = Load(time);
        var field = container.FindByName<IEVector3D>("VectorField");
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
            return (CreateCube((float)(2 * radius)), null);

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
        var mesh = _resolver.Resolve<ITrajectoryToTrimeshConverter>()
            .TrajectoryToTubularTrimesh(trajectory, radius, 2, "Streamline")
            ?? throw new InvalidOperationException("The streamline did not produce a mesh.");
        var positions = mesh.Vertices.SelectMany(p => new[] { (float)p.X, (float)p.Y, (float)p.Z }).ToArray();
        var meshNormals = _resolver.Resolve<ITrimeshPropertyNormalsService>().GetNormals(mesh)
            ?? throw new InvalidOperationException("BoonOrg returned a mesh without normals.");
        var normals = meshNormals.SelectMany(n => new[] { (float)n.X, (float)n.Y, (float)n.Z }).ToArray();
        var indices = mesh.TriangleVertexIndices.Select(i => checked((uint)i)).ToArray();
        if (positions.Length == 0 || normals.Length != positions.Length || indices.Length % 3 != 0 ||
            positions.Any(x => !float.IsFinite(x)) || normals.Any(x => !float.IsFinite(x)) ||
            indices.Any(i => i >= positions.Length / 3))
            return (CreateCube((float)(2 * radius)), trajectory);
        // $"BoonOrg returned an invalid mesh: {positions.Length} position values, {normals.Length} normal values, {indices.Length} indices, nonfinite positions={positions.Count(x => !float.IsFinite(x))}, nonfinite normals={normals.Count(x => !float.IsFinite(x))}, invalid indices={indices.Count(i => i >= positions.Length / 3)}."
        var min = new[] { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
        var max = new[] { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
        for (var i = 0; i < positions.Length; i++)
        {
            min[i % 3] = Math.Min(min[i % 3], positions[i]);
            max[i % 3] = Math.Max(max[i % 3], positions[i]);
        }
        return (new MeshData(positions, normals, indices, min, max), trajectory);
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
    private sealed record CachedMesh(MeshParameters Parameters, MeshData Mesh);
    private sealed record TrajectoryParameters(double? Time, double X, double Y, double Z, double StepSize, string FileHash);
    private sealed record CachedTrajectory(TrajectoryParameters Parameters, int Steps, ITrajectory3D Trajectory);
}

internal sealed record MeshData(float[] Positions, float[] Normals, uint[] Indices, float[] Min, float[] Max);
