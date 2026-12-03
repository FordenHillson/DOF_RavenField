#!/usr/bin/env python3
"""
Offline Real Weapon Model Analyzer for Ravenfield (.rfc UnityFS bundles).
Extracts actual Transform hierarchies, Mesh Z-extents, Optic/Reticle/PiP materials & render queues,
and Weapon configuration data across diverse weapon types to calibrate MW2019 DoF accurately.
"""

import json
import math
import os
import sys
import UnityPy


SAMPLE_BUNDLES = [
    ("MW19_M4", r"C:\Program Files (x86)\Steam\steamapps\workshop\content\636480\2889991867\19m4 (2).rfc"),
    ("MW19_AK105", r"C:\Program Files (x86)\Steam\steamapps\workshop\content\636480\2895020284\19ak105 (2).rfc"),
    ("AK12_Kilav", r"C:\Program Files (x86)\Steam\steamapps\workshop\content\636480\3425456853\ak12 pack by kilav.rfc"),
    ("Glock43X", r"C:\Program Files (x86)\Steam\steamapps\workshop\content\636480\2833843792\glock 43 x a.rfc"),
    ("M1911_Remake", r"C:\Program Files (x86)\Steam\steamapps\workshop\content\636480\1998082602\[ww2 collection] 1911 remake full.rfc"),
    ("Kar98_Pack", r"C:\Program Files (x86)\Steam\steamapps\workshop\content\636480\2738347634\[ww2 collection] kar98 mauser pack remake.rfc"),
    ("WW2_SMGs", r"C:\Program Files (x86)\Steam\steamapps\workshop\content\636480\1418651185\ww2 american smgs.rfc"),
    ("WW2_Shotguns", r"C:\Program Files (x86)\Steam\steamapps\workshop\content\636480\1418651185\ww2 american shotguns.rfc"),
]


def mat4_mul(a, b):
    out = [[0.0] * 4 for _ in range(4)]
    for i in range(4):
        for j in range(4):
            out[i][j] = sum(a[i][k] * b[k][j] for k in range(4))
    return out


def mat4_trs(pos, rot, scl):
    x, y, z, w = rot
    xx, yy, zz = x * x, y * y, z * z
    xy, xz, yz = x * y, x * z, y * z
    wx, wy, wz = w * x, w * y, w * z
    sx, sy, sz = scl
    return [
        [(1.0 - 2.0 * (yy + zz)) * sx, (2.0 * (xy - wz)) * sy, (2.0 * (xz + wy)) * sz, pos[0]],
        [(2.0 * (xy + wz)) * sx, (1.0 - 2.0 * (xx + zz)) * sy, (2.0 * (yz - wx)) * sz, pos[1]],
        [(2.0 * (xz - wy)) * sx, (2.0 * (yz + wx)) * sy, (1.0 - 2.0 * (xx + yy)) * sz, pos[2]],
        [0.0, 0.0, 0.0, 1.0],
    ]


def mat4_transform_point(m, p):
    return (
        m[0][0] * p[0] + m[0][1] * p[1] + m[0][2] * p[2] + m[0][3],
        m[1][0] * p[0] + m[1][1] * p[1] + m[1][2] * p[2] + m[1][3],
        m[2][0] * p[0] + m[2][1] * p[1] + m[2][2] * p[2] + m[2][3],
    )


def get_pptr_id(pptr):
    if pptr is None:
        return 0
    if hasattr(pptr, "path_id"):
        return pptr.path_id
    if isinstance(pptr, dict):
        return pptr.get("m_PathID", 0)
    return 0


def read_vec3(v, default=(0.0, 0.0, 0.0)):
    if v is None:
        return default
    if isinstance(v, dict):
        return (float(v.get("x", 0.0)), float(v.get("y", 0.0)), float(v.get("z", 0.0)))
    return (float(getattr(v, "x", 0.0)), float(getattr(v, "y", 0.0)), float(getattr(v, "z", 0.0)))


def read_quat(q):
    if q is None:
        return (0.0, 0.0, 0.0, 1.0)
    if isinstance(q, dict):
        return (float(q.get("x", 0.0)), float(q.get("y", 0.0)), float(q.get("z", 0.0)), float(q.get("w", 1.0)))
    return (float(getattr(q, "x", 0.0)), float(getattr(q, "y", 0.0)), float(getattr(q, "z", 0.0)), float(getattr(q, "w", 1.0)))


def analyze_bundle(tag, path):
    if not os.path.exists(path):
        return {"tag": tag, "error": f"Not found: {path}"}

    env = UnityPy.load(path)
    objs = {}
    gos = {}
    transforms = {}
    meshes = {}
    materials = {}
    shaders = {}
    cameras = []
    mesh_renderers = {}
    skinned_renderers = {}
    mesh_filters = {}

    for obj in env.objects:
        objs[obj.path_id] = obj
        tname = obj.type.name
        try:
            if tname == "GameObject":
                gos[obj.path_id] = obj.read_typetree()
            elif tname == "Transform":
                transforms[obj.path_id] = obj.read_typetree()
            elif tname == "Mesh":
                meshes[obj.path_id] = obj.read_typetree()
            elif tname == "Material":
                materials[obj.path_id] = obj.read_typetree()
            elif tname == "Shader":
                data = obj.read()
                shaders[obj.path_id] = getattr(data, "m_Name", None) or getattr(data, "name", "UnknownShader")
            elif tname == "Camera":
                cameras.append((obj.path_id, obj.read_typetree()))
            elif tname == "MeshRenderer":
                mesh_renderers[obj.path_id] = obj.read_typetree()
            elif tname == "SkinnedMeshRenderer":
                skinned_renderers[obj.path_id] = obj.read_typetree()
            elif tname == "MeshFilter":
                mesh_filters[obj.path_id] = obj.read_typetree()
        except Exception:
            pass

    # Map GameObject -> components
    go_to_tr = {}
    tr_to_go = {}
    go_to_mr = {}
    go_to_smr = {}
    go_to_mf = {}
    go_to_cam = {}

    for tr_id, tr in transforms.items():
        go_id = get_pptr_id(tr.get("m_GameObject"))
        go_to_tr[go_id] = tr_id
        tr_to_go[tr_id] = go_id

    for cid, c in mesh_renderers.items():
        go_to_mr[get_pptr_id(c.get("m_GameObject"))] = c
    for cid, c in skinned_renderers.items():
        go_to_smr[get_pptr_id(c.get("m_GameObject"))] = c
    for cid, c in mesh_filters.items():
        go_to_mf[get_pptr_id(c.get("m_GameObject"))] = c
    for cid, c in cameras:
        go_to_cam[get_pptr_id(c.get("m_GameObject"))] = c

    # Find root transforms (weapon prefabs)
    roots = [tr_id for tr_id, tr in transforms.items() if get_pptr_id(tr.get("m_Father")) == 0]

    mat_summary = []
    interesting_keywords = ("reticle", "holo", "reddot", "dot", "sight", "lens", "scope", "glass", "pip", "optic", "glow", "illum", "laser", "nvg", "tritium")
    for mid, m in materials.items():
        mname = m.get("m_Name", "")
        rq = m.get("m_CustomRenderQueue", -1)
        sh_id = get_pptr_id(m.get("m_Shader"))
        sh_name = shaders.get(sh_id, f"ext:{sh_id}")
        props = m.get("m_SavedProperties", {})
        tex_names = []
        for entry in props.get("m_TexEnvs", []):
            if isinstance(entry, (list, tuple)) and len(entry) >= 1:
                tex_names.append(entry[0])
            elif isinstance(entry, dict):
                tex_names.append(entry.get("first", ""))
        lower = (mname + " " + sh_name).lower()
        if rq >= 2400 or any(k in lower for k in interesting_keywords):
            mat_summary.append({
                "name": mname,
                "renderQueue": rq,
                "shader": sh_name,
                "texProps": tex_names[:6],
            })

    # Compute world matrix relative to each root prefab
    def build_subtree(tr_id, parent_mat):
        tr = transforms.get(tr_id)
        if not tr:
            return []
        go_id = tr_to_go.get(tr_id, 0)
        go = gos.get(go_id, {})
        name = go.get("m_Name", f"GO_{go_id}")
        pos = read_vec3(tr.get("m_LocalPosition"))
        rot = read_quat(tr.get("m_LocalRotation"))
        scl = read_vec3(tr.get("m_LocalScale"), (1.0, 1.0, 1.0))
        local_m = mat4_trs(pos, rot, scl)
        world_m = mat4_mul(parent_mat, local_m)
        wpos = (world_m[0][3], world_m[1][3], world_m[2][3])

        nodes = [{
            "go_id": go_id,
            "name": name,
            "active": go.get("m_IsActive", True),
            "pos": tuple(round(x, 4) for x in wpos),
            "mat": world_m,
        }]
        for ch in tr.get("m_Children", []):
            cid = get_pptr_id(ch)
            if cid in transforms:
                nodes.extend(build_subtree(cid, world_m))
        return nodes

    ident = [[1, 0, 0, 0], [0, 1, 0, 0], [0, 0, 1, 0], [0, 0, 0, 1]]
    prefab_reports = []

    for r_id in roots:
        nodes = build_subtree(r_id, ident)
        if len(nodes) < 3:
            continue
        root_name = nodes[0]["name"]
        # Filter to prefabs that have renderers or cameras
        gun_min_z, gun_max_z = 1e9, -1e9
        gun_min_y, gun_max_y = 1e9, -1e9
        arm_min_z, arm_max_z = 1e9, -1e9
        part_hits = []
        cam_hits = []
        renderer_count = 0

        for n in nodes:
            gid = n["go_id"]
            lname = n["name"].lower()

            if gid in go_to_cam:
                c = go_to_cam[gid]
                cam_hits.append({
                    "name": n["name"],
                    "pos": n["pos"],
                    "fov": round(float(c.get("field of view", 0.0)), 2),
                    "near": round(float(c.get("near clip plane", 0.0)), 4),
                    "far": round(float(c.get("far clip plane", 0.0)), 2),
                    "hasRT": get_pptr_id(c.get("m_TargetTexture")) != 0,
                })

            if any(k in lname for k in ("muzzle", "sight", "front", "rear", "optic", "holo", "reddot", "dot", "reticle", "scope", "lens", "pip", "aim", "suppressor", "barrel", "receiver", "stock")):
                part_hits.append({"name": n["name"], "pos": n["pos"], "active": n["active"]})

            mesh_id = 0
            is_skinned = False
            shadow_mode = None
            mat_rqs = []
            if gid in go_to_smr:
                smr = go_to_smr[gid]
                mesh_id = get_pptr_id(smr.get("m_Mesh"))
                is_skinned = True
                shadow_mode = smr.get("m_CastShadows", None)
                for mp in smr.get("m_Materials", []):
                    md = materials.get(get_pptr_id(mp))
                    if md:
                        mat_rqs.append((md.get("m_Name", ""), md.get("m_CustomRenderQueue", -1)))
            elif gid in go_to_mr and gid in go_to_mf:
                mr = go_to_mr[gid]
                mf = go_to_mf[gid]
                mesh_id = get_pptr_id(mf.get("m_Mesh"))
                shadow_mode = mr.get("m_CastShadows", None)
                for mp in mr.get("m_Materials", []):
                    md = materials.get(get_pptr_id(mp))
                    if md:
                        mat_rqs.append((md.get("m_Name", ""), md.get("m_CustomRenderQueue", -1)))

            if mesh_id in meshes:
                renderer_count += 1
                mdata = meshes[mesh_id]
                aabb = mdata.get("m_LocalAABB", {})
                ctr = read_vec3(aabb.get("m_Center"))
                ext = read_vec3(aabb.get("m_Extent"))
                is_arm = ("arm" in lname or "hand" in lname or "sleeve" in lname or "glove" in lname)
                for sx in (-1, 1):
                    for sy in (-1, 1):
                        for sz in (-1, 1):
                            pt = (ctr[0] + sx * ext[0], ctr[1] + sy * ext[1], ctr[2] + sz * ext[2])
                            wp = mat4_transform_point(n["mat"], pt)
                            if is_arm:
                                arm_min_z = min(arm_min_z, wp[2])
                                arm_max_z = max(arm_max_z, wp[2])
                            else:
                                gun_min_z = min(gun_min_z, wp[2])
                                gun_max_z = max(gun_max_z, wp[2])
                                gun_min_y = min(gun_min_y, wp[1])
                                gun_max_y = max(gun_max_y, wp[1])

        if renderer_count > 0:
            prefab_reports.append({
                "root": root_name,
                "nodeCount": len(nodes),
                "rendererCount": renderer_count,
                "gunZ": [round(gun_min_z, 3), round(gun_max_z, 3), round(gun_max_z - gun_min_z, 3)] if gun_min_z < 1e8 else None,
                "armZ": [round(arm_min_z, 3), round(arm_max_z, 3)] if arm_min_z < 1e8 else None,
                "cameras": cam_hits,
                "keyParts": part_hits[:18],
            })

    return {
        "tag": tag,
        "file": os.path.basename(path),
        "prefabCount": len(prefab_reports),
        "prefabs": prefab_reports[:6],
        "specialMaterials": mat_summary[:18],
    }


def main():
    results = []
    for tag, path in SAMPLE_BUNDLES:
        print(f"Analyzing {tag}...", file=sys.stderr)
        results.append(analyze_bundle(tag, path))
    out_path = os.path.join(os.path.dirname(__file__), "..", "weapon_analysis_report.json")
    with open(out_path, "w", encoding="utf-8") as f:
        json.dump(results, f, indent=2)
    print(f"Wrote {out_path}")
    for r in results:
        print(f"\n=== {r['tag']} ({r.get('file','')}) | prefabs={r.get('prefabCount',0)} ===")
        for p in r.get("prefabs", [])[:3]:
            print(f"  Prefab '{p['root']}': renderers={p['rendererCount']} gunZ={p['gunZ']} armZ={p['armZ']} cams={len(p['cameras'])}")
            for c in p["cameras"]:
                print(f"    CAM: {c}")
            for kp in p["keyParts"][:8]:
                print(f"    PART: {kp['name']} pos={kp['pos']} active={kp['active']}")
        for m in r.get("specialMaterials", [])[:6]:
            print(f"  MAT: {m['name']} rq={m['renderQueue']} shader={m['shader']} tex={m['texProps']}")


if __name__ == "__main__":
    main()
