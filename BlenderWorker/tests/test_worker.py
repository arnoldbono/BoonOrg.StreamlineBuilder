"""Protocol and process-boundary tests; build BlenderWorker before running."""

import json
import os
from pathlib import Path
import shutil
import socket
import struct
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
WORKER = ROOT / "bin" / "Debug" / "net11.0" / "BlenderWorker.dll"
DOTNET = shutil.which("dotnet")


def read_exactly(stream, count):
    data = bytearray()
    while len(data) < count:
        part = stream.recv(count - len(data))
        if not part:
            raise EOFError("unexpected disconnect")
        data.extend(part)
    return bytes(data)


def read_message(stream):
    length = struct.unpack("<i", read_exactly(stream, 4))[0]
    return json.loads(read_exactly(stream, length))


def send_message(stream, message):
    data = json.dumps(message).encode("utf-8")
    packet = struct.pack("<i", len(data)) + data
    for offset in range(0, len(packet), 3):
        stream.sendall(packet[offset:offset + 3])


def listening_socket():
    listener = socket.socket()
    listener.bind(("127.0.0.1", 0))
    listener.listen()
    listener.settimeout(20)
    return listener


@unittest.skipUnless(DOTNET and WORKER.exists(), "build the worker and install dotnet first")
class WorkerTests(unittest.TestCase):
    def setUp(self):
        self.tempdir = tempfile.TemporaryDirectory(prefix="blender-worker-test-")
        self.addCleanup(self.tempdir.cleanup)
        self.server = listening_socket()
        self.addCleanup(self.server.close)
        builder_port_socket = listening_socket()
        self.builder_port = builder_port_socket.getsockname()[1]
        builder_port_socket.close()
        self.process = None
        self.connection = None
        self.addCleanup(self.stop_worker)

    def start_worker(self, builder=DOTNET):
        environment = os.environ.copy()
        environment.update(TMP=self.tempdir.name, TEMP=self.tempdir.name, TMPDIR=self.tempdir.name)
        self.process = subprocess.Popen(
            [DOTNET, str(WORKER), "--server", "127.0.0.1",
             "--port", str(self.server.getsockname()[1]), "--name", "test",
             "--blender", DOTNET, "--builder", str(builder),
             "--builder-port", str(self.builder_port)],
            cwd=ROOT, env=environment, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
        )
        self.connection, _ = self.server.accept()
        self.connection.settimeout(20)
        self.assertEqual(read_message(self.connection),
                         {"type": "hello", "name": "test", "supportsRenderSettings": True,
                          "supportsStartTime": True})

    def stop_worker(self):
        if self.connection is not None:
            self.connection.close()
        if self.process is not None:
            try:
                self.process.wait(timeout=20)
            except subprocess.TimeoutExpired:
                self.process.kill()
                self.process.wait()
                self.fail("worker did not exit")
            self.process.stderr.close()
        self.assertEqual(list(Path(self.tempdir.name).glob(".blender-worker-*")), [])

    def job(self, **overrides):
        message = {"type": "job", "jobId": "id", "startFrame": 1, "endFrame": 1,
                   "sceneBytes": 1, "scriptBytes": 1}
        message.update(overrides)
        send_message(self.connection, message)

    def test_invalid_framing_is_rejected(self):
        for length in (0, -1, 65537):
            with self.subTest(length=length):
                self.start_worker()
                self.connection.sendall(struct.pack("<i", length))
                error = read_message(self.connection)
                self.assertEqual(error["type"], "error")
                self.assertIn("Invalid message length", error["message"])
                self.stop_worker()
                self.process = None
                self.connection = None

    def test_invalid_job_is_rejected(self):
        self.start_worker()
        self.job(startFrame=2, endFrame=1)
        self.assertEqual(read_message(self.connection)["type"], "error")

    def test_incomplete_or_invalid_render_settings_are_rejected(self):
        for settings in ({"width": 1920}, {"width": 1920, "height": 2160, "hdr": False}):
            with self.subTest(settings=settings):
                self.start_worker()
                self.job(**settings)
                error = read_message(self.connection)
                self.assertEqual(error["type"], "error")
                self.assertIn("Render settings" if "height" not in settings else "Resolution", error["message"])
                self.stop_worker()
                self.process = None
                self.connection = None

    def test_invalid_start_time_is_rejected(self):
        for start_time in (-1, 1e100):
            with self.subTest(start_time=start_time):
                self.start_worker()
                self.job(startTimeSeconds=start_time)
                error = read_message(self.connection)
                self.assertEqual(error["type"], "error")
                self.assertIn("Start time must be", error["message"])
                self.stop_worker()
                self.process = None
                self.connection = None

    def test_extensionless_builder_is_accepted(self):
        builder = Path(self.tempdir.name) / "builder"
        builder.touch()
        self.start_worker(builder)
        self.job(startFrame=2, endFrame=1)
        self.assertEqual(read_message(self.connection)["type"], "error")

    def test_truncated_raw_payload_is_rejected(self):
        self.start_worker()
        self.job(sceneBytes=3)
        self.connection.sendall(b"x")
        self.connection.shutdown(socket.SHUT_WR)
        error = read_message(self.connection)
        self.assertEqual(error["type"], "error")
        self.assertIn("Unexpected end", error["message"])

    def test_occupied_builder_port_is_not_used_or_terminated(self):
        occupied = listening_socket()
        self.addCleanup(occupied.close)
        self.builder_port = occupied.getsockname()[1]
        self.start_worker()
        self.job()
        self.connection.sendall(b"xy")
        error = read_message(self.connection)
        self.assertEqual(error["type"], "error")
        self.assertIn("unavailable", error["message"])
        with socket.create_connection(("127.0.0.1", self.builder_port), timeout=5):
            pass

    def test_builder_early_exit_is_reported(self):
        self.start_worker()
        self.job()
        self.connection.sendall(b"xy")
        error = read_message(self.connection)
        self.assertEqual(error["type"], "error")
        self.assertIn("exited before listening", error["message"])


if __name__ == "__main__":
    unittest.main()
