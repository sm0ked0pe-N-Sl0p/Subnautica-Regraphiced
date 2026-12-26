#!/usr/bin/env bash
# Build dist/Regraphiced-texture-tool.zip: Python, its libraries and the upscaler for Windows (and Proton), so players
# need to install nothing. Everything comes from python.org, PyPI and the Real-ESRGAN releases.
set -eu
P=$(cd "$(dirname "$0")/.." && pwd); C=$P/dl/toolsrc; T=$(mktemp -d); trap 'rm -rf "$T"' EXIT
mkdir -p "$C" "$P/dist"; cd "$C"
get() { [ -f "$1" ] || curl -sfL -A generic-client -o "$1" "$2"; echo "$3  $1" | sha256sum -c --quiet; }
get python-3.12.10-embed-amd64.zip https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip \
  4acbed6dd1c744b0376e3b1cf57ce906f9dc9e95e68824584c8099a63025a3c3
get realesrgan-ncnn-vulkan-20220424-windows.zip https://github.com/xinntao/Real-ESRGAN/releases/download/v0.2.5.0/realesrgan-ncnn-vulkan-20220424-windows.zip \
  abc02804e17982a3be33675e4d471e91ea374e65b70167abc09e31acb412802d
W="$C/wheels"   # numpy 2 needs a C function that Wine lacks
[ -d "$W" ] || ${PYTHON:-python3} -m pip download -q --no-deps --only-binary=:all: --platform win_amd64 --python-version 3.12 -d "$W" \
  UnityPy==1.25.2 numpy==1.26.4 etcpak==0.9.15 pillow==13.0.0 archspec==0.2.9 astc_encoder_py==0.1.12 attrs==26.1.0 \
  brotli==1.2.1 fsspec==2026.9.0 lz4==4.4.5 texture2ddecoder==1.0.6
mkdir -p "$T/python/lib" "$T/upscaler/models"
unzip -q python-*.zip -d "$T/python"
for w in "$W"/*.whl; do unzip -qo "$w" -d "$T/python/lib"; done
printf 'python312.zip\n.\nlib\n' > "$T/python/python312._pth"
find "$T/python/lib" -type d \( -name tests -o -name test \) -prune -exec rm -rf {} +
unzip -qj realesrgan*.zip realesrgan-ncnn-vulkan.exe vcomp140.dll README_windows.md -d "$T/upscaler"
unzip -qj realesrgan*.zip 'models/realesrgan-x4plus.*' -d "$T/upscaler/models"
cat > "$T/LICENSES.txt" <<'L'
Third-party software, unmodified. Licence texts are in python/LICENSE.txt and in each python/lib/*.dist-info folder.
Python 3.12 (PSF)                          https://www.python.org
UnityPy (MIT), numpy (BSD), pillow (MIT-CMU), etcpak (MIT), lz4 (BSD), brotli (MIT), attrs (MIT), fsspec (BSD),
archspec (Apache-2.0/MIT), astc-encoder-py (MIT), texture2ddecoder (MIT)            https://pypi.org
realesrgan-ncnn-vulkan (MIT) and the realesrgan-x4plus model (BSD-3-Clause)         https://github.com/xinntao/Real-ESRGAN
L
rm -f "$P/dist/Regraphiced-texture-tool.zip"
(cd "$T" && zip -qrX "$P/dist/Regraphiced-texture-tool.zip" .)
ls -l "$P/dist/Regraphiced-texture-tool.zip"; sha256sum "$P/dist/Regraphiced-texture-tool.zip"
