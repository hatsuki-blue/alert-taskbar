#!/usr/bin/env python3
"""津波予報区の海岸線と、市区町村 → 津波予報区 の対応データ (coasts.json) を生成する。

使い方:
    pip install shapely pdfplumber
    python tools/build_coast_data.py <tsunami.json> <tsunami_shichouson.pdf> \
        src/AlertTaskbar.Core/Data/areas.json src/AlertTaskbar.Core/Data/coasts.json

入力:
  tsunami.json             https://www.jma.go.jp/bosai/common/const/geojson/tsunami.json (気象庁ホームページ)
  tsunami_shichouson.pdf   気象庁「津波予報区に対応する沿岸の市町村対応表」
                           https://www.jma.go.jp/jma/kishou/know/jishin/joho/tsunami-yohoku.html

海岸線には予報区の番号しか書かれていないので、対応表の市町村に一番近い海岸線を探して、名前を決める。
海に面した市町村は、気象庁の対応表のとおりにする。対応表は市の単位なので、政令指定都市の区だけは海岸までの距離で選ぶ。
海に面していない市区町村には、津波がさかのぼることもあるので、近くの予報区までの距離を載せる。
"""
import json
import math
import re
import sys
from collections import Counter

import pdfplumber
from shapely import affinity
from shapely.geometry import MultiLineString, Polygon
from shapely.ops import unary_union

SCALE = 1000        # 座標は 1/1000 度 (約100m) の整数で持つ
MAX_DISTANCE = 10   # 海に面していない市区町村のうち、これより海岸から離れたものは載せない (km)
WARD_DISTANCE = 2   # 政令指定都市の区は、海岸までこの距離以内なら海に面しているとみなす (km)
# 対応表のうち、このアプリの市区町村の一覧にない村 (北方領土)
OUT_OF_SCOPE = {"色丹村", "国後泊村", "留夜別村", "留別村", "紗那村", "蘂取村"}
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


def read_official_table(path):
    """対応表から (予報区, 都道府県, 地方, 市町村名, かっこの中の説明) を順に取り出す。"""
    area = pref = None
    with pdfplumber.open(path) as pdf:
        for row in (r for page in pdf.pages for table in page.extract_tables() for r in table):
            cells = [re.sub(r"\s", "", c or "") for c in row]
            if cells[0].startswith("津波予報区"):
                continue
            area, pref = cells[0] or area, cells[1] or pref
            name, _, region = pref.rstrip("）").partition("（")
            for city, note in re.findall(r"([^、（]+)(?:（([^）]*)）)?", cells[-1]):
                yield area, name, region, city, note


def resolve(city, pref, region, municipalities):
    """対応表の市町村名を、市区町村の一覧の項目 (区があれば複数) にする。"""
    in_pref = [m for m in municipalities if m["pref"] == pref]
    if found := [m for m in in_pref if m["city"] == city]:
        return found
    # 「十勝大樹町」のように、同じ読みの市町村と区別するための言葉が前に付いていることがある
    for prefix in (pref, pref[:-1], region, region.removesuffix("地方")):
        if prefix and city.startswith(prefix) and (found := [m for m in in_pref if m["city"] == city[len(prefix):]]):
            return found
    # 「八雲町熊石」のように、市町村の一部だけを指していることがある
    return [m for m in in_pref if city.startswith(m["city"])]


def name_coasts(table, distances):
    """予報区の番号ごとに、海岸線が一番近い市町村の、対応表での予報区を数えて名前を決める。"""
    votes = {}
    for area, found, _ in table:
        for m in found:
            near = distances[m["pref"] + m["name"]]
            votes.setdefault(min(near, key=near.get), Counter())[area] += 1
    names = {code: v.most_common(1)[0][0] for code, v in votes.items()}
    if set(names) != set(near) or sorted(names.values()) != sorted({area for area, _, _ in table}):
        sys.exit(f"予報区の名前が決まりません: {names}")
    return names


def main(coasts_path, table_path, areas_path, output_path):
    with open(coasts_path, encoding="utf-8") as f:
        features = json.load(f)["features"]
    with open(areas_path, encoding="utf-8") as f:
        municipalities = json.load(f)["municipalities"]
    coasts = sorted((x["properties"]["code"], MultiLineString(x["geometry"]["coordinates"])) for x in features)

    distances = {}
    for m in municipalities:
        # 緯度に応じて横を縮め、km 単位の平面にしてから距離を測る
        shrink = math.cos(math.radians(m["lat"]))

        def flatten(shape):
            return affinity.scale(shape, KM_PER_DEGREE * shrink, KM_PER_DEGREE, origin=(0, 0))

        land = flatten(unary_union([Polygon(decode(r)).buffer(0) for r in m["rings"]]))
        distances[m["pref"] + m["name"]] = {code: round(land.distance(flatten(line)), 1) for code, line in coasts}

    table = []
    for area, pref, region, city, note in read_official_table(table_path):
        if city in OUT_OF_SCOPE:
            continue
        if not (found := resolve(city, pref, region, municipalities)):
            sys.exit(f"市町村が見つかりません: {pref} {city}")
        table.append((area, found, note))
    names = name_coasts(table, distances)
    distances = {key: {names[code]: d for code, d in near.items()} for key, near in distances.items()}

    seaside, listed = {}, set()
    for area, found, note in table:
        listed.update((m["pref"], m["city"]) for m in found)
        for m in found:
            key = m["pref"] + m["name"]
            if m["ward"]:
                named = [w for w in note.split("・") if w]
                if not (any(m["ward"] == w + "区" for w in named) if named else distances[key][area] <= WARD_DISTANCE):
                    continue
            elif distances[key][area] > 8:
                print("対応表の予報区から離れています:", key, area, distances[key][area], file=sys.stderr)
            seaside.setdefault(key, []).append(area)

    inland = {}
    for key, near in distances.items():
        if key not in seaside and (close := sorted((d, n) for n, d in near.items() if d <= MAX_DISTANCE)):
            inland[key] = [[n, d] for d, n in close]

    def dump(value):
        return json.dumps(value, ensure_ascii=False, separators=(",", ":"))

    def dump_rows(rows):
        return "{\n" + ",\n".join(f"{dump(key)}:{dump(value)}" for key, value in rows.items()) + "\n}"

    with open(output_path, "w", encoding="utf-8", newline="\n") as f:
        f.write('{"source":"気象庁ホームページの津波予報区の海岸線・市町村対応表と、areas.json の市区町村の境界を加工",\n"coasts":[\n')
        f.write(",\n".join(dump({"name": names[code], "lines": [encode(part.coords) for part in line.geoms]}) for code, line in coasts))
        f.write(f'\n],\n"seaside":{dump_rows(seaside)},\n"inland":{dump_rows(inland)}}}\n')
    if unused := set(names.values()) - {a for v in seaside.values() for a in v}:
        sys.exit(f"市区町村が割り当たらない予報区があります: {unused}")
    print(f"{len(coasts)} 予報区 / 海に面した市区町村 {len(seaside)} (対応表の {len(listed)} 市町村) / 海の近くの市区町村 {len(inland)}")


if __name__ == "__main__":
    if len(sys.argv) != 5:
        sys.exit(__doc__)
    main(*sys.argv[1:])
