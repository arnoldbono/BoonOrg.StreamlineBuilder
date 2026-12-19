"""Exercise the worker's refresh checks with a simulated Blender handler."""

import sys
import types
import unittest
from pathlib import Path
from unittest.mock import Mock, mock_open, patch


SCRIPT = Path(__file__).resolve().parents[1] / "render_worker.py"
CODE = compile(SCRIPT.read_bytes(), str(SCRIPT), "exec")


class RenderWorkerTests(unittest.TestCase):
    def run_script(self, enabled, results):
        plugin = types.ModuleType("streamline_plugin")
        plugin.bl_info = {"name": "Streamline Plugin"}
        plugin.refresh = Mock(side_effect=results)
        obj = types.SimpleNamespace(type="MESH", streamline=types.SimpleNamespace(enabled=enabled))
        scene = types.SimpleNamespace(
            objects=[obj], streamline=types.SimpleNamespace(status="test status"),
            render=types.SimpleNamespace(image_settings=types.SimpleNamespace()), frame_set=Mock(),
        )

        def render_pre(current_scene, depsgraph=None):
            plugin.refresh(current_scene)

        plugin._on_render_pre = render_pre
        handlers = [render_pre]

        def render(**kwargs):
            handlers[0](scene)
            return {"FINISHED"}

        bpy = types.ModuleType("bpy")
        bpy.context = types.SimpleNamespace(scene=scene)
        bpy.app = types.SimpleNamespace(handlers=types.SimpleNamespace(render_pre=handlers))
        bpy.ops = types.SimpleNamespace(
            wm=types.SimpleNamespace(open_mainfile=Mock()),
            render=types.SimpleNamespace(render=render),
        )
        addon_utils = types.ModuleType("addon_utils")
        addon_utils.modules = lambda **kwargs: [plugin]
        addon_utils.check = lambda name: (True, True)
        modules = {"bpy": bpy, "addon_utils": addon_utils, plugin.__name__: plugin}
        try:
            with patch.dict(sys.modules, modules), \
                 patch.object(sys, "argv", ["blender", "--", "scene", "output", "48750", "1", "1"]), \
                 patch("builtins.open", mock_open(read_data=b"\x76\x2f\x31\x01")):
                exec(CODE, {"__name__": "__main__"})
        finally:
            self.assertEqual(handlers, [render_pre])
        return plugin, scene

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


if __name__ == "__main__":
    unittest.main()
