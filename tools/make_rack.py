"""Editable source for Depot's original three-bay steel rack. No external files."""
import argparse
import itertools
import math
from pathlib import Path
import struct
import sys

from assets import canonical, cross, pack, publish, sub


HEIGHT = .58
PALETTE = {
    "Gunmetal": 0x223C51, "Steel": 0x43677E, "Galvanized": 0x95AEBA,
    "Tangerine": 0xF08739, "Safety": 0xFFD05D, "Rubber": 0x132A39,
    "Paper": 0xFFF2D3, "Cardboard": 0xCB894C, "Kraft": 0xE2B572,
    "Tape": 0xFFE0A1, "Ocean": 0x137E92, "Lagoon": 0x37B1B6, "Slate": 0x557298,
}


def xyz(axis, value):
    p = [0., 0., 0.]
    p[axis] = value
    return p


class Bay:
    """Each face has its own normals and local rectangular UV coordinates."""
    def __init__(self, coarse):
        self.coarse = coarse
        self.parts = {}

    def box(self, paint, center, size, bevel=0, angle=0):
        verts, indices = self.parts.setdefault(paint, ([], []))
        radius = [v/2 for v in size]
        bevel = 0 if self.coarse else min(bevel, min(radius)*.95)
        edge = [r-bevel for r in radius]
        sn, cs = math.sin(angle), math.cos(angle)

        def rotate(p):
            x,y,z = p
            return x, y*cs-z*sn, z*cs+y*sn

        def face(points, normal):
            a,b,c = points[:3]
            actual = cross(sub(b,a), sub(c,a))
            if sum(x*y for x,y in zip(actual, normal)) < 0:
                points.reverse()
            first = len(verts)
            n = rotate([v/math.hypot(*normal) for v in normal])
            for corner, uv in zip(points, ((0,0), (1,0), (1,1), (0,1))):
                p = [round(x+y, 7) for x,y in zip(center, rotate(corner))]
                verts.append((*p, *n, *uv))
            indices.extend((first, first+1, first+2))
            if len(points) == 4:
                indices.extend((first, first+2, first+3))

        signs = (-1,1)
        for axis in range(3):
            a, b = (axis+1)%3, (axis+2)%3
            for s in signs:
                corners = []
                for i,j in ((-1,-1),(1,-1),(1,1),(-1,1)):
                    p = xyz(axis,s*radius[axis])
                    p[a], p[b] = i*edge[a], j*edge[b]
                    corners.append(p)
                face(corners, xyz(axis,s))
            if bevel:
                for i,j in itertools.product(signs, repeat=2):
                    corners = []
                    for side,outer in ((-1,a), (1,a), (1,b), (-1,b)):
                        p = xyz(axis,side*edge[axis])
                        p[a], p[b] = i*edge[a], j*edge[b]
                        p[outer] += (i if outer == a else j)*bevel
                        corners.append(p)
                    n = [0,0,0]
                    n[a], n[b] = i,j
                    face(corners, n)
        if bevel:
            for n in itertools.product(signs, repeat=3):
                corners = []
                for outer in range(3):
                    p = [d*s for d,s in zip(edge,n)]
                    p[outer] += n[outer]*bevel
                    corners.append(p)
                face(corners,n)


def rack(tier, coarse):
    bay = Bay(coarse)
    box = bay.box
    # Twin folded rails, protected corners and corner shoes. Every bay can stand alone.
    box("Rubber",(0,.015,0),(.96,.03,.96),.004)
    box("Gunmetal",(0,.06,0),(.952,.08,.936),.018)
    for sign in (-1,1):
        box("Tangerine",(0,.078,.462*sign),(.934,.083,.032),.007)
        for side in (-1,1):
            x,z = side*.432,sign*.431
            box("Steel",(x,.325,z),(.075,.45,.076),.009)
            if not coarse:
                box("Safety",(x,.155,z),(.089,.12,.089),.008)
                box("Gunmetal",(x,.51,z),(.084,.047,.085))
                box("Galvanized",(x,.268,z+.039*sign),(.03,.033,.01))
        if not coarse:
            box("Steel",(.432*sign,.322,0),(.03,.051,.886),.005,angle=.412*sign)
            # Pick label and short barcode on the front and back beam.
            box("Paper",(-.105,.075,.479*sign),(.23,.05,.001))
            for i,width in enumerate((.018,.01,.006,.02,.008)):
                box("Rubber",(-.165+.025*i,.075,.4797*sign), (width,.031,.0004))
    # Side rails and a thin folded cap create a neat silhouette when tiers are stacked.
    for sign in (-1,1):
        box("Steel",(.433*sign,.552,0),(.071,.056,.893))
        box("Gunmetal",(0,.553,.435*sign),(.795,.054,.058))
    if tier == 1:
        for side in (-1,1):
            x = .19*side
            h = .32 if side == 1 else .403
            box("Cardboard" if side == 1 else "Kraft",(x,.10+h/2,.017),(.337,h,.704),.009)
            box("Tape",(x,.102+h/2,.017),(.064,h+.004,.71))
            if not coarse:
                box("Paper",(x+.084,.24,.373),(.078,.06,.008))
                box("Rubber",(x+.083,.245,.379),(.055,.014,.006))
    else:
        # Latching tote. Its lid and handles remain legible on the overview camera.
        color = "Ocean" if tier == 0 else "Slate"
        top = "Lagoon" if tier == 0 else "Steel"
        box(color,(0,.276,0),(.708,.352,.734),.029)
        box("Gunmetal",(0,.454,0),(.753,.066,.77),.015)
        box(top,(0,.498,0),(.733,.028,.744),.011)
        if not coarse:
            box(color,(0,.515,0),(.606,.012,.567))
            for sign in (-1,1):
                box("Rubber",(0,.339,sign*.372),(.29,.067,.016),.005)
                box("Paper",(.209,.211,sign*.372),(.126,.082,.009))
                box("Safety",(-.277,.43,sign*.388),(.069,.129,.017),.006)
                for x in (-.242,-.161,.161,.242):
                    box(top,(x,.522,.171*sign),(.032,.015,.227))
    return bay


def material(name, rgb):
    def linear(channel):
        v = channel/255
        return round(v/12.92 if v <= .04045 else ((v+.055)/1.055)**2.4,8)
    base = [linear((rgb>>shift)&255) for shift in (16,8,0)]
    return dict(name=name, pbrMetallicRoughness=dict(baseColorFactor=[*base,1],
                metallicFactor=.25 if name in ("Steel","Galvanized") else 0, roughnessFactor=.72))


def source():
    buf = bytearray()
    views, accessors, meshes, nodes = [], [], [], []

    def add_view(payload, target, **extra):
        buf.extend(bytes(-len(buf)%4))
        views.append(dict(buffer=0, byteOffset=len(buf), byteLength=len(payload), target=target, **extra))
        buf.extend(payload)
        return len(views)-1

    def accessor(view, count, component, shape, offset=0, **extra):
        accessors.append(dict(bufferView=view, count=count, componentType=component, type=shape,
                              byteOffset=offset, **extra))
        return len(accessors)-1

    for level in range(2):
        for tier in range(3):
            primitives = []
            for paint,(points,indices) in rack(tier,level==1).parts.items():
                raw = b"".join(struct.pack("<8f", *row) for row in points)
                v = add_view(raw,34962,byteStride=32)
                xyz_columns = list(zip(*struct.iter_unpack("<8f",raw)))[:3]
                p = accessor(v,len(points),5126,"VEC3",min=list(map(min,xyz_columns)),max=list(map(max,xyz_columns)))
                n = accessor(v,len(points),5126,"VEC3",12)
                uv = accessor(v,len(points),5126,"VEC2",24)
                index = add_view(struct.pack(f"<{len(indices)}H", *indices),34963)
                primitives.append(dict(attributes=dict(POSITION=p,NORMAL=n,TEXCOORD_0=uv),
                                       material=list(PALETTE).index(paint),
                                       indices=accessor(index,len(indices),5123,"SCALAR")))
            node = dict(mesh=len(meshes),name=f"tier.{tier}",translation=[0,HEIGHT*tier,0])
            if level == 0:
                node["extensions"] = {"MSFT_lod":{"ids":[tier+3]}}
            nodes.append(node)
            meshes.append(dict(name=f"Rack.{tier}.LOD{level}",primitives=primitives))
    data = dict(asset=dict(version="2.0",generator="Forge Depot / tools/make_rack.py"),
                scene=0, scenes=[dict(nodes=[0,1,2])], nodes=nodes, meshes=meshes,
                extensionsUsed=["MSFT_lod"], buffers=[dict(byteLength=len(buf))],
                bufferViews=views, accessors=accessors,
                materials=[material(name,color) for name,color in PALETTE.items()])
    def chunk(tag, payload, pad):
        payload += pad*(-len(payload)%4)
        return struct.pack("<I4s",len(payload),tag)+payload
    chunks = chunk(b"JSON",canonical(data).rstrip(),b" ") + chunk(b"BIN\0",bytes(buf),b"\0")
    return struct.pack("<4sII",b"glTF",2,len(chunks)+12)+chunks


def make(project):
    project = project.resolve()
    models = project/"models"
    models.mkdir(parents=True,exist_ok=True)
    if not models.resolve().is_relative_to(project):
        raise ValueError("models outside project")
    options = dict(expected_size=[.96,1.74,.96], tolerance=.001, pivot="base_center",
                   collisions=[dict(id="rack",min=[-.48,0,-.48],max=[.48,1.74,.48])],
                   interaction_points=[dict(id="left",position=[-1,0,0]),
                                       dict(id="right",position=[1,0,0])])
    publish(models/"rack.glb", source())
    publish(models/"rack.glb.forge.json", canonical(options))
    return pack(project, Path("models/rack.glb"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project",type=Path,required=True)
    sys.stdout.buffer.write(canonical(make(parser.parse_args().project)))
