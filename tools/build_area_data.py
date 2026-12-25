#!/usr/bin/env python3
"""市区町村 → 気象庁の地震情報区域 の対応データ (areas.json) を生成する。

使い方:
    pip install shapely
    python tools/build_area_data.py <municipalities.geojson> <気象庁のファイルを置いたフォルダー> \
        src/AlertTaskbar.Core/Data/areas.json

入力:
  municipalities.geojson  npm "japan-choropleth" の data/geojson/municipalities.geojson
                          (国土数値情報 行政区域データ 2025年版を加工したもの, CC BY 4.0)
  気象庁ホームページのファイル (どれも、公共データ利用規約により出典を書けば使える)
    earthquake_0.json ～ earthquake_9.json
                          https://www.jma.go.jp/bosai/common/const/geojson/ の、地震情報の区域の形
    class20s_7.json       同じ場所の、市町村の形 (九州北部)。上のファイルに入っていない対馬の形を作る
    shindo-name.html      https://www.jma.go.jp/jma/kishou/know/jishin/joho/shindo-name.html
                          「緊急地震速報や震度情報で用いる区域の名称」。区域の名前と市町村の対応

各市区町村を、重なる面積が最大の区域に割り当て、公式の対応と合うことを確かめる。離島などで
1つの市が複数の区域にまたがる場合は、区域ごとに別の項目として出力する。
"""
import html
import json
import pathlib
import re
import sys
import unicodedata
from collections import Counter

import shapely
from shapely.geometry import MultiPolygon, Polygon, shape
from shapely.ops import unary_union
from shapely.strtree import STRtree

SCALE = 1000          # 座標は 1/1000 度 (約100m) の整数で持つ
TOLERANCE = 0.002     # 境界線の簡略化 (約200m)
MIN_SPLIT = 0.05      # これ以上の面積が別区域なら項目を分ける
MAP_TOLERANCE = 0.01  # 地図表示用の区域境界の簡略化 (約1km)
MIN_RING = 2e-6       # これより小さい島 (平方度) は省く。ただし最大の面は必ず残す
MIN_UNASSIGNED = 1e-4 # 所属未定地のうち、これより小さいもの (約1km2) は地図に描かない
TSUSHIMA = "735"      # 長崎県対馬の区域の番号
SPLIT_LABEL = {
    ("薩摩川内市", "鹿児島県甑島"): "薩摩川内市（甑島）",
    ("佐世保市", "長崎県五島"): "佐世保市（宇久島）",
}


def polygons(geometry):
    if isinstance(geometry, Polygon):
        return [geometry]
    return [g for g in getattr(geometry, "geoms", []) if isinstance(g, Polygon) and g.area > 0]


def encode(geometry, tolerance=TOLERANCE):
    """外周だけを [x0, y0, dx1, dy1, ...] の差分列にする。"""
    parts = sorted(polygons(geometry), key=lambda p: p.area, reverse=True)
    rings = []
    for i, part in enumerate(parts):
        if i > 0 and part.area < MIN_RING:
            continue
        simplified = part.simplify(tolerance) if tolerance else part
        points = [(round(x * SCALE), round(y * SCALE)) for x, y in simplified.exterior.coords]
        deduped = [p for j, p in enumerate(points) if j == 0 or p != points[j - 1]]
        if len(deduped) < 4:
            if i > 0:
                continue
            x, y = round(part.centroid.x * SCALE), round(part.centroid.y * SCALE)
            deduped = [(x - 1, y - 1), (x + 1, y - 1), (x + 1, y + 1), (x - 1, y + 1), (x - 1, y - 1)]
        flat, px, py = [], 0, 0
        for x, y in deduped[:-1]:
            flat += [x - px, y - py]
            px, py = x, y
        rings.append(flat)
    return rings


def read_features(path):
    """(番号, 形) の組にする。"""
    with open(path, encoding="utf-8") as f:
        return [(x["properties"]["code"], shape(x["geometry"]).buffer(0)) for x in json.load(f)["features"]]


def read_area_shapes(folder):
    shapes = dict(feature for i in range(10) for feature in read_features(folder / f"earthquake_{i}.json"))
    if TSUSHIMA not in shapes:
        shapes[TSUSHIMA] = unary_union([g for code, g in read_features(folder / "class20s_7.json") if code.startswith("42209")])
    return [shapes[code] for code in sorted(shapes)]


def normalize(name):
    return unicodedata.normalize("NFKC", name).replace("ヶ", "ケ").replace("檮", "梼")


def read_official_table(path):
    """区域の名称の表から、(都道府県, 区域名, 市町村名の一覧) を順に取り出す。"""
    pref = None
    for row in re.findall(r"<tr>(.*?)</tr>", path.read_text(encoding="utf-8"), re.S):
        cells = [html.unescape(re.sub(r"<[^>]+>|\s", "", c)) for c in re.findall(r"<td[^>]*>(.*?)</td>", row, re.S)]
        if not cells:
            continue
        if len(cells) == 4:
            pref = cells[0]
        yield pref, cells[-2], [normalize(c) for c in re.split("[、，]", cells[-1]) if c]


def is_listed(properties, cities, is_island=False):
    """区は「札幌中央区」「大阪堺市堺区」、同じ名前がほかにある市町村は「渡島北斗市」、区域の違う島は「薩摩川内市甑島」のように書かれている。"""
    city, ward = normalize(properties["municipality"]), normalize(properties["ward"] or "")
    if is_island:
        return any(c.startswith(city) and c != city for c in cities)
    names = (city + ward, city.removesuffix("市") + ward) if ward else (city,)
    return any(c.endswith(names) for c in cities)


def name_areas(official, municipalities, area_shapes, tree):
    """区域の形ごとに、中にある市区町村を表と照らし合わせて名前を決める。"""
    votes = [Counter() for _ in area_shapes]
    for feature in municipalities:
        p = feature["properties"]
        main = None
        for part in sorted(polygons(shape(feature["geometry"]).buffer(0)), key=lambda g: g.area, reverse=True):
            for index in tree.query(part.representative_point(), predicate="within"):
                main = index if main is None else main
                votes[index].update(area for pref, area, cities in official
                                    if pref == p["prefecture"] and is_listed(p, cities, is_island=index != main))
    names = [v.most_common(1)[0][0] if v else None for v in votes]
    if None in names or sorted(names) != sorted(area for _, area, _ in official):
        sys.exit(f"区域の名前が決まりません: {set(a for _, a, _ in official) ^ set(names)}")
    return names


def add_unassigned_land(municipalities, area_names, area_shapes, official):
    """気象庁の形には、どの市町村にも属さない土地 (鳥島など) が入っていない。同じ都道府県の一番近い区域に足す。"""
    pref_of = {area: pref for pref, area, _ in official}
    everything = unary_union(area_shapes)
    for feature in municipalities:
        if not is_unassigned(feature["properties"]):
            continue
        for part in polygons(shape(feature["geometry"]).buffer(0).difference(everything)):
            if part.area < MIN_UNASSIGNED:
                continue
            index = min((i for i, n in enumerate(area_names) if pref_of[n] == feature["properties"]["prefecture"]),
                        key=lambda i: area_shapes[i].distance(part))
            area_shapes[index] = area_shapes[index].union(part)


def is_unassigned(properties):
    return "所属未定地" in (properties["municipality"], properties["displayName"])


def main(municipalities_path, jma_path, output_path):
    with open(municipalities_path, encoding="utf-8") as f:
        municipalities = json.load(f)["features"]
    jma = pathlib.Path(jma_path)
    official = list(read_official_table(jma / "shindo-name.html"))

    area_shapes = read_area_shapes(jma)
    tree = STRtree(area_shapes)
    area_names = name_areas(official, municipalities, area_shapes, tree)
    cities_of = {area: cities for _, area, cities in official}

    rows, used = [], {}
    for feature in municipalities:
        p = feature["properties"]
        if is_unassigned(p):
            continue
        geometry = shape(feature["geometry"]).buffer(0)
        overlaps = sorted(
            ((area_shapes[i].intersection(geometry), i) for i in tree.query(geometry)),
            key=lambda o: o[0].area, reverse=True)
        overlaps = [o for o in overlaps if o[0].area > 0]
        if not overlaps:
            print("対象外:", p["prefecture"], p["displayName"], file=sys.stderr)
            continue
        split = [o for o in overlaps if o[0].area / geometry.area >= MIN_SPLIT]
        for rank, (_, index) in enumerate(split):
            name = p["displayName"]
            target = geometry
            if len(split) > 1:
                # 隣の区域の方が近い面はそちらへ寄せ、海岸線の微小なズレで面が消えないようにする
                target = MultiPolygon([g for g in polygons(geometry)
                                       if max(split, key=lambda o: (o[0].intersection(g).area, -o[0].distance(g)))[1] == index])
                if rank > 0:
                    name = SPLIT_LABEL[(name, area_names[index])]
            if not is_listed(p, cities_of[area_names[index]], is_island=rank > 0):
                sys.exit(f"公式の対応と違います: {p['prefecture']} {name} → {area_names[index]}")
            point = max(polygons(target), key=lambda g: g.area).representative_point()
            used.setdefault(area_names[index], p["prefecture"])
            rows.append({
                "pref": p["prefecture"], "city": p["municipality"], "ward": p["ward"] or "",
                "name": name, "area": area_names[index],
                "lat": round(point.y, 3), "lon": round(point.x, 3), "rings": encode(target),
            })

    missing = set(area_names) - set(used)
    if missing:
        sys.exit(f"市区町村が割り当たらない区域があります: {missing}")

    # 隣り合う区域の境界を共有したまま簡略化し、地図に隙間や重なりを作らない
    add_unassigned_land(municipalities, area_names, area_shapes, official)
    map_shapes = shapely.coverage_simplify(area_shapes, MAP_TOLERANCE)

    with open(output_path, "w", encoding="utf-8", newline="\n") as f:
        f.write('{"source":"国土数値情報 行政区域データ(国土交通省, CC BY 4.0) / '
                '気象庁ホームページの地震情報の区域の形と名称 を加工",\n"areas":[\n')
        f.write(",\n".join(json.dumps({"name": n, "pref": used[n], "rings": encode(g, tolerance=0)},
                                      ensure_ascii=False, separators=(",", ":"))
                           for n, g in zip(area_names, map_shapes)))
        f.write('\n],\n"municipalities":[\n')
        f.write(",\n".join(json.dumps(r, ensure_ascii=False, separators=(",", ":")) for r in rows))
        f.write("\n]}\n")
    print(f"{len(rows)} 市区町村 / {len(area_names)} 区域")


if __name__ == "__main__":
    if len(sys.argv) != 4:
        sys.exit(__doc__)
    main(*sys.argv[1:])
