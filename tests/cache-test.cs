using System;
using System.IO;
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
