#!/usr/bin/env python3
"""Builds the mod's texture files from the player's own game install and CC0 scans.

  bake.py <game folder> <realesrgan-ncnn-vulkan binary> <output folder> [name filter]

Needs: pip install UnityPy numpy etcpak pillow, and realesrgan-ncnn-vulkan from
https://github.com/xinntao/Real-ESRGAN/releases. Reads the game, never writes to it.
manifest.tsv columns: name, width, height, bundle, path id, kind, arg, role (color or normal)
  kind cc0:  arg is the ambientCG material whose folder is in cc0/, then normal strength against the original
  kind up:   AI upscale, arg is the factor
Output .rgt: magic, format (0 BC7, 1 BC3), width, height, mip count, then raw mip data.
"""
import io, os, struct, subprocess, sys, tempfile, urllib.request, zipfile
from concurrent.futures import ThreadPoolExecutor
import etcpak, numpy as np, UnityPy
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
PAD = 16


def fit(a, w, h):
    """Resize a float HxWxC array, wrapping at the edges so tiles stay seamless."""
    H, W = a.shape[:2]
    p = 8
    a = np.pad(a, ((p, p), (p, p), (0, 0)), mode='wrap')
    sx, sy = w / W, h / H
    box = (p, p, p + W, p + H)
    out = [np.asarray(Image.fromarray(a[..., c].astype(np.float32), 'F').resize((w, h), Image.LANCZOS, box=box)) for c in range(a.shape[2])]
    return np.stack(out, -1)


def to_linear(c): return np.where(c <= 0.04045, c / 12.92, ((np.maximum(c, 0) + 0.055) / 1.055) ** 2.4)
def to_srgb(c): return np.where(c <= 0.0031308, c * 12.92, 1.055 * np.maximum(c, 1e-9) ** (1 / 2.4) - 0.055)


def unit(n): return n / np.maximum(np.linalg.norm(n, axis=-1, keepdims=True), 1e-6)


def decode_normal(a):
    """Game normals keep x in alpha and y in green."""
    xy = np.stack([a[..., 3], a[..., 1]], -1) * 2 - 1
    return np.concatenate([xy, np.sqrt(np.clip(1 - (xy ** 2).sum(-1, keepdims=True), 0, 1))], -1)


def encode_normal(n):
    n = unit(n) * 0.5 + 0.5
    one = np.ones_like(n[..., 0])
    return np.stack([one, n[..., 1], one, n[..., 0]], -1)


def save(path, img, normal):
    h, w = img.shape[:2]
    mips, data = 0, b''
    cur = decode_normal(img) if normal else np.concatenate([to_linear(img[..., :3]), img[..., 3:]], -1)
    while True:
        px = encode_normal(cur) if normal else np.concatenate([to_srgb(cur[..., :3]), cur[..., 3:]], -1)
        H, W = px.shape[:2]
        b = (np.clip(px, 0, 1) * 255 + 0.5).astype(np.uint8)
        if W < 4 or H < 4: b = np.tile(b, (4 // min(H, 4), 4 // min(W, 4), 1))[:max(H, 4), :max(W, 4)]
        raw = b.tobytes()
        data += etcpak.compress_bc3(raw, b.shape[1], b.shape[0]) if normal else etcpak.compress_bc7(raw, b.shape[1], b.shape[0])
        mips += 1
        if W == 1 and H == 1: break
        if W > 1: cur = (cur[:, ::2] + cur[:, 1::2]) / 2
        if H > 1: cur = (cur[::2] + cur[1::2]) / 2
        if normal: cur = unit(cur)
    with open(path, 'wb') as f:
        f.write(struct.pack('<4siiii', b'RGT1', 1 if normal else 0, w, h, mips) + data)


def mean(a): return a.mean((0, 1), dtype=np.float64).astype(np.float32)   # float32 sums drift badly over millions of pixels
def std(a): return a.std((0, 1), dtype=np.float64).astype(np.float32)


def transfer(src, ref):
    """Fine detail from src; colour and large shapes from ref, so the surface keeps its identity."""
    h, w = src.shape[:2]
    low = lambda a: fit(fit(a, 96, 96), w, h)
    big = fit(ref, w, h)
    base, fine = low(big), src - low(src)
    # One gain for all channels, or grey grain turns into coloured speckle.
    gain = np.sqrt((std(big - base) ** 2).mean() / ((std(fine) ** 2).mean() + 1e-8))
    return base + fine * min(gain, 3)


def fetch(mat):
    d = os.path.join(HERE, 'cc0', mat)
    if os.path.exists(d + '/rough.jpg'): return
    print('downloading', mat, 'from ambientCG', flush=True)
    req = urllib.request.Request(f'https://ambientcg.com/get?file={mat}_2K-JPG.zip', headers={'User-Agent': 'texture-tool/1.0'})
    z = zipfile.ZipFile(io.BytesIO(urllib.request.urlopen(req, timeout=120).read()))
    os.makedirs(d, exist_ok=True)
    for theirs, ours in (('AmbientOcclusion', 'ao'), ('Color', 'color'), ('NormalDX', 'normal'), ('Roughness', 'rough')):
        n = f'{mat}_2K-JPG_{theirs}.jpg'
        if n in z.namelist(): open(f'{d}/{ours}.jpg', 'wb').write(z.read(n))


def bake_cc0(orig, arg, normal):
    mat, strength = arg.split(':')
    d = os.path.join(HERE, 'cc0', mat)
    load = lambda k: np.asarray(Image.open(os.path.join(d, k + '.jpg')).convert('RGB').resize((2048, 2048)), np.float32) / 255
    if normal:
        n = load('normal') * 2 - 1
        ref = decode_normal(orig)
        n = n - np.array([*mean(n)[:2], 0], np.float32)
        k = std(ref[..., :2]).mean() / (std(n[..., :2]).mean() + 1e-5) * float(strength)
        n = np.concatenate([n[..., :2] * k, np.maximum(n[..., 2:], 0.2)], -1)
        # DirectX scans and the game's maps disagree on the sign of y.
        n[..., 1] *= -1
        return encode_normal(n)
    c = load('color')
    if os.path.exists(os.path.join(d, 'ao.jpg')): c = c * (0.4 + 0.6 * load('ao'))
    c = np.clip(transfer(c, orig[..., :3]), 0, 1)
    # Terrain blends its layers by this channel as well as shining by it, so its shape must stay the original's.
    gloss = fit(orig[..., 3:], 2048, 2048)
    fine = 1 - load('rough')[..., :1]
    gloss = gloss + (fine - mean(fine)) * 0.15
    return np.concatenate([c, np.clip(gloss, 0, 1)], -1)


def finish_upscale(orig, big, factor, normal):
    h, w = orig.shape[0] * factor, orig.shape[1] * factor
    p = PAD * 4
    big = big[p:-p, p:-p]
    soft = fit(orig, w, h)
    if normal:
        up = fit(big * 2 - 1, w, h)
        ref = decode_normal(orig)
        up = up + fit(ref - fit(up, orig.shape[1], orig.shape[0]), w, h)
        return encode_normal(up)
    up = fit(big, w, h)
    # Shrunk to half the original's size, the result must equal the original: palette and layout stay
    # honest, while the game's 4-pixel compression blocks may be cleaned away.
    hw, hh = max(orig.shape[1] // 2, 8), max(orig.shape[0] // 2, 8)
    ref = fit(orig[..., :3], hw, hh)
    for _ in range(3): up = up + fit(ref - fit(up, hw, hh), w, h)
    return np.clip(np.concatenate([up, soft[..., 3:]], -1), 0, 1)


def main():
    game, esrgan, out = sys.argv[1:4]
    want = sys.argv[4] if len(sys.argv) > 4 else ''
    data = os.path.join(game, 'Subnautica_Data')
    os.makedirs(out, exist_ok=True)
    rows = [l.rstrip('\n').split('\t') for l in open(os.path.join(HERE, 'manifest.tsv')) if l.strip() and not l.startswith('#')]
    # Named after the original's size too: different textures sometimes share a name.
    target = lambda r: os.path.join(out, f'{r[0]}_{r[1]}x{r[2]}.rgt')
    rows = [r for r in rows if want in r[0] and not os.path.exists(target(r))]
    rows.sort(key=lambda r: r[3])
    print(len(rows), 'to bake', flush=True)
    for m in {r[6].split(':')[0] for r in rows if r[5] == 'cc0'}: fetch(m)
    env_path, env = None, None
    for start in range(0, len(rows), 40):
        batch, jobs = rows[start:start + 40], []
        with tempfile.TemporaryDirectory() as t:
            os.makedirs(t + '/in'); os.makedirs(t + '/out')
            for n, r in enumerate(batch):
                if env_path != r[3]: env_path, env = r[3], UnityPy.load(os.path.join(data, r[3]))
                obj = next((o for o in env.objects if o.path_id == int(r[4]) and o.type.name == 'Texture2D'), None)
                # UnityPy flips to top-down; the game and this file format are bottom-up.
                img = obj.read().image.convert('RGBA') if obj else None
                if img is None or img.size != (int(r[1]), int(r[2])): print('SKIP: not in this game build:', r[0]); continue
                a = np.asarray(img, np.float32) / 255
                jobs.append((n, r, a))
                if r[5] == 'up':
                    rgb = decode_normal(a) * 0.5 + 0.5 if r[7] == 'normal' else a[..., :3]
                    rgb = np.pad(rgb, ((PAD, PAD), (PAD, PAD), (0, 0)), mode='wrap')
                    Image.fromarray((np.clip(rgb, 0, 1) * 255 + 0.5).astype(np.uint8)).save(f'{t}/in/{n}.png')
            if os.listdir(t + '/in'):
                subprocess.run([os.path.abspath(esrgan), '-i', t + '/in', '-o', t + '/out', '-n', 'realesrgan-x4plus', '-m', os.path.join(os.path.dirname(os.path.abspath(esrgan)), 'models')],
                               check=True, stderr=subprocess.DEVNULL)

            def work(j):
                n, r, a = j
                normal = r[7] == 'normal'
                if r[5] == 'cc0': img = bake_cc0(a, r[6], normal)
                else: img = finish_upscale(a, np.asarray(Image.open(f'{t}/out/{n}.png').convert('RGB'), np.float32) / 255, int(r[6]), normal)
                if os.environ.get('PREVIEW'):
                    v = np.asarray(decode_normal(img) * 0.5 + 0.5 if normal else img[..., :3])
                    Image.fromarray((np.clip(v, 0, 1) * 255).astype(np.uint8)).save(os.path.join(os.environ['PREVIEW'], r[0] + '.png'))
                save(target(r) + '.part', img[::-1], normal)
                os.replace(target(r) + '.part', target(r))
            with ThreadPoolExecutor(4) as ex: list(ex.map(work, jobs))
        print(min(start + 40, len(rows)), 'done', flush=True)


if __name__ == '__main__': main()
