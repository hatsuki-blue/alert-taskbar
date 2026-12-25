#!/usr/bin/env python3
"""津波予報区の海岸線と、市区町村 → 近くの津波予報区 の対応データ (coasts.json) を生成する。

使い方:
    pip install shapely
    python tools/build_coast_data.py <tsunami.json> <names.json> \
        src/AlertTaskbar.Core/Data/areas.json src/AlertTaskbar.Core/Data/coasts.json

入力:
  tsunami.json  https://www.jma.go.jp/bosai/common/const/geojson/tsunami.json (気象庁ホームページ)
  names.json    npm "open_quake_sim" の public/geojson/jma_tsunami_forecast_areas.json
                (気象庁「津波予報区」GISデータを加工したもの)。予報区のコードと名前の対応だけを使う

市区町村の代表点は内陸にあることが多いので、市区町村の境界線から海岸線までの距離で判定する。
"""
import json
import math
import sys

from shapely import affinity
from shapely.geometry import MultiLineString, Polygon
from shapely.ops import unary_union

SCALE = 1000        # 座標は 1/1000 度 (約100m) の整数で持つ
MAX_DISTANCE = 10   # これより海岸から離れた市区町村は載せない (km)
KM_PER_DEGREE = 111.2


def decode(ring):
    x = y = 0
    points = []
    for dx, dy in zip(ring[::2], ring[1::2]):
        x, y = x + dx, y + dy
        points.append((x / SCALE, y / SCALE))
    return points


def encode(line):
    points = [(round(x * SCALE), round(y * SCALE)) for x, y in line]
    points = [p for i, p in enumerate(points) if i == 0 or p != points[i - 1]]
    flat, px, py = [], 0, 0
    for x, y in points:
        flat += [x - px, y - py]
        px, py = x, y
    return flat


def main(coasts_path, names_path, areas_path, output_path):
    with open(coasts_path, encoding="utf-8") as f:
        features = json.load(f)["features"]
    with open(names_path, encoding="utf-8") as f:
        names = {x["properties"]["code"]: x["properties"]["name"] for x in json.load(f)["features"]}
    with open(areas_path, encoding="utf-8") as f:
        municipalities = json.load(f)["municipalities"]
    if unknown := {x["properties"]["code"] for x in features} ^ set(names):
        sys.exit(f"名前と海岸線の対応が取れない予報区があります: {unknown}")

    coasts = sorted((x["properties"]["code"], MultiLineString(x["geometry"]["coordinates"])) for x in features)
    rows = {}
    for m in municipalities:
        # 緯度に応じて横を縮め、km 単位の平面にしてから距離を測る
        shrink = math.cos(math.radians(m["lat"]))

        def flatten(shape):
            return affinity.scale(shape, KM_PER_DEGREE * shrink, KM_PER_DEGREE, origin=(0, 0))

        land = flatten(unary_union([Polygon(decode(r)).buffer(0) for r in m["rings"]]))
        near = sorted((round(land.distance(flatten(line)), 1), names[code]) for code, line in coasts)
        near = [[name, distance] for distance, name in near if distance <= MAX_DISTANCE]
        if near:
            rows[m["pref"] + m["name"]] = near

    def dump(value):
        return json.dumps(value, ensure_ascii=False, separators=(",", ":"))

    with open(output_path, "w", encoding="utf-8", newline="\n") as f:
        f.write('{"source":"気象庁ホームページの津波予報区の海岸線と、areas.json の市区町村の境界を加工",\n"coasts":[\n')
        f.write(",\n".join(dump({"name": names[code], "lines": [encode(part.coords) for part in line.geoms]}) for code, line in coasts))
        f.write('\n],\n"municipalities":{\n')
        f.write(",\n".join(f"{dump(key)}:{dump(value)}" for key, value in rows.items()))
        f.write("\n}}\n")
    print(f"{len(coasts)} 予報区 / 海岸から{MAX_DISTANCE}km以内の市区町村 {len(rows)}")


if __name__ == "__main__":
    if len(sys.argv) != 5:
        sys.exit(__doc__)
    main(*sys.argv[1:])
