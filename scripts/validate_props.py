#!/usr/bin/env python3
"""Приёмка партии пропов от моделиста (Ф16.4) против docs/model_requests.md.

Проверяет: комплектность, dims vs spec (±20/40%), три-бюджет, пивот y≈0,
материалы (обязательные группы + head), .mtl-параметры, текстуры (существование,
размер, не-пустота), именование. Выход: отчёт md + консоль.
"""
import re
import os
import sys
import glob

ROOT = '/home/z/my-project/upload/f16_props_check/props'
OUT = '/home/z/my-project/download/f16_4/props_acceptance_report.md'

# имя → (W, D, H, budget, [обязательные материалы])
SPEC = {
    'infra/pvz_box':            (4.0, 3.0, 2.8, 800,  ['body', 'sign']),
    'amenity/kiosk_food':       (3.0, 3.0, 3.2, 800,  ['body', 'glass', 'head']),
    'amenity/kiosk_retail':     (4.0, 3.0, 3.2, 800,  ['body', 'sign']),
    'amenity/kiosk_service':    (3.0, 2.5, 2.8, 800,  ['body']),
    'infra/car_wash':           (7.0, 4.0, 4.2, 800,  ['body', 'head']),
    'infra/vending_ticket':     (0.7, 0.5, 1.7, 300,  ['body', 'screen']),
    'infra/vending_coffee':     (0.9, 0.7, 1.9, 500,  ['body', 'glass', 'screen']),
    'infra/vending_water':      (0.7, 0.6, 1.4, 300,  ['body', 'glass']),
    'park/bike_repair':         (1.6, 0.6, 1.1, 500,  ['body', 'metal']),
    'infra/guard_booth':        (2.5, 2.5, 2.8, 800,  ['body', 'glass', 'head']),
    'infra/luggage_lockers':    (2.0, 0.6, 2.0, 500,  ['body', 'metal']),
    'infra/payphone':           (0.5, 0.4, 2.4, 300,  ['body', 'head']),
    'infra/photo_booth':        (1.5, 1.5, 2.3, 500,  ['body', 'screen']),
    'infra/air_compressor':     (0.6, 0.5, 0.9, 300,  ['body', 'metal']),
    'infra/grit_bin':           (1.0, 0.55, 0.7, 300, ['body']),
    'traffic/moto_lowpoly':     (2.2, 0.8, 1.3, 500,  ['body', 'metal']),
    'industry/watchtower':      (3.0, 3.0, 8.0, 1200, ['metal', 'glass', 'head']),
    'industry/target_board':    (1.2, 0.1, 2.2, 500,  ['wood', 'tex']),
    'port/mooring_bollard':     (0.5, 0.5, 0.8, 300,  ['metal']),
    'port/keel_blocks':         (1.6, 0.7, 0.5, 300,  ['wood']),
    'infra/switchgear_box':     (2.0, 1.5, 2.0, 800,  ['metal']),
    'infra/genset_container':   (4.0, 1.8, 2.2, 800,  ['body', 'metal', 'pipe']),
    'park/obstacle_wall':       (2.0, 1.0, 2.0, 500,  ['wood']),
    'park/obstacle_log':        (3.0, 0.4, 1.2, 500,  ['wood']),
    'park/obstacle_net':        (3.0, 0.1, 3.0, 500,  ['metal', 'net']),
    'landmark/sauna_log':       (4.0, 4.0, 4.2, 1500, ['wood', 'head']),
    'landmark/gravestone':      (0.6, 0.2, 1.2, 500,  ['stone']),
    'landmark/gravestone_cross':(0.6, 0.2, 1.8, 500,  ['stone']),
    'landmark/cannon':          (2.6, 1.2, 1.5, 1500, ['metal', 'wood']),
    'beach/caravan_trailer':    (2.3, 6.0, 2.7, 1500, ['body', 'glass']),
    'trees/tree_stump':         (0.6, 0.6, 0.5, 300,  ['wood']),
    'infra/heritage_plaque':    (0.32, 0.02, 0.42, 300, ['gold']),
    'landmark/campanile':       (2.0, 2.0, 12.0, 2000, ['stone', 'head']),
    'landmark/obelisk':         (1.2, 1.2, 6.0, 2000, ['stone']),
    'landmark/water_well':      (1.2, 1.2, 1.6, 500,  ['wood', 'metal']),
    'landmark/dovecote':        (1.0, 1.0, 3.0, 500,  ['wood']),
    'infra/weather_shelter':    (1.0, 1.0, 2.2, 500,  ['wood']),
    'infra/metal_detector':     (0.9, 0.6, 2.2, 500,  ['body', 'head']),
    'infra/railway_car_ground': (3.0, 10.0, 3.6, 2500, ['metal', 'glass']),
    'beach/houseboat':          (3.0, 8.0, 3.0, 2500, ['body', 'glass']),
}
TOL_DIM = 0.20          # ±20% PASS
TOL_DIM_WARN = 0.40
TOL_PIVOT = 0.15
ASCII_OK = re.compile(r'^[\x20-\x7e]+$')

def parse_obj(path):
    vs, tris, mats = [], 0, set()
    bbox_min = [1e9] * 3
    bbox_max = [-1e9] * 3
    cur = None
    for line in open(path, encoding='utf-8', errors='replace'):
        line = line.strip()
        if line.startswith('v '):
            p = line.split()
            try:
                x, y, z = float(p[1]), float(p[2]), float(p[3])
            except (IndexError, ValueError):
                continue
            vs.append((x, y, z))
            for i, val in enumerate((x, y, z)):
                bbox_min[i] = min(bbox_min[i], val)
                bbox_max[i] = max(bbox_max[i], val)
        elif line.startswith('f '):
            p = [q for q in line.split()[1:] if q]
            if len(p) >= 3:
                tris += len(p) - 2
        elif line.startswith(('usemtl ', 'g ')):
            cur = line.split(None, 1)[1].strip() if len(line.split(None, 1)) > 1 else None
            if cur:
                mats.add(cur)
    n = len(vs)
    if n == 0:
        return None
    dims = [bbox_max[i] - bbox_min[i] for i in range(3)]
    return {'n': n, 'tris': tris, 'mats': mats,
            'miny': bbox_min[1], 'dims': dims}

def parse_mtl(path):
    mats = {}
    cur = None
    for line in open(path, encoding='utf-8', errors='replace'):
        line = line.strip()
        if line.startswith('newmtl '):
            cur = line.split(None, 1)[1].strip()
            mats[cur] = {}
        elif cur and line.split(' ')[0] in ('Kd', 'Ns', 'd'):
            k, *rest = line.split()
            mats[cur][k] = ' '.join(rest)
        elif cur and line.startswith('map_Kd'):
            mats[cur]['map_Kd'] = line.split(None, 1)[1].strip()
    return mats

def check_png(path):
    from PIL import Image
    im = Image.open(path)
    im.load()
    size = im.size
    g = im.convert('L')
    hist = g.histogram()
    nonblank = 1 - hist[255] / sum(hist) if size else 0
    return size, nonblank

def main():
    from PIL import Image
    rows, n_pass, n_warn, n_fail = [], 0, 0, 0
    referenced_pngs = set()
    for name, (W, D, H, budget, need_mats) in sorted(SPEC.items()):
        objp = f'{ROOT}/{name}/{os.path.basename(name)}.obj'
        probs, notes = [], []
        if not os.path.exists(objp):
            rows.append((name, 'FAIL', ['файл отсутствует: ' + objp], ''))
            n_fail += 1
            continue
        if not ASCII_OK.match(name):
            probs.append('не-ASCII/пробелы в пути')
        o = parse_obj(objp)
        if o is None:
            rows.append((name, 'FAIL', ['OBJ без вершин'], ''))
            n_fail += 1
            continue
        # dims: W=X, D=Z, H=Y
        for axis, exp, got in (('W', W, o['dims'][0]), ('D', D, o['dims'][2]),
                               ('H', H, o['dims'][1])):
            if exp > 0:
                rel = abs(got - exp) / exp
                if rel > TOL_DIM_WARN:
                    probs.append(f'{axis} {got:.2f}м vs {exp}м (>{int(TOL_DIM_WARN*100)}%)')
                elif rel > TOL_DIM:
                    notes.append(f'{axis} {got:.2f}м vs {exp}м')
        if o['tris'] > budget * 1.3:
            probs.append(f'трисы {o["tris"]} > {budget}×1.3')
        elif o['tris'] > budget:
            notes.append(f'трисы {o["tris"]} vs {budget}')
        if abs(o['miny']) > TOL_PIVOT:
            notes.append(f'пивот min.y={o["miny"]:+.2f}')
        miss = [m for m in need_mats if m not in o['mats']]
        if miss:
            probs.append('нет групп: ' + ','.join(miss))
        extra = o['mats'] - set(need_mats) - {'head', 'default', 'glass', 'screen'}
        if extra:
            notes.append('доп. группы: ' + ','.join(sorted(extra)))
        # MTL
        mtlp = objp + '.mtl'
        if os.path.exists(mtlp):
            mm = parse_mtl(mtlp)
            for mname, m in mm.items():
                if 'Kd' not in m:
                    probs.append(f'mtl {mname}: нет Kd')
                tex = m.get('map_Kd')
                if tex:
                    tp = os.path.join(os.path.dirname(objp), tex)
                    referenced_pngs.add(tp)
                    if not os.path.exists(tp):
                        probs.append(f'mtl {mname}: map_Kd {tex} не найден')
                    elif tp.lower().endswith(('.png', '.jpg', '.jpeg')):
                        try:
                            size, nb = check_png(tp)
                            if max(size) > 512:
                                notes.append(f'{tex} {size[0]}×{size[1]} >512')
                            if nb < 0.002:
                                probs.append(f'{tex} почти пустой')
                        except Exception as e:
                            probs.append(f'{tex} не читается: {e}')
            mtlnames = set(mm)
            unmapped = o['mats'] - mtlnames
            if unmapped:
                probs.append('usemtl без newmtl: ' + ','.join(sorted(unmapped)))
        else:
            probs.append('нет .obj.mtl')
        status = 'FAIL' if probs else ('WARN' if notes else 'PASS')
        if status == 'PASS':
            n_pass += 1
        elif status == 'WARN':
            n_warn += 1
        else:
            n_fail += 1
        rows.append((name, status, probs, notes))

    # текстуры-наборы без геометрии
    tex_sets = {}
    for png in glob.glob(f'{ROOT}/**/*.png', recursive=True):
        if png not in referenced_pngs:
            tex_sets.setdefault(os.path.dirname(png), []).append(png)
    tex_lines = []
    for d, lst in sorted(tex_sets.items()):
        for tp in lst:
            try:
                size, nb = check_png(tp)
                ok = 'ok' if nb >= 0.002 and max(size) <= 512 else 'ПРОБЛЕМА'
                tex_lines.append(f'  {os.path.relpath(tp, ROOT)} {size[0]}×{size[1]} [{ok}]')
            except Exception as e:
                tex_lines.append(f'  {os.path.relpath(tp, ROOT)} ОШИБКА: {e}')

    # комплектность
    have = set()
    for p in glob.glob(f'{ROOT}/*/*/*.obj'):
        have.add(os.path.dirname(p[len(f'{ROOT}/'):-4]))
    missing = sorted(set(SPEC) - have)
    extra_models = sorted(have - set(SPEC))

    with open(OUT, 'w', encoding='utf-8') as f:
        f.write('# Приёмка партии пропов Ф16.4 (yeysk_props_f16.zip)\n\n')
        f.write(f'Комплект: **{len(have)} моделей** из 40 заявленных'
                + (f'; отсутствуют: {missing}' if missing else '')
                + (f'; сверх заявки: {extra_models}' if extra_models else '')
                + f'\n\nИтог: ✅ {n_pass} · ⚠️ {n_warn} · ❌ {n_fail}\n\n'
                + '| Модель | Статус | Проблемы | Замечания |\n|---|---|---|---|\n')
        for name, st, probs, notes in rows:
            icon = {'PASS': '✅', 'WARN': '⚠️', 'FAIL': '❌'}[st]
            f.write(f'| {name} | {icon} {st} | {"; ".join(probs) or "—"} | {"; ".join(notes) or "—"} |\n')
        if tex_lines:
            f.write('\n## Свободные текстуры (наборы без геометрии)\n\n```\n'
                    + '\n'.join(tex_lines) + '\n```\n')
    print(f'PASS {n_pass} / WARN {n_warn} / FAIL {n_fail}; моделей {len(have)}/40')
    for name, st, probs, notes in rows:
        if st != 'PASS':
            print(f'  {st}: {name} | {"; ".join(probs)} | {"; ".join(notes)}')
    for l in tex_lines:
        print('  tex', l.strip())

if __name__ == '__main__':
    sys.exit(main())
