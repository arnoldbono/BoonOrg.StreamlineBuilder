using System;
using System.Collections;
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
    var cache = (IDictionary)type.GetField("_trajectories", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(source)!;
    var entry = cache[name];
    return entry?.GetType().GetProperty("Trajectory")!.GetValue(entry);
}
void SameMesh(object actual, object expected, string description)
{
    var meshType = actual.GetType();
    foreach (var name in new[] { "Positions", "Normals", "Indices", "Min", "Max" })
    {
        var a = (Array)meshType.GetProperty(name)!.GetValue(actual)!;
        var b = (Array)meshType.GetProperty(name)!.GetValue(expected)!;
        Check(a.Cast<object>().SequenceEqual(b.Cast<object>()), $"{description}: {name}");
    }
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
