#!/usr/bin/env python3
"""Ф16.4 (2): полный срез значений + примеры узлов для подозрительных значений.

Выход: /home/z/my-project/download/f16_4/values_full.txt — по каждой категории
все значения с частотами; /tmp/examples.json — имена/координаты образцов.
"""
import json
import glob
import os
import collections

OUT = '/home/z/my-project/download/f16_4/values_full.txt'
KEYS = ['railway', 'aeroway', 'aerialway', 'waterway', 'natural', 'man_made',
        'historic', 'tourism', 'leisure', 'amenity', 'shop', 'office',
        'craft', 'healthcare', 'military', 'public_transport', 'highway',
        'barrier', 'power', 'landuse', 'building', 'place', 'emergency']
SUSPECT = {'shop': ['outpost'], 'waterway': ['boatyard', 'fairway'],
           'tourism': ['outpost'], 'man_made': ['works'], 'leisure': ['garden']}

def main():
    freq = collections.Counter()
    named = collections.Counter()
    kinds = collections.defaultdict(collections.Counter)
    samples = collections.defaultdict(list)
    for fp in sorted(glob.glob('/home/z/my-project/tile_cache/osm/*.json')):
        data = json.load(open(fp, encoding='utf-8'))
        for kind in ('nodes', 'ways', 'rels'):
            for el in (data.get(kind) or []):
                t = el.get('t') or {}
                if not t:
                    continue
                for k in KEYS:
                    v = t.get(k)
                    if v:
                        freq[(k, v)] += 1
                        if t.get('name'):
                            named[(k, v)] += 1
                        kinds[(k, v)][kind] += 1
                        if k in SUSPECT and v in SUSPECT[k] and len(samples[(k, v)]) < 6:
                            pos = el.get('la') and f"{el['la']:.5f},{el['lo']:.5f}"
                            samples[(k, v)].append(
                                f"{t.get('name') or '?'} @ {pos} ({el.get('i')})")
                        break
    with open(OUT, 'w', encoding='utf-8') as f:
        for k in KEYS:
            vals = sorted(((v, c, named[(k, v)], dict(kinds[(k, v)]))
                           for (kk, v), c in freq.items() if kk == k),
                          key=lambda x: -x[1])
            f.write(f'\n== {k} ({sum(v[1] for v in vals)} объектов, '
                    f'{len(vals)} значений)\n')
            for v, c, nm, kd in vals:
                kd_s = ','.join(f'{kk[:2]}{n}' for kk, n in kd.items())
                f.write(f'  {v}\t{c}\tименованных:{nm}\t[{kd_s}]\n')
    print('написано', OUT)
    ex = {f'{k}|{v}': s for (k, v), s in samples.items()}
    print(json.dumps(ex, ensure_ascii=False, indent=1))

if __name__ == '__main__':
    main()
