#!/usr/bin/env python3
"""Ф16.4: майнинг частот тегов по всем OSM-кэшам проекта.

Считает по каждому элементу (node/way/relation) его «объектную» пару
ключ=значение (приоритет: building < специализированные ключи), собирает
частоты по категориям и статус покрытия кодом (список поддерживаемых
значений передаётся вторым аргументом-JSON, если есть).

Выход: stdout-отчёт + JSON со всеми частотами.
"""
import json
import sys
import glob
import collections
import os

CACHE_GLOB = '/home/z/my-project/tile_cache/osm/*.json'
OUT_JSON = '/home/z/my-project/download/f16_4/tagfreq.json'

# Ключи-объекты, ранжированные по приоритету (первый найденный — категория)
CAT_KEYS = [
    'railway', 'aeroway', 'aerialway', 'waterway', 'natural',
    'man_made', 'historic', 'tourism', 'leisure', 'amenity',
    'shop', 'office', 'craft', 'healthcare', 'military',
    'public_transport', 'highway', 'barrier', 'power', 'landuse',
    'building', 'place', 'emergency',
]

def cat_of(tags):
    for k in CAT_KEYS:
        v = tags.get(k)
        if v:
            return k, v
    return None, None

def main():
    files = sorted(glob.glob(CACHE_GLOB))
    if not files:
        print(f'нет кэшей: {CACHE_GLOB}')
        return
    freq = collections.Counter()          # (key, value) -> count
    per_cache = collections.Counter()     # cache -> element count
    kinds = collections.Counter()         # (key, value, kind)
    named = collections.Counter()         # (key, value) -> has name
    extra_keys = collections.Counter()    # сопутствующие ключи у amenity/shop/... 
    total_el = 0
    for fp in files:
        cache = os.path.basename(fp)
        try:
            data = json.load(open(fp, encoding='utf-8'))
        except Exception as e:
            print(f'{cache}: ОШИБКА {e}')
            continue
        els = []
        for kind in ('nodes', 'ways', 'rels'):
            for el in (data.get(kind) or []):
                t = el.get('t') or {}
                if t:
                    els.append({'type': kind, 'tags': t})
        n = 0
        for el in els:
            tags = el.get('tags') or el.get('properties') or {}
            if not tags:
                continue
            n += 1
            k, v = cat_of(tags)
            if not k:
                continue
            freq[(k, v)] += 1
            kinds[(k, v, el.get('type', '?'))] += 1
            if tags.get('name'):
                named[(k, v)] += 1
            if k in ('amenity', 'shop', 'tourism', 'leisure', 'historic', 'man_made'):
                for ek in tags:
                    if ek not in (k, 'name'):
                        extra_keys[ek] += 1
        per_cache[cache] = n
        total_el += n

    os.makedirs(os.path.dirname(OUT_JSON), exist_ok=True)
    with open(OUT_JSON, 'w', encoding='utf-8') as f:
        json.dump({
            'files': files,
            'total_tagged': total_el,
            'per_cache': dict(per_cache),
            'freq': {f'{k}|{v}': c for (k, v), c in freq.most_common()},
        }, f, ensure_ascii=False, indent=1)

    print(f'ФАЙЛОВ {len(files)}, тегированных элементов {total_el}')
    for cache, n in per_cache.most_common():
        print(f'  {cache}: {n}')
    by_key = collections.defaultdict(list)
    for (k, v), c in freq.most_common():
        by_key[k].append((v, c, named[(k, v)]))
    print('\n=== Частоты по категориям (значение: объектов [именованных]) ===')
    for k in CAT_KEYS:
        vals = by_key.get(k)
        if not vals:
            print(f'-- {k}: 0')
            continue
        tot = sum(c for _, c, _ in vals)
        print(f'== {k}: {tot}')
        for v, c, nm in vals[:14]:
            print(f'   {v}: {c} [{nm}]')
        rest = len(vals) - 14
        if rest > 0:
            print(f'   ... ещё {rest} значений')
    print('\n=== Топ сопутствующих ключей (amenity/shop/leisure/...) ===')
    for ek, c in extra_keys.most_common(30):
        print(f'   {ek}: {c}')

if __name__ == '__main__':
    main()
