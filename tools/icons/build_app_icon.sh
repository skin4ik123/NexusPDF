#!/usr/bin/env bash
# Собирает значок программы из SVG: app.ico (16–256 px) для программы и
# установщика и app-256.png для стартового экрана.
# Крупные размеры (40 px и больше) — полный рисунок: лист и «N» из узлов;
# мелкие (32 px и меньше) — упрощённый: на 16 px узлы превращаются в кашу.
# Нужны rsvg-convert (librsvg) и ImageMagick 7 (magick).
# Запуск из корня репозитория:  tools/icons/build_app_icon.sh
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
src="$root/src/NexusPdf.App.Desktop/Assets/AppIcon"
out="$root/src/NexusPdf.App.Desktop/Assets"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

for size in 16 20 24 32; do
  rsvg-convert -w "$size" -h "$size" "$src/app-icon-small.svg" -o "$tmp/$size.png"
done
for size in 40 48 64 256; do
  rsvg-convert -w "$size" -h "$size" "$src/app-icon.svg" -o "$tmp/$size.png"
done

# Кадры — PNG внутри ICO (Windows Vista и новее), от крупного к мелкому:
# так их читают и Windows, и WiX. Без метаданных: одинаковый рисунок —
# одинаковый файл.
for size in 256 64 48 40 32 24 20 16; do
  magick "$tmp/$size.png" -strip -define png:exclude-chunks=date,time "$tmp/c$size.png"
done
python3 - "$tmp" "$out/app.ico" <<'PY'
import struct, sys
tmp, target = sys.argv[1], sys.argv[2]
sizes = [256, 64, 48, 40, 32, 24, 20, 16]
frames = [open(f"{tmp}/c{s}.png", "rb").read() for s in sizes]
header = struct.pack("<HHH", 0, 1, len(frames))
offset = 6 + 16 * len(frames)
entries = b""
for size, data in zip(sizes, frames):
    entries += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(data), offset)
    offset += len(data)
open(target, "wb").write(header + entries + b"".join(frames))
PY
cp "$tmp/c256.png" "$out/app-256.png"
cp "$out/app.ico" "$root/installer/Assets/app.ico"
echo "app.ico, app-256.png, installer/Assets/app.ico"
