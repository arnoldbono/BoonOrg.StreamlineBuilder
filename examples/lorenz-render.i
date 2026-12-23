# Render-time configuration for named Blender streamline objects.
# Match Blender object names to the BoonOrg trajectory names below.
# The trajectory points are the integration seeds.
# Adaptive, Accuracy and TubeRadius are resolved from the matched BoonOrg object
# at render time; they are intentionally not global variables in this file.

var: sigma = 10;
var: rho   = 28;
var: beta  = 8 / 3;
var: VectorField = \
	[ sigma (y - x), \
	    x (rho - z) - y, \
	   x y - beta z ];

call: InitializeTrajectoryFromPoint(point = [0.1, 0.1, 1.0], rhs = VectorField, trajectory = Trajectory1);
call: InitializeTrajectoryFromPoint(point = [-0.1, -0.1, 1.0], rhs = VectorField, trajectory = Trajectory2);
