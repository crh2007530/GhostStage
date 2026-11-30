"""Run through Blender's --background --python interface with a new .blend output."""

import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory

import bpy


def build_and_reopen(output):
    if output.suffix.lower() != ".blend" or output.exists() or not output.parent.is_dir():
        raise ValueError("Use a new .blend file in an existing output directory.")
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.mesh.primitive_cube_add(size=2, location=(1, 2, 3))
    cube = bpy.context.object
    cube.name = "GhostStage verification mesh"
    material = bpy.data.materials.new("GhostStage verification material")
    material.diffuse_color = (0.125, 0.5, 0.75, 1.0)
    cube.data.materials.append(material)
    cube.keyframe_insert(data_path="location", frame=1)
    cube.location.z = 6
    cube.keyframe_insert(data_path="location", frame=24)
    with TemporaryDirectory(prefix=".ghoststage-", dir=output.parent) as directory:
        pending = Path(directory) / output.name
        bpy.ops.wm.save_as_mainfile(filepath=str(pending))
        evidence = verify(pending)
        pending.rename(output)
    print(json.dumps({"output": str(output), **evidence}))


def verify(path):
    bpy.ops.wm.open_mainfile(filepath=str(path), load_ui=False, use_scripts=False)
    cube = bpy.data.objects["GhostStage verification mesh"]
    color = list(cube.data.materials[0].diffuse_color)
    positions = []
    for frame in (1, 24):
        bpy.context.scene.frame_set(frame)
        positions.append(list(cube.location))
    if len(cube.data.vertices) != 8 or positions != [[1, 2, 3], [1, 2, 6]] or color != [0.125, 0.5, 0.75, 1.0]:
        raise RuntimeError("Saved Blender scene did not match the mesh, animation, and material.")
    return {"blender": bpy.app.version_string, "vertices": len(cube.data.vertices),
            "positions": positions, "color": color}


if __name__ == "__main__":
    build_and_reopen(Path(sys.argv[sys.argv.index("--") + 1]).resolve())
