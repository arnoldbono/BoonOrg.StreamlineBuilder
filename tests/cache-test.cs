using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

var assembly = Assembly.LoadFrom(args[0]);
var type = assembly.GetType("BoonOrg.StreamlineBuilder.BoonGeometrySource", true)!;
var script = args[1];
File.Copy(args[2], script, true);
var source = Activator.CreateInstance(type, script)!;
var getMesh = type.GetMethod("GetMesh")!;
var getBounds = type.GetMethod("GetBounds")!;
var seed = new double[] { 1, 0, 0 };
object Mesh(string name, double time = 0, double[]? point = null, double step = 0.01, int steps = 40) =>
    getMesh.Invoke(source, new object[] { name, time, point ?? seed, step, steps })!;
void Check(bool result, string description)
{
    if (!result) throw new Exception(description);
    Console.WriteLine("PASS " + description);
}
File.WriteAllText(script, """
    var: VectorField = [-y, x, 1];
    call: AddHorn(name = horn, radius1 = 0, radius2 = 1.15, center = [0, 0, 0], angle1 = 85, angle2 = 90, height = 2);
    call: HornToTrimesh(horn = horn, name = mesh, n = 8, m = 16, reverseNormals = false);
    call: AddTrimeshCollection(name = "Horn Collection", trimesh = [mesh]);
    """);
type.GetMethod("Validate")!.Invoke(source, null);
Console.WriteLine("PASS Horn collection commands are available");
File.Copy(args[2], script, true);
var first = Mesh("a");
getBounds.Invoke(source, new object[] { 0d, seed });
Check(ReferenceEquals(first, Mesh("a")), "unchanged request and design bounds reuse mesh");
var other = Mesh("b");
Check(!ReferenceEquals(first, other) && ReferenceEquals(first, Mesh("a")), "names cache independently");
var timed = Mesh("a", time: 1);
Check(!ReferenceEquals(first, timed) && ReferenceEquals(timed, Mesh("a", time: 1)), "time invalidates cache");
var stepped = Mesh("a", time: 1, step: 0.02);
Check(!ReferenceEquals(timed, stepped), "step size invalidates cache");
var counted = Mesh("a", time: 1, step: 0.02, steps: 20);
Check(!ReferenceEquals(stepped, counted), "step count invalidates cache");
var seeded = Mesh("a", time: 1, point: new double[] { 2, 0, 0 }, step: 0.02, steps: 20);
Check(!ReferenceEquals(counted, seeded), "seed invalidates cache");
File.WriteAllText(script, File.ReadAllText(script).Replace("TubeRadius = 0.05", "TubeRadius = 0.1"));
Check(!ReferenceEquals(seeded, Mesh("a", time: 1, point: new double[] { 2, 0, 0 }, step: 0.02, steps: 20)),
    "input file changes invalidate cache");

object? Trajectory(string name)
{
    var cache = (IDictionary)type.GetField("_lineages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(source)!;
    var entry = cache[name];
    return entry?.GetType().GetProperty("Trajectory")!.GetValue(entry);
}
Array Values(object mesh, string name)
{
    var value = mesh.GetType().GetProperty(name)!.GetValue(mesh)!;
    return value as Array ?? (Array)value.GetType().GetMethod("ToArray", Type.EmptyTypes)!.Invoke(value, null)!;
}
void SameMesh(object actual, object expected, string description)
{
    foreach (var name in new[] { "Positions", "Normals", "Indices", "Min", "Max" })
        Check(Values(actual, name).Cast<object>().SequenceEqual(Values(expected, name).Cast<object>()), $"{description}: {name}");
}
object FreshMesh(string name, double time, double[] point, double step, int steps)
{
    return Mesh(name + Guid.NewGuid().ToString("N"), time, point, step, steps);
}

File.WriteAllText(script, "# t in a comment must not prevent reuse\nvar: VectorField = [-y, x, 1];\nvar: Adaptive = 1;\nvar: TubeRadius = 0.05;\n");
var staticMesh = Mesh("static", time: 4, steps: 100);
var shortTrajectory = Trajectory("static");
Check(shortTrajectory != null, "static trajectory was cached");
Check(ReferenceEquals(staticMesh, Mesh("static", time: 4.01, steps: 100)), "unchanged animated step count reuses static mesh");
var extended = Mesh("static", time: 8, steps: 100);
Check(ReferenceEquals(shortTrajectory, Trajectory("static")), "later frame extends the same trajectory");
SameMesh(extended, FreshMesh("fresh", 8, seed, 0.01, 100), "extended adaptive trajectory matches fresh integration");
var rewind = Mesh("static", time: 2, steps: 100);
Check(!ReferenceEquals(shortTrajectory, Trajectory("static")), "rewind starts a new trajectory");
SameMesh(rewind, FreshMesh("fresh", 2, seed, 0.01, 100), "rewound trajectory matches fresh integration");
var beforeStepChange = Trajectory("static");
Mesh("static", time: 4, step: 0.02, steps: 100);
Check(!ReferenceEquals(beforeStepChange, Trajectory("static")), "step size change replaces trajectory");
var beforeSeedChange = Trajectory("static");
Mesh("static", time: 4, point: new double[] { 2, 0, 0 }, step: 0.02, steps: 100);
Check(!ReferenceEquals(beforeSeedChange, Trajectory("static")), "seed change replaces trajectory");

var beforeFileChange = Trajectory("static");
File.WriteAllText(script, "var: speed = t + 1;\nvar: VectorField = [-y, x, speed];\nvar: Adaptive = 0;\nvar: TubeRadius = 0.05;\n");
Mesh("static", time: 4, point: new double[] { 2, 0, 0 }, step: 0.02, steps: 100);
Check(!ReferenceEquals(beforeFileChange, Trajectory("static")), "input file change replaces trajectory");
Mesh("animated", time: 4, steps: 100);
var timedTrajectory = Trajectory("animated");
var animated = Mesh("animated", time: 8, steps: 100);
Check(!ReferenceEquals(timedTrajectory, Trajectory("animated")), "time-dependent field replaces trajectory");
SameMesh(animated, FreshMesh("fresh", 8, seed, 0.01, 100), "time-dependent trajectory matches fresh integration");

File.WriteAllText(script, "var: VectorField = [x, y + 1, 1];\nvar: Adaptive = 0;\nvar: TubeRadius = 0.05;\n");
var nearBoundary = new double[] { 498, 0, 0 };
Mesh("clipped", time: 4, point: nearBoundary, step: 0.001, steps: 100);
var clippedTrajectory = Trajectory("clipped");
Check(clippedTrajectory != null &&
      clippedTrajectory.GetType().GetProperty("Properties")!.GetValue(clippedTrajectory)!.ToString()!.Contains("OutsideDomain"),
    "trajectory reached the clipping boundary");
var clipped = Mesh("clipped", time: 8, point: nearBoundary, step: 0.001, steps: 100);
Check(ReferenceEquals(clippedTrajectory, Trajectory("clipped")), "clipped trajectory remains cached");
SameMesh(clipped, FreshMesh("fresh", 8, nearBoundary, 0.001, 100), "clipped trajectory stays intact on extension");

// A client that applies every delta must end up with exactly the mesh a fresh integration produces.
File.WriteAllText(script, "var: VectorField = [-y, x, 1];\nvar: Adaptive = 1;\nvar: TubeRadius = 0.05;\n");
var getDelta = type.GetMethod("GetMeshDelta")!;
T Prop<T>(object target, string property) => (T)target.GetType().GetProperty(property)!.GetValue(target)!;
object Delta(double time, ulong id, int vertices, int triangles) =>
    getDelta.Invoke(source, new object[] { "client", time, seed, 0.01, 100, id, (uint)vertices, (uint)triangles })!;
ulong heldId = 0;
var positions = new List<float>();
var normals = new List<float>();
var indices = new List<uint>();
var replaced = new List<bool>();
foreach (var time in new[] { 2.0, 4, 4, 6, 10, 10.5, 3, 12 })
{
    var result = Delta(time, heldId, positions.Count / 3, indices.Count / 3);
    var mesh = Prop<object>(result, "Mesh");
    var replace = Prop<bool>(result, "Replace");
    replaced.Add(replace);
    if (replace)
    {
        Check(Prop<uint>(result, "BaseVertexCount") == 0 && Prop<uint>(result, "BaseTriangleCount") == 0, $"t={time}: replace holds nothing");
        positions.Clear(); normals.Clear(); indices.Clear();
    }
    else
        Check(Prop<ulong>(result, "MeshId") == heldId && Prop<uint>(result, "BaseVertexCount") == positions.Count / 3 &&
              Prop<uint>(result, "BaseTriangleCount") == indices.Count / 3, $"t={time}: delta continues the held mesh");
    positions.AddRange((float[])Values(mesh, "Positions"));
    normals.AddRange((float[])Values(mesh, "Normals"));
    indices.AddRange((uint[])Values(mesh, "Indices"));
    heldId = Prop<ulong>(result, "MeshId");
    var fresh = FreshMesh("fresh", time, seed, 0.01, 100);
    Check(positions.SequenceEqual((float[])Values(fresh, "Positions")) && normals.SequenceEqual((float[])Values(fresh, "Normals")) &&
          indices.SequenceEqual((uint[])Values(fresh, "Indices")), $"t={time}: client mesh equals a fresh mesh");
    Check(Values(mesh, "Min").Cast<float>().SequenceEqual((float[])Values(fresh, "Min")) &&
          Values(mesh, "Max").Cast<float>().SequenceEqual((float[])Values(fresh, "Max")), $"t={time}: bounds describe the complete mesh");
}
Check(replaced.SequenceEqual(new[] { true, false, false, false, false, false, true, false }),
    "only the first request and the rewind replace the mesh");
Check(Prop<bool>(Delta(12, heldId + 1, positions.Count / 3, indices.Count / 3), "Replace"), "unknown mesh id replaces the mesh");
Check(Prop<bool>(Delta(12, heldId, positions.Count / 3 - 1, indices.Count / 3), "Replace"), "unreported counts replace the mesh");
