"""Exercise the worker's refresh checks with a simulated Blender handler."""

import os
import sys
import types
import unittest
from pathlib import Path
from unittest.mock import Mock, mock_open, patch


SCRIPT = Path(__file__).resolve().parents[1] / "render_worker.py"
CODE = compile(SCRIPT.read_bytes(), str(SCRIPT), "exec")


class RenderWorkerTests(unittest.TestCase):
    def run_script(self, enabled, results, devices=None, preferences=None,
                   width=3840, height=2160, image_format="exr", signature=None,
                   start_time=0, first=1, last=1, collection_name="", legacy_collection=""):
        plugin = types.ModuleType("streamline_plugin")
        plugin.bl_info = {"name": "Streamline Plugin"}
        plugin.refresh = Mock(side_effect=results)
        obj = types.SimpleNamespace(type="MESH", streamline=types.SimpleNamespace(enabled=enabled))
        scene = types.SimpleNamespace(
            objects=[obj], streamline=types.SimpleNamespace(status="test status", collection_name=collection_name),
            render=types.SimpleNamespace(image_settings=types.SimpleNamespace()),
            cycles=types.SimpleNamespace(device="CPU"), frame_set=Mock(),
        )
        if legacy_collection:
            del scene.streamline.collection_name
            scene.streamline.get = lambda name, default: legacy_collection if name == "collection_name" else default
        if devices is None:
            devices = [types.SimpleNamespace(name="GPU", type="OPTIX", use=False)]
        if preferences is None:
            preferences = types.SimpleNamespace(
                compute_device_type="NONE", devices=devices, refresh_devices=Mock())

        def render_pre(current_scene, depsgraph=None):
            plugin.refresh(current_scene)

        plugin._on_render_pre = render_pre
        handlers = [render_pre]

        def render(**kwargs):
            handlers[0](scene)
            return {"FINISHED"}

        bpy = types.ModuleType("bpy")
        bpy.context = types.SimpleNamespace(
            scene=scene, preferences=types.SimpleNamespace(
                addons={"cycles": types.SimpleNamespace(preferences=preferences)}))
        bpy.app = types.SimpleNamespace(handlers=types.SimpleNamespace(render_pre=handlers))
        bpy.ops = types.SimpleNamespace(
            wm=types.SimpleNamespace(open_mainfile=Mock()),
            render=types.SimpleNamespace(render=render),
        )
        addon_utils = types.ModuleType("addon_utils")
        addon_utils.modules = lambda **kwargs: [plugin]
        addon_utils.check = lambda name: (True, True)
        modules = {"bpy": bpy, "addon_utils": addon_utils, plugin.__name__: plugin}
        if signature is None:
            signature = b"\x76\x2f\x31\x01" if image_format == "exr" else b"\x89PNG\r\n\x1a\n"
        try:
            with patch.dict(sys.modules, modules), \
                 patch.object(sys, "argv", ["blender", "--", "scene", "output", "48750", str(first), str(last),
                                            str(width), str(height), image_format, str(start_time)]), \
                 patch("builtins.open", mock_open(read_data=signature)) as opened:
                exec(CODE, {"__name__": "__main__"})
        finally:
            self.assertEqual(handlers, [render_pre])
        self.assertEqual(opened.call_args.args[0], os.path.join("output", f"frame-{last:08d}.{image_format}"))
        return plugin, scene

    def test_start_time_applies_to_each_batch_without_shifting_scene_frames(self):
        for first in (1, 11):
            with self.subTest(first=first):
                plugin, scene = self.run_script(True, [True, True], start_time=55.25, first=first, last=first)
                self.assertEqual(scene.streamline.time_offset, 55.25)
                self.assertEqual(scene.frame_start, 1)
                scene.frame_set.assert_called_once_with(first)
                self.assertEqual(plugin.refresh.call_count, 2)

    def test_invalid_start_time_is_rejected(self):
        for start_time in (-1, float("inf"), float("nan"), 1e100):
            with self.subTest(start_time=start_time):
                with self.assertRaisesRegex(RuntimeError, "Start time must be"):
                    self.run_script(False, [False], start_time=start_time)

    def test_render_settings_control_resolution_and_format(self):
        for width, height in ((1920, 1080), (3840, 2160)):
            for image_format in ("exr", "png"):
                with self.subTest(width=width, image_format=image_format):
                    _, scene = self.run_script(False, [False], width=width, height=height, image_format=image_format)
                    self.assertEqual((scene.render.resolution_x, scene.render.resolution_y), (width, height))
                    self.assertEqual(scene.render.resolution_percentage, 100)
                    self.assertEqual(scene.render.image_settings.file_format,
                                     "OPEN_EXR" if image_format == "exr" else "PNG")
                    self.assertEqual(scene.render.image_settings.color_depth, "16" if image_format == "exr" else "8")

    def test_wrong_output_signature_fails(self):
        with self.assertRaisesRegex(RuntimeError, "not a valid PNG"):
            self.run_script(False, [False], image_format="png", signature=b"\x76\x2f\x31\x01")

    def test_unsupported_resolution_is_rejected(self):
        with self.assertRaisesRegex(RuntimeError, "Unsupported resolution"):
            self.run_script(False, [False], width=1280, height=720)

    def test_selects_gpu_and_disables_cpu_and_other_backends(self):
        devices = [
            types.SimpleNamespace(name="CPU", type="CPU", use=True),
            types.SimpleNamespace(name="CUDA GPU", type="CUDA", use=True),
            types.SimpleNamespace(name="OptiX GPU", type="OPTIX", use=False),
        ]
        _, scene = self.run_script(False, [False], devices)
        self.assertEqual(scene.cycles.device, "GPU")
        self.assertEqual([device.use for device in devices], [False, False, True])

    def test_tries_next_backend_if_first_has_no_matching_gpu(self):
        devices = [types.SimpleNamespace(name="CUDA GPU", type="CUDA", use=False)]
        _, scene = self.run_script(False, [False], devices)
        self.assertEqual(scene.cycles.device, "GPU")
        self.assertTrue(devices[0].use)

    def test_no_gpu_fails_instead_of_rendering_on_cpu(self):
        devices = [types.SimpleNamespace(name="CPU", type="CPU", use=True)]
        with self.assertRaisesRegex(RuntimeError, "No supported Cycles GPU"):
            self.run_script(False, [False], devices)

    def test_unsupported_backends_are_skipped(self):
        class Preferences:
            devices = [types.SimpleNamespace(name="Metal GPU", type="METAL", use=False)]
            refresh_devices = Mock()

            @property
            def compute_device_type(self):
                return "METAL"

            @compute_device_type.setter
            def compute_device_type(self, value):
                if value != "METAL":
                    raise TypeError("unsupported")

        preferences = Preferences()
        _, scene = self.run_script(False, [False], preferences=preferences)
        self.assertEqual(scene.cycles.device, "GPU")
        self.assertTrue(preferences.devices[0].use)

    def test_false_refresh_without_streamlines_is_not_failure(self):
        plugin, scene = self.run_script(False, [False])
        self.assertEqual(plugin.refresh.call_count, 1)
        self.assertEqual(scene.render.engine, "CYCLES")

    def test_false_initial_refresh_fails(self):
        with self.assertRaisesRegex(RuntimeError, "Streamline refresh failed"):
            self.run_script(True, [False])

    def test_false_render_pre_refresh_fails(self):
        with self.assertRaisesRegex(RuntimeError, "render_pre refresh failed"):
            self.run_script(True, [True, False])

    def test_collection_only_scene_refreshes_before_render(self):
        plugin, _ = self.run_script(False, [True, True], collection_name="Horn Collection")
        self.assertEqual(plugin.refresh.call_count, 2)

    def test_collection_refresh_failure_stops_render(self):
        with self.assertRaisesRegex(RuntimeError, "Streamline refresh failed"):
            self.run_script(False, [False], collection_name="Horn Collection")

    def test_collection_requires_a_compatible_plugin(self):
        with self.assertRaisesRegex(RuntimeError, "does not support static collections"):
            self.run_script(False, [], legacy_collection="Horn Collection")


if __name__ == "__main__":
    unittest.main()
