"""Adds the player, tools, equipment, vehicles' parts, the Cyclops and creatures to manifest.tsv.
gear.py <game folder>. Needs UnityPy. Reads the game, never writes to it.
Textures of 2048 and up stay as they are: four times that would cost too much memory for what it shows.
The colour of big creatures is the exception. The mod loads those 4096 files only on cards with 10 GB or more."""
import collections, glob, os, re, sys
from multiprocessing import Pool
import UnityPy
HERE = os.path.dirname(os.path.abspath(__file__))
WANT = re.compile(r'^(player_|scubamask|air_bladder|battery|beacon|builder|compass$|constructor_01|cyclops_|decoy|diamond_knife|dive_reel|engine_power_cell|'
                  r'exosuit_|fire_extinguisher|firstaidkit|flare(_normal)?$|flashlight|gravsphere|high_capacity_tank|knife_|laser_cutter|led_light|oxygen_tank|pda|'
                  r'power_cell|propulsion_cannon|repulsion_cannon|scanner|seaglide|seamoth_|stasis_rifle|submarine_|terraformer|transfuser|water_bottle|welder)', re.I)
CREATURE = re.compile(r'^(reaper_leviathan|reefback_|(sea_)?leviathan_01|sea_dragon_01|sea_treader_01|gasopod|crab_squid|crab_snake(_normal)?$|bone_shark|stalker|spine_eel|'
                      r'sand_shark|ghost_ray|jelly_ray|rabbit_ray|cave_crawler_0|shuttle_crawler|biter_fish|crash(_normal)?$|mesmer|oculus_0|lava_larva_0|cute_fish|'
                      r'(airsack|hole|hover|small)_fish|starfish|warper_entrails|floater_small)', re.I)
SKIP = re.compile(r'damaged|abandoned|fragments|crashed|rusted|_damage|display|screen|gauges|glass|(?<!arms)(?<!body)_spec$|leak|ping|_grill_', re.I)


def scan(a):
    game, path = a
    tex, slots = [], []
    for o in UnityPy.load(path).objects:
        f = o.assets_file
        if o.type.name == 'Texture2D':
            t = o.read()
            tex.append((f.name.lower(), o.path_id, t.m_Name, t.m_Width, t.m_Height, os.path.relpath(path, game)))
        elif o.type.name == 'Material':
            for slot, v in o.read_typetree()['m_SavedProperties']['m_TexEnvs']:
                r = v['m_Texture']
                if r['m_PathID']:
                    owner = f.name if r['m_FileID'] == 0 else f.externals[r['m_FileID'] - 1].path.split('/')[-1]
                    slots.append((owner.lower(), r['m_PathID'], slot))
    return tex, slots


if __name__ == '__main__':
    data = os.path.join(sys.argv[1], 'Subnautica_Data')
    files = sorted(glob.glob(data + '/StreamingAssets/aa/**/*.bundle', recursive=True)) + [data + '/resources.assets']
    used, tex = collections.defaultdict(set), []
    with Pool(4) as pool:
        for t, s in pool.imap(scan, [(data, f) for f in files], 8):
            tex += t
            for owner, pid, slot in s: used[owner, pid].add(slot)
    path = os.path.join(HERE, 'manifest.tsv')
    have = {tuple(l.split('\t')[:3]) for l in open(path)}
    rows = []
    for owner, pid, name, w, h, f in tex:
        k, slot, big = (name, str(w), str(h)), used[owner, pid], max(w, h)
        if k in have or not (WANT.search(name) or CREATURE.search(name)) or SKIP.search(name) or not slot & {'_MainTex', '_BumpMap'}: continue
        if big > 2048 or big == 2048 and not (CREATURE.search(name) and '_MainTex' in slot) or big < 128 or any(v & (v - 1) for v in (w, h)): continue
        have.add(k)
        rows.append([*k, f, str(pid), 'up', '4' if big <= 256 else '2', 'normal' if '_BumpMap' in slot else 'color'])
    with open(path, 'a') as out:
        for r in sorted(rows): out.write('\t'.join(r) + '\n')
    print(len(rows), 'added,', round(sum(int(r[1]) * int(r[2]) * int(r[6]) ** 2 for r in rows) * 4 / 3 / 2 ** 20), 'MB')
