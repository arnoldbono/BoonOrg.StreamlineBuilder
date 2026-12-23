"""Exercise static collections and legacy requests against a real Builder."""

import math
import socket
import struct
import subprocess
import time
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
BUILDER = ROOT / "bin/Debug/net11.0/BoonOrg.StreamlineBuilder.dll"
REQUEST4 = struct.Struct("<IIIIdII3ddIIIQ")
RESPONSE4 = struct.Struct("<IIIIII3f3fQIIII")
ITEM = struct.Struct("<IIIII6f")


def read_exact(sock, length):
    result = bytearray()
    while len(result) < length:
        part = sock.recv(length - len(result))
        if not part:
            raise EOFError("Builder closed the connection")
        result.extend(part)
    return result


class CollectionProtocolTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            cls.port = sock.getsockname()[1]
        cls.builder = subprocess.Popen(
            ["dotnet", str(BUILDER), "--file", str(ROOT / "examples/Horns.i"), "--port", str(cls.port)],
            stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True)
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            if cls.builder.poll() is not None:
                raise RuntimeError(cls.builder.stderr.read())
            try:
                with socket.create_connection(("127.0.0.1", cls.port), timeout=1):
                    return
            except OSError:
                time.sleep(0.1)
        cls.builder.terminate()
        cls.builder.wait(timeout=10)
        raise RuntimeError("Builder did not start")

    @classmethod
    def tearDownClass(cls):
        if cls.builder.poll() is None:
            cls.builder.terminate()
        cls.builder.wait(timeout=10)
        cls.builder.stderr.close()

    def request(self, sock, name, request_type=4, flags=0):
        name_bytes = name.encode()
        integration_step, steps = (0.01, 100) if request_type != 4 else (0.0, 0)
        request = REQUEST4.pack(0x51524C53, 4, request_type, 0, 0.0, len(name_bytes),
                                flags, 0.0, 0.0, 0.0, integration_step, steps, 0, 0, 0)
        sock.sendall(request + name_bytes)
        return RESPONSE4.unpack(read_exact(sock, RESPONSE4.size))

    def test_collection_contains_all_geometry_and_materials(self):
        with socket.create_connection(("127.0.0.1", self.port), timeout=30) as sock:
            header = self.request(sock, "Horn Collection")
            self.assertEqual(header[:6], (0x53524C53, 4, 0, 4, 0, 0))
            count, = struct.unpack("<I", read_exact(sock, 4))
            self.assertEqual(count, 14)
            items = {}
            for _ in range(count):
                name_size, material_size, vertices, triangles, flags, *values = ITEM.unpack(
                    read_exact(sock, ITEM.size))
                name = read_exact(sock, name_size).decode()
                material = read_exact(sock, material_size).decode()
                positions = struct.unpack(f"<{vertices * 3}f", read_exact(sock, vertices * 12))
                normals = struct.unpack(f"<{vertices * 3}f", read_exact(sock, vertices * 12))
                indices = struct.unpack(f"<{triangles * 3}I", read_exact(sock, triangles * 12))
                self.assertEqual(flags, 1)
                self.assertEqual(vertices, 10368)
                self.assertGreater(triangles, 20000)
                self.assertTrue(all(math.isfinite(value) for value in positions + normals))
                self.assertLess(max(indices), vertices)
                items[name] = (material, values)
            self.assertEqual(set(items), {*(f"mesh{i}" for i in range(1, 11)),
                                          *(f"meshs{i}" for i in range(1, 5))})
            self.assertEqual(items["mesh1"][0], "hornmaterial")
            self.assertEqual(items["meshs1"][0], "smallhornmaterial")
            self.assertAlmostEqual(items["mesh1"][1][0], 0.8)
            self.assertAlmostEqual(items["meshs1"][1][1], 0.8)

    def test_errors_leave_the_connection_usable(self):
        with socket.create_connection(("127.0.0.1", self.port), timeout=30) as sock:
            self.assertEqual(self.request(sock, "missing")[2], 4)
            self.assertEqual(self.request(sock, "Horn Collection", flags=1)[2], 1)
            self.assertEqual(self.request(sock, "streamline", request_type=2, flags=1)[2], 3)
            self.assertEqual(self.request(sock, "missing")[2], 4)


if __name__ == "__main__":
    unittest.main()
