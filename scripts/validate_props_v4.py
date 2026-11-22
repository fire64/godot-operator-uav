#!/usr/bin/env python3
"""validate_props_v4.py — проверка партии yeysk_props_v4 (заявка №6).

Проверяет каждую модель: obj+mtl на месте, ASCII-парс, пивот minY=0,
габариты vs ТТХ, tri vs лимит, группы, наличие Kd, png-текстуры 512x512 RGBA.
Запуск: python3 -I validate_props_v4.py <корень_props>
"""
import os
import sys
import struct

STAGE = sys.argv[1] if len(sys.argv) > 1 else "/home/z/my-project/staging/props_v4/props"

# (путь, габариты (w,d,h) как (min,max) по осям или None, tri_limit, обязательные материалы)
SPEC = {
    "infra/vending_machine/vending_machine.obj": (((0.5, 1.2), (0.5, 1.2), (1.6, 2.4)), 800, ["body"]),
    "play/sandpit/sandpit.obj": (((3.0, 5.0), (3.0, 5.0), (0.1, 0.8)), 300, []),
    "play/springy/springy.obj": (((0.2, 1.5), (0.2, 1.5), (0.4, 1.2)), 500, []),
    "play/structure_multi/structure_multi.obj": (((3.0, 8.0), (3.0, 8.0), (1.5, 5.0)), 2500, []),
    "play/cushion/cushion.obj": (((2.0, 4.0), (2.0, 4.0), (0.1, 1.0)), 300, []),
    "park/guidepost/guidepost.obj": (((0.2, 2.0), (0.2, 2.0), (1.5, 2.6)), 400, ["post"]),
    "park/horizontal_bar/horizontal_bar.obj": (((1.5, 3.0), (0.5, 3.0), (1.8, 2.8)), 300, []),
}
SIGNS = ["sign_no_u_turn", "sign_no_left_turn", "sign_no_straight_on",
         "sign_no_right_turn", "sign_only_left_turn", "sign_only_right_turn",
         "sign_only_straight_on"]


def png_info(path):
    with open(path, "rb") as f:
        data = f.read(33)
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        return None
    w, h = struct.unpack(">II", data[16:24])
    bit, ctype = data[24], data[25]
    return w, h, bit, ctype  # ctype: 6=RGBA, 2=RGB


def parse_obj(path):
    v = []
    tris = 0
    groups = set()
    mtls = set()
    map_kd = set()
    with open(path, "r", errors="replace") as f:
        for line in f:
            p = line.split()
            if not p:
                continue
            if p[0] == "v" and len(p) >= 4:
                v.append((float(p[1]), float(p[2]), float(p[3])))
            elif p[0] == "f":
                n = len(p) - 1
                tris += n - 2  # fan triangulation
            elif p[0] == "g" and len(p) > 1:
                groups.add(p[1])
            elif p[0] == "usemtl" and len(p) > 1:
                mtls.add(p[1])
    mtl_path = path[:-4] + ".mtl"
    kd = {}
    if os.path.exists(mtl_path):
        cur = None
        with open(mtl_path, "r", errors="replace") as f:
            for line in f:
                p = line.split()
                if p and p[0] == "newmtl":
                    cur = p[1]
                elif p and p[0] == "Kd" and cur:
                    kd[cur] = tuple(round(float(x), 2) for x in p[1:4])
                elif p and p[0] == "map_Kd" and cur:
                    map_kd.add((cur, p[1]))
    xs = [p[0] for p in v]; ys = [p[1] for p in v]; zs = [p[2] for p in v]
    dims = (max(xs) - min(xs), max(zs) - min(zs), max(ys) - min(ys))
    return dict(v=len(v), tris=tris, groups=groups, mtls=mtls, kd=kd,
                map_kd=map_kk(map_kd), dims=dims, miny=min(ys), maxy=max(ys),
                vts=any(True for _ in []))


def map_kk(mk):
    return {name for _, name in mk}


def main():
    ok = True
    print("=== Модели ===")
    for rel, (target, lim, need_g) in SPEC.items():
        path = os.path.join(STAGE, rel)
        if not os.path.exists(path):
            print(f"[FAIL] {rel}: нет файла")
            ok = False
            continue
        m = parse_obj(path)
        named = m["groups"] | m["mtls"]  # разделение может быть g или usemtl
        # габариты
        dim_ok = all(lo <= m["dims"][i] <= hi for i, (lo, hi) in enumerate(target))
        piv_ok = abs(m["miny"]) < 0.06
        grp_ok = all(g in named for g in need_g)
        kd_ok = all(name in m["kd"] for name in m["mtls"]) or not m["mtls"]
        tri_ok = m["tris"] <= lim
        status = "OK" if all([dim_ok, piv_ok, grp_ok, kd_ok, tri_ok]) else "FAIL"
        if status == "FAIL":
            ok = False
        print(f"[{status}] {rel}: tris={m['tris']}/{lim} dims="
              f"{m['dims'][0]:.2f}x{m['dims'][1]:.2f}x{m['dims'][2]:.2f} "
              f"minY={m['miny']:.3f} groups={sorted(m['groups'])} "
              f"mtls={sorted(m['mtls'])} Kd={m['kd']}")
        if not dim_ok:
            print("   габариты вне ТТХ!")
        if not piv_ok:
            print("   пивот не у земли (minY != 0)!")
        if not grp_ok:
            print(f"   нет групп {need_g}")
        if not tri_ok:
            print("   превышен лимит tri")
        # текстуры рядом
        for tex in sorted(m["map_kd"]):
            tp = os.path.join(os.path.dirname(path), tex)
            if not os.path.exists(tp):
                print(f"[FAIL]   map_Kd {tex}: файла нет рядом")
                ok = False
    print("=== Текстуры знаков (props/infra/sign_parking) ===")
    for name in SIGNS:
        tp = os.path.join(STAGE, "infra/sign_parking", name + ".png")
        info = png_info(tp) if os.path.exists(tp) else None
        if info is None:
            print(f"[FAIL] {name}.png: нет или не png")
            ok = False
            continue
        w, h, bit, ctype = info
        good = w == 512 and h == 512 and ctype == 6
        print(f"[{'OK' if good else 'FAIL'}] {name}.png: {w}x{h} bit={bit} ctype={ctype} "
              f"({'RGBA' if ctype == 6 else 'не RGBA'})")
        if not good:
            ok = False
    print("ИТОГ:", "PASS" if ok else "FAIL")


if __name__ == "__main__":
    main()
