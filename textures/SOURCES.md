# Texture sources

Scans, all from ambientCG (https://ambientcg.com), licence CC0 1.0 (public domain, https://docs.ambientcg.com/license/):

| Game texture | Scan | Page |
|---|---|---|
| `sand_02` and its normal map | Ground033 | https://ambientcg.com/view?id=Ground033 |
| `ground_01` and its normal map | Gravel032 | https://ambientcg.com/view?id=Gravel032 |
| `land_ground_01` and its normal map | Ground067 | https://ambientcg.com/view?id=Ground067 |
| `land_ground_02` and its normal map | Ground062L | https://ambientcg.com/view?id=Ground062L |
| `lost_river_ground_04` and its normal map | Rock014 | https://ambientcg.com/view?id=Rock014 |
| `kelp_blood_02` and its normal map | Rock016 | https://ambientcg.com/view?id=Rock016 |

From each scan come fine colour grain, bumps and roughness. Large-scale colour and the blend channel come from the
game's own texture, so the baked files are derived from the game and must not be distributed.

Every other entry in `manifest.tsv` is the game's own texture, upscaled on the player's machine with Real-ESRGAN
(https://github.com/xinntao/Real-ESRGAN, BSD-3-Clause). Not distributed either.
