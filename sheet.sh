#!/usr/bin/env bash
# Stock | mod rows for the named scenes: ./sheet.sh <output-name> <file.jpg> <scene>...
set -eu
cd "$(dirname "$0")/shots/$1"; out=$2; shift 2
for n in "$@"; do magick "$n-stock.png" "$n-mod.png" -resize 960x +append miff:-; done | magick - -append -quality 86 "$out"
