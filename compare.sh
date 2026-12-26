#!/usr/bin/env bash
# Sheets per scene, top: stock | mod, bottom: AO buffer | GI buffer. ./compare.sh <output-name>
# Needs a capture made with REGRAPHICED_DEBUG=1 ./shots.sh <output-name>.
set -eu
cd "$(dirname "$0")/shots/$1"
for s in *-stock.png; do n=${s%-stock.png}
  magick \( "$s" "$n-mod.png" -resize 960x +append \) \( "$n-ao.png" "$n-gi.png" -resize 960x +append \) -append -quality 88 "cmp-$n.jpg"
done
