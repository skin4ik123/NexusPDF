#!/usr/bin/env python3
"""Собирает шрифт значков NexusPDF и класс NexusPdf.Ux.Icons из tools/icons/icons.tsv.

Источник — Fluent UI System Icons (Microsoft, MIT), файлы закреплены в
fluent.lock.json по коммиту и SHA-256. Берётся сетка 20 px: она есть у каждого
значка набора, поэтому все значки программы одной толщины линии. Рабочее поле
значка этой сетки — 16 из 20 px; оно растягивается на всю высоту шрифта, и
значок размером 16 даёт линию ровно в 1 пиксель, как Segoe Fluent Icons.

Нужен fontTools:  python3 -m pip install fonttools
Запуск из корня репозитория:  python3 tools/icons/build_icons.py [--cache DIR]
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import sys
import urllib.request
from pathlib import Path

from fontTools.fontBuilder import FontBuilder
from fontTools.misc.timeTools import timestampFromString
from fontTools.pens.transformPen import TransformPen
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.ttLib import TTFont

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
TABLE = HERE / "icons.tsv"
LOCK = HERE / "fluent.lock.json"
FONT_OUT = ROOT / "src/NexusPdf.App.Desktop/Assets/Fonts/NexusPdfIcons.ttf"
CS_OUT = ROOT / "src/NexusPdf.Ux/Icons.cs"

FAMILY = "NexusPDF Icons"
UPEM = 500
GRID = 20           # сетка значков Fluent, из которой берутся все значки
LIVE = 16           # рабочее поле значка внутри сетки
FIRST_CODE = 0xE000  # область частного использования Юникода
# Дата сборки в файле шрифта постоянная: одинаковый вход — одинаковый файл.
TIMESTAMP = timestampFromString("Fri Dec  4 00:00:00 2026")


def read_table() -> list[tuple[str, str, str]]:
    rows = []
    names = set()
    for number, line in enumerate(TABLE.read_text(encoding="utf-8").splitlines(), 1):
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        parts = line.split("\t")
        if len(parts) != 3 or parts[2] not in ("regular", "filled"):
            sys.exit(f"icons.tsv:{number}: ожидается «Имя<TAB>значок<TAB>regular|filled»")
        name, fluent, style = parts
        if not name.isidentifier() or not name[0].isupper():
            sys.exit(f"icons.tsv:{number}: имя «{name}» не годится для C#")
        if name in names:
            sys.exit(f"icons.tsv:{number}: имя «{name}» уже есть")
        names.add(name)
        rows.append((name, fluent, style))
    return rows


def fetch_sources(cache: Path) -> dict[str, Path]:
    lock = json.loads(LOCK.read_text(encoding="utf-8"))
    cache.mkdir(parents=True, exist_ok=True)
    paths = {}
    for file_name, sha in lock["files"].items():
        path = cache / lock["commit"] / file_name
        if not path.exists():
            url = f"https://raw.githubusercontent.com/microsoft/fluentui-system-icons/{lock['commit']}/fonts/{file_name}"
            path.parent.mkdir(parents=True, exist_ok=True)
            print(f"скачивается {file_name}")
            with urllib.request.urlopen(url, timeout=120) as response:
                path.write_bytes(response.read())
        actual = hashlib.sha256(path.read_bytes()).hexdigest()
        if actual != sha:
            sys.exit(f"{path}: SHA-256 {actual} не совпадает с fluent.lock.json ({sha})")
        paths[file_name] = path
    return paths


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--cache", type=Path,
                        default=Path(os.environ.get("NEXUSPDF_ICON_CACHE", Path.home() / ".cache/nexuspdf-icons")))
    args = parser.parse_args()

    rows = read_table()
    sources = fetch_sources(args.cache)
    fonts = {}
    for style in ("regular", "filled"):
        title = style.capitalize()
        font = TTFont(sources[f"FluentSystemIcons-{title}.ttf"])
        codes = json.loads(sources[f"FluentSystemIcons-{title}.json"].read_text(encoding="utf-8"))
        fonts[style] = (font, font.getGlyphSet(), font.getBestCmap(), codes)

    # Рабочее поле сетки растягивается на всю высоту шрифта вокруг центра.
    scale = GRID / LIVE
    center = UPEM / 2
    transform = (scale, 0, 0, scale, center - center * scale, center - center * scale)

    glyph_order = [".notdef"]
    glyphs = {".notdef": TTGlyphPen(None).glyph()}
    cmap = {}
    codes_by_name = {}
    glyph_of = {}
    for index, (name, fluent, style) in enumerate(rows):
        source_name = f"ic_fluent_{fluent}_{GRID}_{style}"
        font, glyph_set, source_cmap, codes = fonts[style]
        if source_name not in codes:
            sys.exit(f"В Fluent UI System Icons нет значка {source_name} (для {name})")
        key = (fluent, style)
        if key not in glyph_of:
            pen = TTGlyphPen(None)
            glyph_set[source_cmap[codes[source_name]]].draw(TransformPen(pen, transform))
            glyph_name = f"{fluent}.{style}"
            glyphs[glyph_name] = pen.glyph()
            glyph_order.append(glyph_name)
            glyph_of[key] = glyph_name
        code = FIRST_CODE + index
        cmap[code] = glyph_of[key]
        codes_by_name[name] = (code, source_name)

    builder = FontBuilder(UPEM, isTTF=True)
    builder.setupGlyphOrder(glyph_order)
    builder.setupCharacterMap(cmap)
    builder.setupGlyf(glyphs)
    glyf = builder.font["glyf"]
    metrics = {}
    for glyph_name in glyph_order:
        glyph = glyf[glyph_name]
        glyph.recalcBounds(glyf)
        metrics[glyph_name] = (UPEM, getattr(glyph, "xMin", 0) if glyph.numberOfContours else 0)
    builder.setupHorizontalMetrics(metrics)
    # Высота строки ровно в размер шрифта: значок стоит по центру своего поля,
    # а не опускается к базовой линии, как буква.
    builder.setupHorizontalHeader(ascent=UPEM, descent=0, lineGap=0)
    builder.setupNameTable({
        "familyName": FAMILY,
        "styleName": "Regular",
        "uniqueFontIdentifier": "NexusPDF Icons Regular 1.0",
        "fullName": "NexusPDF Icons Regular",
        "psName": "NexusPDFIcons-Regular",
        "version": "Version 1.0",
        "copyright": "Glyphs from Fluent UI System Icons, Copyright (c) 2020 Microsoft Corporation, MIT License",
        "licenseDescription": "MIT License",
        "licenseInfoURL": "https://github.com/microsoft/fluentui-system-icons/blob/main/LICENSE",
    })
    builder.setupOS2(sTypoAscender=UPEM, sTypoDescender=0, sTypoLineGap=0,
                     usWinAscent=UPEM, usWinDescent=0, achVendID="NXPD", fsType=0,
                     usWeightClass=400)
    builder.setupPost()
    builder.updateHead(created=TIMESTAMP, modified=TIMESTAMP)
    builder.font.recalcTimestamp = False
    FONT_OUT.parent.mkdir(parents=True, exist_ok=True)
    builder.save(FONT_OUT)

    lines = [
        "// <auto-generated>",
        "// Создано tools/icons/build_icons.py из tools/icons/icons.tsv. Руками не править:",
        "// добавьте строку в icons.tsv и запустите скрипт — он пересоберёт и шрифт.",
        "// </auto-generated>",
        "namespace NexusPdf.Ux;",
        "",
        "/// <summary>",
        "/// Значки программы — символы шрифта «NexusPDF Icons» (Assets/Fonts/NexusPdfIcons.ttf),",
        "/// собранного из Fluent UI System Icons (Microsoft, MIT). Имя говорит, что значок",
        "/// значит в программе; в комментарии — исходный значок набора.",
        "/// </summary>",
        "public static class Icons",
        "{",
        f"    /// <summary>Имя семейства шрифта значков.</summary>",
        f"    public const string FontFamilyName = \"{FAMILY}\";",
    ]
    for name, (code, source_name) in codes_by_name.items():
        lines.append("")
        lines.append(f"    /// <summary>{source_name}</summary>")
        lines.append(f"    public const string {name} = \"\\u{code:04X}\";")
    # Пары «Имя» / «ИмяOn»: залитый вариант для выбранного состояния.
    pairs = [(name, name + "On") for name in codes_by_name if name + "On" in codes_by_name]
    lines += [
        "",
        "    /// <summary>",
        "    /// Значок для выбранного состояния: у значков с парой «…On» — залитый",
        "    /// вариант (так Windows 11 показывает выбранный пункт навигации), у",
        "    /// остальных — сам значок.",
        "    /// </summary>",
        "    public static string Selected(string icon) => icon switch",
        "    {",
    ]
    lines += [f"        {name} => {selected}," for name, selected in pairs]
    lines += ["        _ => icon,", "    };", "}"]
    CS_OUT.write_text("\ufeff" + "\n".join(lines) + "\n", encoding="utf-8")
    print(f"{len(rows)} значков, {len(glyph_order) - 1} глифов → {FONT_OUT.relative_to(ROOT)}, {CS_OUT.relative_to(ROOT)}")


if __name__ == "__main__":
    main()
