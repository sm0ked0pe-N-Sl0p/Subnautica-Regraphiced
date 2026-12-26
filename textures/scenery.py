"""Writes manifest.tsv from an index of the game's textures and the material dumps of scouting runs.
scenery.py <index.json> <minimum screen weight> <materials.tsv>..."""
import collections, json, re, sys, os
HERE = os.path.dirname(os.path.abspath(__file__))
# game texture stem: (ambientCG material, normal strength against the original)
CC0 = json.load(open(HERE + '/cc0.json'))
SKIP = re.compile(r'lightmap|cloud|noise|flare|smoke|bubble|_mask|illum|_sig$|_spec$|spec$|billboard|sheet|caustic|sky|ramp|gradient|lut|font|logo|ui_|hud|x_|fx_|player_', re.I)
# Things that are often on screen in play but not in the scouting shots.
EXTRA = re.compile(r'^(submersible_seamoth|exosuit_01|seaglide_01|cyclops_(submarine|exterior)|base_(interior|exterr?ior|hull|foundation)|moon_pool|life_pod|large_room|solar_panel|constructor_01|reefback|reaper_leviathan|stalker|bone_shark|crab_?squid|crab_snake|sea_treader|sea_dragon|ghost_(leviathan|ray)|spine_eel|warper|peeper|boomerang|holefish|garryfish|gasopod|sandshark|metal_wreckage|starship_cargo|tropical_plant|land_(tree|plant))', re.I)
PROPS = {'_MainTex', '_BumpMap', '_CapTexture', '_SideTexture', '_CapBumpMap', '_SideBumpMap'}
index = {}
for x in json.load(open(sys.argv[1])):
    index.setdefault((x[0], x[1], x[2]), x)
weight = collections.Counter()
normals = set()
for p in sys.argv[3:]:
    for l in open(p):
        f = l.rstrip('\n').split('\t')
        if f[0] == 'view' and f[5] in PROPS and ('MarmosetUBER' in f[4] or 'riplanar' in f[4] or 'Grass' in f[4] or 'Decal' in f[4]) and 'LavaFlow' not in f[4]:
            weight[f[6], int(f[7]), int(f[8])] += float(f[1])
            if 'Bump' in f[5]: normals.add(f[6])
reject = {l.strip() for l in open(HERE + '/reject.txt')} if os.path.exists(HERE + '/reject.txt') else set()
for k in index:
    if k not in weight and EXTRA.search(k[0]) and 256 <= max(k[1:]) <= 1024:
        weight[k] = float(sys.argv[2])
        if re.search(r'_n(ormal)?$|_mormal$', k[0], re.I): normals.add(k[0])
rows = []
for k, w in weight.most_common():
    x = index.get(k)
    stem = re.sub(r'_[nm]ormal$', '', k[0], flags=re.I).lower()
    cc = CC0.get(stem)
    if not x or stem in reject or (w < float(sys.argv[2]) and not cc) or SKIP.search(k[0]): continue
    if cc: kind, arg = 'cc0', ':'.join(map(str, cc))
    else:
        big = max(k[1:])
        # Two-times only, small ones four: anything past 2048 costs too much memory.
        if big >= 2048 or big < 128 or any(v & (v - 1) for v in k[1:]): continue
        kind, arg = 'up', '4' if big <= 256 else '2'
    rows.append([*map(str, k), x[9], str(x[10]), kind, arg, 'normal' if k[0] in normals else 'color'])
def size(r):
    n = 2048 * 2048 if r[5] == 'cc0' else int(r[1]) * int(r[2]) * int(r[6]) ** 2
    return n * 4 / 3
print(len(rows), 'textures', round(sum(map(size, rows)) / 2 ** 20), 'MB', collections.Counter(r[5] for r in rows))
open(HERE + '/manifest.tsv', 'w').write('# name\twidth\theight\tbundle\tpath id\tkind\targ\trole\n' + ''.join('\t'.join(r) + '\n' for r in rows))
