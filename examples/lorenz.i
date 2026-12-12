# The builder supplies t in seconds and uses the Blender object's origin as the seed.
var: sigma = 10;
var: rho = 28;
var: beta = 8 / 3;
var: VectorField = [sigma (y - x), x (rho - z) - y, x y - beta z];
var: TubeRadius = 0.025;
var: Adaptive = 1;
var: Accuracy = 0.000001;
