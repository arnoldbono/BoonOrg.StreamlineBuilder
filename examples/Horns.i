# Several horns

call: AddHorn(name = horn1, radius1 = 0, radius2 = 1.15, center = [0.0, 0.0, 0.0], angle1 = 85, angle2 = 90, height = 2.0);
call: HornToTrimesh(horn = horn1, name = mesh1, n = 72, m = 144, reverseNormals = false);

call: AddMaterial(name = hornMaterial, red = 0.8, green = 0.2, blue = 0.2, roughness = 0.5, metallic = 0.0);
call: SetTrimeshMaterial(trimesh = mesh1, material = hornMaterial);

call: CopyTrimesh(trimesh = mesh1, copy = mesh2);
call: RotateTrimesh(trimesh = mesh2, center = [0.0, 0.0, 0.0], angleX = 60);

call: CopyTrimesh(trimesh = mesh2, copy = mesh3);
call: RotateTrimesh(trimesh = mesh3, center = [0.0, 0.0, 0.0], angleX = 60);

call: CopyTrimesh(trimesh = mesh3, copy = mesh4);
call: RotateTrimesh(trimesh = mesh4, center = [0.0, 0.0, 0.0], angleX = 60);

call: CopyTrimesh(trimesh = mesh4, copy = mesh5);
call: RotateTrimesh(trimesh = mesh5, center = [0.0, 0.0, 0.0], angleX = 60);

call: CopyTrimesh(trimesh = mesh5, copy = mesh6);
call: RotateTrimesh(trimesh = mesh6, center = [0.0, 0.0, 0.0], angleX = 60);

call: CopyTrimesh(trimesh = mesh1, copy = mesh7);
call: RotateTrimesh(trimesh = mesh7, center = [0.0, 0.0, 0.0], angleY = 60);

call: CopyTrimesh(trimesh = mesh7, copy = mesh8);
call: RotateTrimesh(trimesh = mesh8, center = [0.0, 0.0, 0.0], angleY = 60);

call: CopyTrimesh(trimesh = mesh8, copy = mesh9);
call: RotateTrimesh(trimesh = mesh9, center = [0.0, 0.0, 0.0], angleY = 120);

call: CopyTrimesh(trimesh = mesh9, copy = mesh10);
call: RotateTrimesh(trimesh = mesh10, center = [0.0, 0.0, 0.0], angleY = 60);

call: AddHorn(name = horn2, radius1 = 0, radius2 = 0.9, center = [0.0, 0.0, 0.0], angle1 = 85, angle2 = 90, height = 2.2);
call: HornToTrimesh(horn = horn2, name = meshs1, n = 72, m = 144, reverseNormals = false);

call: AddMaterial(name = smallHornMaterial, red = 0.2, green = 0.8, blue = 0.2, roughness = 0.5, metallic = 0.0);
call: SetTrimeshMaterial(trimesh = meshs1, material = smallHornMaterial);

call: RotateTrimesh(trimesh = meshs1, center = [0.0, 0.0, 0.0], angleX = 90);
call: RotateTrimesh(trimesh = meshs1, center = [0.0, 0.0, 0.0], angleZ = 45);

call: CopyTrimesh(trimesh = meshs1, copy = meshs2);
call: RotateTrimesh(trimesh = meshs2, center = [0.0, 0.0, 0.0], angleZ = 90);

call: CopyTrimesh(trimesh = meshs2, copy = meshs3);
call: RotateTrimesh(trimesh = meshs3, center = [0.0, 0.0, 0.0], angleZ = 90);

call: CopyTrimesh(trimesh = meshs3, copy = meshs4);
call: RotateTrimesh(trimesh = meshs4, center = [0.0, 0.0, 0.0], angleZ = 90);

call: AddTrimeshCollection(name = "Horn Collection", trimesh = [mesh1, mesh2, mesh3, mesh4, mesh5, mesh6, mesh7, mesh8, mesh9, mesh10, meshs1, meshs2, meshs3, meshs4]);

