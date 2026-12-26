"""Blender background worker. Create or evaluate the editable Depot courier."""
import json
from pathlib import Path
import struct
import sys

import bpy
from mathutils import Matrix, Quaternion, Vector


def xyz(v):
    return Vector((v[0], -v[2], v[1]))


def frame(bone):
    x, y, z, w = bone['rotation']
    return Matrix.Translation(xyz(bone['position'])) @ Quaternion((w,x,-z,y)).to_matrix().to_4x4()


def rig(scene, frames):
    armature = bpy.data.armatures.new('Courier')
    obj = bpy.data.objects.new('Courier', armature)
    scene.collection.objects.link(obj)
    bpy.context.view_layer.objects.active = obj
    obj.show_in_front = True
    armature.display_type = 'STICK'
    bpy.ops.object.mode_set(mode='EDIT')
    for b in frames[0]:
        bone = armature.edit_bones.new(b['name'])
        bone.head = xyz(b['position'])
        bone.tail = bone.head + Vector((0,0,.1))
        if b['parent']:
            parent = armature.edit_bones[b['parent']]
            bone.parent = parent
            if (bone.head - parent.head).length > .01 and b['name'].split('.')[0] in {
                    'Chest', 'Head', 'Shin', 'Boot', 'Sleeve', 'Hand'}:
                parent.tail = bone.head
    bpy.ops.object.mode_set(mode='OBJECT')
    rest = {b.name:b.matrix_local.copy() for b in armature.bones}
    bind = {b['name']:frame(b).inverted() @ rest[b['name']] for b in frames[0]}
    previous = {}
    for tick, sample in enumerate(frames):
        current = {b['name']:frame(b) @ bind[b['name']] for b in sample}
        for b in sample:
            name, parent = b['name'], b['parent']
            bone = obj.pose.bones[name]
            transform = rest[name].inverted()
            if parent:
                transform = transform @ rest[parent] @ current[parent].inverted()
            basis = transform @ current[name]
            bone.rotation_mode = 'QUATERNION'
            q = basis.to_quaternion()
            if name in previous and previous[name].dot(q) < 0:
                q.negate()
            previous[name] = q
            bone.rotation_quaternion = q
            bone.location = basis.to_translation()
            for prop in ('location','rotation_quaternion'):
                bone.keyframe_insert(data_path=prop, frame=1+tick, group=name)
    obj.animation_data.action.name = 'Depot'
    return obj


def body(scene, obj, data, rest):
    def linear(channel):
        c = min(channel, 1)
        return c / 12.92 if c <= .04045 else ((c+.055)/1.055)**2.4

    mesh = bpy.data.meshes.new('Uniform')
    actor = bpy.data.objects.new('Uniform', mesh)
    scene.collection.objects.link(actor)
    actor.parent = obj
    modifier = actor.modifiers.new('Skeleton', 'ARMATURE')
    modifier.object = obj
    groups = {b.name:actor.vertex_groups.new(name=b.name) for b in obj.data.bones}
    joints = {b['name']:xyz(b['position']) for b in rest}
    points, faces, normals, slots, owners = [], [], [], [], []
    palette, lookup = {}, {}
    labels = {g['start']:g['joint'] for g in data['groups']}
    vertices = data['vertices']
    for i in range(0,len(vertices),3):
        if i in labels:
            name = labels[i]
        triangle = vertices[i:i+3]
        a, b, c = [xyz(v) for v in triangle]
        normal = (b-a).cross(c-a)
        if normal.length < 1e-9:
            continue
        if normal.dot(xyz(triangle[0][3:6])) < 0:
            triangle.reverse()
        indices = []
        for v in triangle:
            key = (name, *v[:3])
            if key not in lookup:
                lookup[key] = len(points)
                points.append(xyz(v))
                owners.append(name)
            indices.append(lookup[key])
            normals.append(xyz(v[3:6]))
        faces.append(indices)
        color = tuple(triangle[0][6:])
        if color not in palette:
            material = bpy.data.materials.new('Uniform %02d' % len(palette))
            if not material.node_tree:
                material.use_nodes = True
            shader = material.node_tree.nodes.get('Principled BSDF')
            rgba = (*(linear(x) for x in color),1)
            shader.inputs['Base Color'].default_value = material.diffuse_color = rgba
            shader.inputs['Roughness'].default_value = material.roughness = .68
            palette[color] = len(mesh.materials)
            mesh.materials.append(material)
        slots.append(palette[color])
    mesh.from_pydata(points,[],faces)
    mesh.update()
    for polygon, slot in zip(mesh.polygons,slots):
        polygon.use_smooth = True
        polygon.material_index = slot
    mesh.normals_split_custom_set(normals)
    mixed = 0
    for i, (name,p) in enumerate(zip(owners,points)):
        # Soften the fabric across the elbow. Glove contact and boot soles remain rigid.
        if name.startswith('Sleeve.') and (p-joints[name]).length < .095:
            groups[name].add([i], .72, 'REPLACE')
            groups['Arm.'+name[-1]].add([i], .28, 'REPLACE')
            mixed += 1
        else:
            groups[name].add([i], 1, 'REPLACE')
    if not mixed:
        raise ValueError('missing elbow weights')


def seed(path):
    data = json.loads(path.with_name('actor.json').read_bytes())
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.unit_settings.system = 'METRIC'
    scene.frame_start = 1
    scene.frame_end = len(data['frames'])
    scene.render.fps = data['fps']
    obj = rig(scene,data['frames'])
    body(scene,obj,data['body'],data['frames'][0])
    scene.frame_set(1)
    bpy.ops.wm.save_as_mainfile(filepath=str(path), compress=True, check_existing=False)


def export(path):
    scene = bpy.context.scene
    if scene.frame_start != 1 or scene.frame_end != 35 or scene.render.fps/scene.render.fps_base != 20:
        raise ValueError('Depot expects frames 1..35 at 20 fps')
    scene.frame_set(1)
    actor = scene.objects['Uniform']
    armature = scene.objects['Courier']
    result = bpy.ops.export_scene.gltf(
        filepath=str(path), export_format='GLB', export_yup=True, export_animations=True,
        export_animation_mode='ACTIVE_ACTIONS', export_anim_slide_to_zero=True, export_frame_range=True, export_force_sampling=True,
        export_skins=True, export_morph=False, export_apply=False, export_texcoords=False,
        export_normals=True, export_cameras=False, export_lights=False, export_materials='EXPORT',
        export_attributes=False, use_selection=False)
    if 'FINISHED' not in result:
        raise ValueError('Blender GLB export failed')
    # Evaluate the modifier independently. The packer and managed player never read these positions.
    with path.with_suffix('.reference').open('wb') as output:
        output.write(struct.pack('<II',scene.frame_end,len(actor.data.vertices)))
        for tick in range(scene.frame_start,scene.frame_end+1):
            scene.frame_set(tick)
            graph = bpy.context.evaluated_depsgraph_get()
            mesh = actor.evaluated_get(graph)
            if len(mesh.data.vertices) != len(actor.data.vertices):
                raise ValueError('animated topology is unsupported')
            for v in mesh.data.vertices:
                x,y,z = mesh.matrix_world @ v.co
                output.write(struct.pack('<3f',x,z,-y))
    path.with_suffix('.json').write_text(json.dumps(dict(
        blender=bpy.app.version_string, joints=len(armature.data.bones), frames=scene.frame_end,
        mixed=sum(len(v.groups)>1 for v in actor.data.vertices))), encoding='utf-8')


if __name__ == '__main__':
    command, destination = sys.argv[sys.argv.index('--')+1:]
    {'seed':seed,'export':export}[command](Path(destination))
