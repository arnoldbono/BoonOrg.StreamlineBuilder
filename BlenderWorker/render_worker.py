"""Worker-owned Blender entry point; all inputs are passed as data after --."""

import math
import os
import sys
import traceback

import addon_utils
import bpy


def load_plugin():
    candidates = [
        module for module in addon_utils.modules(refresh=True)
        if module.__name__.split(".")[-1] == "streamline_plugin"
        or module.bl_info.get("name") == "Streamline Plugin"
    ]
    if not candidates:
        raise RuntimeError("The installed Streamline Plugin add-on was not found")
    enabled = [module for module in candidates if addon_utils.check(module.__name__)[1]]
    if len(enabled) > 1 or (not enabled and len(candidates) != 1):
        raise RuntimeError("Multiple Streamline Plugin add-ons found; enable only the intended one")
    name = (enabled or candidates)[0].__name__
    plugin = sys.modules.get(name) if enabled else addon_utils.enable(name, default_set=False)
    if plugin is None or not hasattr(plugin, "refresh"):
        raise RuntimeError(f"Could not enable Streamline Plugin {name}")
    return plugin


def enable_gpu(scene):
    preferences = bpy.context.preferences.addons["cycles"].preferences
    for backend in ("OPTIX", "CUDA", "HIP", "ONEAPI", "METAL"):
        try:
            preferences.compute_device_type = backend
        except TypeError:
            continue
        try:
            preferences.refresh_devices()
        except RuntimeError as error:
            print(f"Cycles {backend} device discovery failed: {error}", file=sys.stderr, flush=True)
            continue
        devices = [device for device in preferences.devices if device.type == backend]
        if devices:
            for device in preferences.devices:
                device.use = device.type == backend
            scene.cycles.device = "GPU"
            print(f"Cycles GPU rendering with {backend}: {', '.join(device.name for device in devices)}", flush=True)
            return
    raise RuntimeError("No supported Cycles GPU found. Check the GPU driver and Blender's GPU support.")


def main():
    try:
        separator = sys.argv.index("--")
        scene_path, output, port, first, last, width, height, image_format, start_time = sys.argv[separator + 1:]
        port, first, last = int(port), int(first), int(last)
        width, height = int(width), int(height)
        start_time = float(start_time)
    except (ValueError, IndexError) as error:
        raise RuntimeError("Expected scene, output, builder port, frame range, resolution, image format and start time") from error
    if (width, height) not in ((1920, 1080), (3840, 2160)) or image_format not in ("exr", "png"):
        raise RuntimeError("Unsupported resolution or image format")
    if not math.isfinite(start_time) or not 0 <= start_time <= float.fromhex("0x1.fffffep+127"):
        raise RuntimeError("Start time must be a non-negative finite number within Blender's float range")

    plugin = load_plugin()
    bpy.ops.wm.open_mainfile(filepath=scene_path)
    scene = bpy.context.scene
    settings = scene.streamline
    stored_collection = settings.get("collection_name", "") if hasattr(settings, "get") else ""
    if stored_collection and not hasattr(settings, "collection_name"):
        raise RuntimeError("The installed Streamline Plugin does not support static collections")
    settings.port = port
    settings.mode = "GEOMETRY"
    settings.final_on_render = False
    settings.auto_update = False
    settings.time_offset = start_time
    scene.frame_start = 1
    scene.render.fps = 24
    scene.render.fps_base = 1.0
    scene.render.resolution_x = width
    scene.render.resolution_y = height
    scene.render.resolution_percentage = 100
    scene.render.engine = "CYCLES"
    enable_gpu(scene)
    scene.render.image_settings.file_format = "OPEN_EXR" if image_format == "exr" else "PNG"
    scene.render.image_settings.color_mode = "RGBA"
    scene.render.image_settings.color_depth = "16" if image_format == "exr" else "8"
    scene.render.use_file_extension = True

    handler = plugin._on_render_pre
    handlers = bpy.app.handlers.render_pre
    if handler not in handlers:
        raise RuntimeError("Streamline Plugin render_pre handler is not installed")
    calls = []

    def has_geometry(current_scene):
        return (bool(getattr(current_scene.streamline, "collection_name", "").strip())
                or any(obj.type == "MESH" and obj.streamline.enabled for obj in current_scene.objects))

    def checked_render_pre(*args):
        original_refresh = plugin.refresh
        refresh_calls = []

        def checked_refresh(*refresh_args, **refresh_kwargs):
            try:
                result = original_refresh(*refresh_args, **refresh_kwargs)
                refresh_calls.append(bool(result) or not has_geometry(refresh_args[0]))
                return result
            except BaseException:
                refresh_calls.append(False)
                raise

        try:
            plugin.refresh = checked_refresh
            handler(*args)
            calls.append(bool(refresh_calls) and all(refresh_calls))
        except BaseException:
            calls.append(False)
            traceback.print_exc()
        finally:
            plugin.refresh = original_refresh

    handlers[handlers.index(handler)] = checked_render_pre
    try:
        for frame in range(first, last + 1):
            scene.frame_set(frame)
            if has_geometry(scene) and not plugin.refresh(scene):
                raise RuntimeError(f"Streamline refresh failed for frame {frame}: {settings.status}")
            calls.clear()
            path = os.path.join(output, f"frame-{frame:08d}.{image_format}")
            scene.render.filepath = path
            result = bpy.ops.render.render(write_still=True)
            if result != {"FINISHED"}:
                raise RuntimeError(f"Render failed for frame {frame}: {result}")
            if not calls or not all(calls):
                raise RuntimeError(f"Streamline render_pre refresh failed for frame {frame}: {settings.status}")
            with open(path, "rb") as rendered:
                signature = b"\x76\x2f\x31\x01" if image_format == "exr" else b"\x89PNG\r\n\x1a\n"
                if rendered.read(len(signature)) != signature:
                    raise RuntimeError(f"Frame {frame} is not a valid {image_format.upper()} file")
            print(f"Worker completed frame {frame}", flush=True)
    finally:
        if checked_render_pre in handlers:
            handlers[handlers.index(checked_render_pre)] = handler


try:
    main()
except Exception as error:
    print(f"WORKER_RENDER_ERROR: {error}", file=sys.stderr, flush=True)
    raise
