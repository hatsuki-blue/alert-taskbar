#!/usr/bin/env python3
"""市区町村 → 気象庁の地震情報区域 の対応データ (areas.json) を生成する。

使い方:
    pip install shapely
    python tools/build_area_data.py <municipalities.geojson> <jma_eew_areas.json> \
        src/AlertTaskbar.Core/Data/areas.json

入力:
  municipalities.geojson  npm "japan-choropleth" の data/geojson/municipalities.geojson
                          (国土数値情報 行政区域データ 2025年版を加工したもの, CC BY 4.0)
  jma_eew_areas.json      npm "open_quake_sim" の public/geojson/jma_eew_areas.json
                          (気象庁「地震情報／細分区域」GISデータを加工したもの)

各市区町村を、重なる面積が最大の区域に割り当てる。離島などで1つの市が複数の区域に
またがる場合は、区域ごとに別の項目として出力する。
"""
import json
import sys

import shapely
from shapely.geometry import MultiPolygon, Polygon, shape
from shapely.strtree import STRtree

SCALE = 1000          # 座標は 1/1000 度 (約100m) の整数で持つ
TOLERANCE = 0.002     # 境界線の簡略化 (約200m)
MIN_SPLIT = 0.05      # これ以上の面積が別区域なら項目を分ける
MAP_TOLERANCE = 0.01  # 地図表示用の区域境界の簡略化 (約1km)
MIN_RING = 2e-6       # これより小さい島 (平方度) は省く。ただし最大の面は必ず残す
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


def main(municipalities_path, areas_path, output_path):
    with open(municipalities_path, encoding="utf-8") as f:
        municipalities = json.load(f)["features"]
    with open(areas_path, encoding="utf-8") as f:
        areas = json.load(f)["features"]

    area_names = [a["properties"]["name"] for a in areas]
    area_shapes = [shape(a["geometry"]).buffer(0) for a in areas]
    tree = STRtree(area_shapes)

    rows, used = [], {}
    for feature in municipalities:
        p = feature["properties"]
        if p["municipality"] == "所属未定地" or p["displayName"] == "所属未定地":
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
        for rank, (part, index) in enumerate(split):
            name = p["displayName"]
            target = geometry
            if len(split) > 1:
                # 隣の区域の方が近い面はそちらへ寄せ、海岸線の微小なズレで面が消えないようにする
                target = MultiPolygon([g for g in polygons(geometry)
                                       if max(split, key=lambda o: o[0].intersection(g).area)[1] == index])
                if rank > 0:
                    name = SPLIT_LABEL[(name, area_names[index])]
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
    map_shapes = shapely.coverage_simplify(area_shapes, MAP_TOLERANCE)

    with open(output_path, "w", encoding="utf-8", newline="\n") as f:
        f.write('{"source":"国土数値情報 行政区域データ(国土交通省, CC BY 4.0) / '
                '地震情報・細分区域GISデータ(気象庁) を加工",\n"areas":[\n')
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
