"""Blender background entry point. Invoked by blender_prop.py, never by the player."""
import json
from pathlib import Path
import sys

import bpy

sys.path.insert(0, str(Path(__file__).resolve().parent))
import make_rack


def seed(destination):
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.unit_settings.system = 'METRIC'
    colors = {}
    for name, rgb in make_rack.PALETTE.items():
        spec = make_rack.material(name, rgb)['pbrMetallicRoughness']
        mat = bpy.data.materials.new(name)
        if not mat.node_tree:
            mat.use_nodes = True
        node = mat.node_tree.nodes.get('Principled BSDF')
        node.inputs['Base Color'].default_value = mat.diffuse_color = spec['baseColorFactor']
        node.inputs['Metallic'].default_value = mat.metallic = spec['metallicFactor']
        node.inputs['Roughness'].default_value = mat.roughness = spec['roughnessFactor']
        colors[name] = mat
    for level in range(2):
        collection = bpy.data.collections.new(f'LOD{level}')
        scene.collection.children.link(collection)
        for tier in range(3):
            name = f'tier.{tier}.LOD{level}'
            parts = make_rack.rack(tier, level == 1).parts
            vertices, faces, slots, uv = [], [], [], []
            mesh = bpy.data.meshes.new(name)
            for slot, (paint, (points, indices)) in enumerate(parts.items()):
                mesh.materials.append(colors[paint])
                # Weld positions within a paint group. UV seams stay on corners.
                lookup = {}
                for start in range(0, len(indices), 3):
                    face = []
                    for i in indices[start:start+3]:
                        x, y, z, _, _, _, u, v = points[i]
                        position = (x, -z, y + make_rack.HEIGHT * tier)
                        if position not in lookup:
                            lookup[position] = len(vertices)
                            vertices.append(position)
                        face.append(lookup[position])
                        uv.extend((u, 1-v))
                    faces.append(face)
                    slots.append(slot)
            mesh.from_pydata(vertices, [], faces)
            mesh.polygons.foreach_set('material_index', slots)
            mesh.uv_layers.new(name='UVMap').uv.foreach_set('vector', uv)
            mesh.update()
            obj = bpy.data.objects.new(name, mesh)
            collection.objects.link(obj)
        collection.hide_viewport = collection.hide_render = level > 0
    bpy.ops.wm.save_as_mainfile(filepath=str(destination), compress=True, check_existing=False)


def export(destination):
    scene = bpy.context.scene
    if len(bpy.data.scenes) != 1 or bpy.data.libraries or scene.unit_settings.scale_length != 1:
        raise ValueError('Expected one self-contained scene with one metre per Blender unit')
    if not scene.objects:
        raise ValueError('Empty prop scene')
    for collection in bpy.data.collections:
        collection.hide_viewport = False
        collection.hide_render = False
    for obj in scene.objects:
        if obj.type != 'MESH' or obj.parent or obj.constraints or obj.animation_data or obj.data.shape_keys:
            raise ValueError(f'{obj.name}: expected a static root mesh without animation or constraints')
        if not obj.data.uv_layers.active:
            raise ValueError(f'{obj.name}: missing UV layer')
        if not obj.material_slots or any(not s.material for s in obj.material_slots):
            raise ValueError(f'{obj.name}: unassigned material')
        if any(m.type in {'ARMATURE', 'NODES'} for m in obj.modifiers):
            raise ValueError(f'{obj.name}: bake the modifier before static export')
        obj.hide_viewport = False
        obj.hide_render = False
    bpy.context.view_layer.update()
    result = bpy.ops.export_scene.gltf(filepath=str(destination), export_format='GLB', export_yup=True,
        export_animations=False, export_skins=False, export_morph=False, export_apply=True,
        export_texcoords=True, export_normals=True, export_cameras=False, export_lights=False,
        export_materials='EXPORT', export_attributes=False, use_selection=False)
    if 'FINISHED' not in result:
        raise ValueError('Blender GLB export failed')
    destination.with_suffix('.json').write_text(json.dumps(dict(
        version=bpy.app.version_string, build=bpy.app.build_hash.decode(),
        objects=sorted(obj.name for obj in scene.objects))), encoding='utf-8')


if __name__ == '__main__':
    command, path = sys.argv[sys.argv.index('--')+1:]
    {'seed': seed, 'export': export}[command](Path(path))
