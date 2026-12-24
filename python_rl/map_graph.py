"""Static Imperial 2030 map topology and observation-index constants for GnnMaskablePolicy.

The territory order, nation order, and adjacency graph here mirror:
- Server/Services/Bots/Strategies/RLBotStrategy.cs (HomeProvinceIds, NeutralLandIds, SeaZoneIds)
- Server/Services/Bots/Strategies/RLStateEncoder.cs (3450-float observation layout)
- Shared/Constants/MapConnectivity.cs (Adjacency)

test_gnn_policy.py parses those C# source files directly and fails if this module ever drifts.
"""

from __future__ import annotations

import numpy as np

NATIONS: tuple[str, ...] = ("Russia", "China", "India", "Brazil", "USA", "Europe")
NUM_NATIONS = len(NATIONS)
HOME_PER_NATION = 4

HOME_PROVINCE_IDS: tuple[str, ...] = (
    # Russia (0..3)
    "Moscow", "Vladivostok", "Murmansk", "Novosibirsk",
    # China (4..7)
    "Beijing", "Shanghai", "Chongqing", "Urumqi",
    # India (8..11)
    "NewDelhi", "Mumbai", "Kolkata", "Chennai",
    # Brazil (12..15)
    "Brasilia", "RioDeJaneiro", "Manaus", "Fortaleza",
    # USA (16..19)
    "NewYork", "SanFrancisco", "NewOrleans", "Chicago",
    # Europe (20..23)
    "Berlin", "London", "Paris", "Rome",
)

NEUTRAL_LAND_IDS: tuple[str, ...] = (
    "Ukraine", "Korea", "Mongolia", "Kazakhstan",
    "Japan", "Turkey", "Guinea", "Quebec", "Mexico",
    "Colombia", "Afghanistan", "Alaska", "Canada", "Peru",
    "Argentina", "Iran", "North-Africa", "Nigeria", "Congo",
    "South-Africa", "East-Africa", "NearEast", "Indochina",
    "Indonesia", "Philippines", "Australia", "NewZealand",
)

SEA_ZONE_IDS: tuple[str, ...] = (
    "MediterraneanSea", "NorthAtlantic", "GulfOfGuinea",
    "NorthPacific", "SouthPacific", "SouthAtlantic",
    "CaribbeanSea", "SeaOfJapan", "ChinaSea",
    "TasmanSea", "IndianOcean",
)

ALL_TERRITORIES: tuple[str, ...] = HOME_PROVINCE_IDS + NEUTRAL_LAND_IDS + SEA_ZONE_IDS
NUM_HOME = len(HOME_PROVINCE_IDS)         # 24
NUM_NEUTRAL = len(NEUTRAL_LAND_IDS)       # 27
NUM_LAND = NUM_HOME + NUM_NEUTRAL         # 51
NUM_SEA = len(SEA_ZONE_IDS)               # 11
NUM_TERRITORIES = len(ALL_TERRITORIES)    # 62

TERRITORY_TO_INDEX: dict[str, int] = {tid: idx for idx, tid in enumerate(ALL_TERRITORIES)}

# Exact adjacency map mirroring Shared/Constants/MapConnectivity.cs.
ADJACENCY: dict[str, tuple[str, ...]] = {
    # North America
    "Alaska": ("NorthPacific", "Canada"),
    "Canada": ("Alaska", "Quebec", "NewYork", "Chicago", "SanFrancisco", "NorthPacific", "NorthAtlantic"),
    "Quebec": ("Canada", "NewYork", "NorthAtlantic"),
    "NewYork": ("Quebec", "Chicago", "Canada", "NewOrleans", "NorthAtlantic"),
    "Chicago": ("Canada", "NewYork", "NewOrleans", "SanFrancisco"),
    "SanFrancisco": ("Canada", "Chicago", "NewOrleans", "Mexico", "NorthPacific"),
    "NewOrleans": ("NewYork", "Chicago", "SanFrancisco", "Mexico", "CaribbeanSea"),
    "Mexico": ("SanFrancisco", "NewOrleans", "Colombia", "NorthPacific", "CaribbeanSea"),
    # South America
    "Colombia": ("Mexico", "Manaus", "Peru", "CaribbeanSea", "NorthPacific"),
    "Peru": ("Colombia", "Manaus", "Brasilia", "Argentina", "SouthPacific"),
    "Manaus": ("Colombia", "Peru", "Brasilia", "Fortaleza", "CaribbeanSea"),
    "Fortaleza": ("Manaus", "Brasilia", "RioDeJaneiro", "CaribbeanSea"),
    "Brasilia": ("Manaus", "Fortaleza", "RioDeJaneiro", "Argentina", "Peru"),
    "RioDeJaneiro": ("Fortaleza", "Brasilia", "Argentina", "SouthAtlantic"),
    "Argentina": ("RioDeJaneiro", "Brasilia", "Peru", "SouthPacific", "SouthAtlantic"),
    # Africa
    "North-Africa": ("Guinea", "Nigeria", "MediterraneanSea", "NorthAtlantic", "IndianOcean", "East-Africa", "NearEast"),
    "Guinea": ("North-Africa", "Nigeria", "NorthAtlantic", "GulfOfGuinea"),
    "Nigeria": ("North-Africa", "East-Africa", "Guinea", "Congo", "GulfOfGuinea"),
    "Congo": ("Nigeria", "South-Africa", "East-Africa", "GulfOfGuinea"),
    "South-Africa": ("Congo", "East-Africa", "IndianOcean", "GulfOfGuinea"),
    "East-Africa": ("South-Africa", "North-Africa", "Congo", "Nigeria", "IndianOcean"),
    # Europe
    "London": ("Paris", "NorthAtlantic"),
    "Paris": ("Berlin", "Rome", "London", "MediterraneanSea", "NorthAtlantic"),
    "Rome": ("Paris", "Berlin", "MediterraneanSea", "Turkey", "Ukraine"),
    "Berlin": ("Paris", "Rome", "Ukraine", "NorthAtlantic", "Murmansk"),
    "Ukraine": ("Moscow", "Berlin", "Murmansk", "Rome"),
    # Russia & Asia
    "Moscow": ("Ukraine", "Novosibirsk", "Murmansk", "Kazakhstan", "Turkey", "Iran"),
    "Murmansk": ("Moscow", "Novosibirsk", "NorthAtlantic", "Berlin", "Ukraine"),
    "Novosibirsk": ("Moscow", "Murmansk", "Vladivostok", "Kazakhstan", "Mongolia"),
    "Vladivostok": ("Novosibirsk", "Mongolia", "Beijing", "SeaOfJapan", "Korea"),
    "Mongolia": ("Novosibirsk", "Vladivostok", "Beijing", "Urumqi", "Kazakhstan"),
    "Kazakhstan": ("Moscow", "Novosibirsk", "Urumqi", "Mongolia", "Afghanistan"),
    "Urumqi": ("Kazakhstan", "Beijing", "Chongqing", "NewDelhi", "Mongolia", "Afghanistan"),
    "Korea": ("Beijing", "Vladivostok", "SeaOfJapan", "ChinaSea"),
    "Beijing": ("Urumqi", "Chongqing", "Shanghai", "Vladivostok", "Korea", "Mongolia", "ChinaSea"),
    "Shanghai": ("Beijing", "Chongqing", "ChinaSea"),
    "Chongqing": ("Beijing", "Shanghai", "Urumqi", "Kolkata", "Indochina"),
    # India & Middle East
    "NewDelhi": ("Kolkata", "Mumbai", "Urumqi", "Afghanistan"),
    "Mumbai": ("NewDelhi", "Kolkata", "Chennai", "Iran", "IndianOcean", "Afghanistan"),
    "Chennai": ("Mumbai", "Kolkata", "IndianOcean"),
    "Kolkata": ("NewDelhi", "Mumbai", "Chennai", "Chongqing", "Indochina", "IndianOcean"),
    "Iran": ("Turkey", "Afghanistan", "Mumbai", "IndianOcean", "NearEast", "Moscow"),
    "Afghanistan": ("Iran", "Kazakhstan", "Urumqi", "NewDelhi", "Mumbai"),
    "Turkey": ("Rome", "Moscow", "Iran", "NearEast", "MediterraneanSea"),
    "NearEast": ("Turkey", "Iran", "MediterraneanSea", "IndianOcean", "North-Africa"),
    # Oceania / SE Asia
    "Indochina": ("Kolkata", "Chongqing", "ChinaSea", "IndianOcean"),
    "Indonesia": ("ChinaSea", "IndianOcean", "TasmanSea"),
    "Philippines": ("ChinaSea",),
    "Japan": ("SeaOfJapan",),
    "Australia": ("TasmanSea",),
    "NewZealand": ("TasmanSea",),
    # Sea Regions
    "MediterraneanSea": ("NorthAtlantic", "IndianOcean", "Paris", "Rome", "Turkey", "North-Africa", "NearEast"),
    "NorthAtlantic": ("Canada", "NewYork", "Quebec", "Guinea", "North-Africa", "Paris", "London", "Berlin", "MediterraneanSea", "CaribbeanSea", "Murmansk", "GulfOfGuinea"),
    "IndianOcean": ("South-Africa", "East-Africa", "North-Africa", "Mumbai", "Chennai", "Kolkata", "Indonesia", "GulfOfGuinea", "Indochina", "ChinaSea", "Iran", "MediterraneanSea", "NearEast", "SouthAtlantic", "TasmanSea"),
    "SouthAtlantic": ("RioDeJaneiro", "Argentina", "IndianOcean", "GulfOfGuinea", "CaribbeanSea", "SouthPacific"),
    "NorthPacific": ("Alaska", "Canada", "SanFrancisco", "Mexico", "Colombia", "SeaOfJapan", "ChinaSea", "SouthPacific", "CaribbeanSea"),
    "SouthPacific": ("NorthPacific", "Peru", "Argentina", "TasmanSea", "ChinaSea", "SouthAtlantic"),
    "CaribbeanSea": ("NewOrleans", "Colombia", "Manaus", "Fortaleza", "NorthAtlantic", "SouthAtlantic", "Mexico", "GulfOfGuinea", "NorthPacific"),
    "SeaOfJapan": ("Vladivostok", "Japan", "NorthPacific", "Korea", "ChinaSea"),
    "ChinaSea": ("Shanghai", "Beijing", "Indochina", "Indonesia", "Korea", "Philippines", "SeaOfJapan", "IndianOcean", "SouthPacific", "NorthPacific", "TasmanSea"),
    "TasmanSea": ("Australia", "NewZealand", "SouthPacific", "Indonesia", "IndianOcean", "ChinaSea"),
    "GulfOfGuinea": ("Nigeria", "Guinea", "Congo", "South-Africa", "SouthAtlantic", "NorthAtlantic", "CaribbeanSea", "IndianOcean"),
}

# Exact offsets in RLStateEncoder.Encode (total 3,450 floats).
NATION_BLOCK_SIZE = 89
NATIONS_START = 0
NATIONS_END = NUM_NATIONS * NATION_BLOCK_SIZE  # 534
NATION_HOME_CITY_OFFSET = 3 + 9 * 7            # 66 (within each 89-float nation block: 4 home cities x 4 floats)

CURRENT_TURN_NATION_START = NATIONS_END        # 534 (6 one-hot floats: game.CurrentTurnNation)
CURRENT_TURN_NATION_END = NATIONS_END + NUM_NATIONS  # 540

GLOBAL_EARLY_START = NATIONS_END               # 534
GLOBAL_EARLY_END = 624                         # 90 floats

MAP_HOME_START = 624
MAP_HOME_STRIDE = 54                           # 6*(4 army + 1 hostile) + 6*4 fleet
MAP_HOME_END = MAP_HOME_START + NUM_HOME * MAP_HOME_STRIDE  # 1920

MAP_NEUTRAL_START = MAP_HOME_END               # 1920
MAP_NEUTRAL_STRIDE = 31                        # 6*4 army + 7 flag
MAP_NEUTRAL_END = MAP_NEUTRAL_START + NUM_NEUTRAL * MAP_NEUTRAL_STRIDE  # 2757

MAP_SEA_START = MAP_NEUTRAL_END                # 2757
MAP_SEA_STRIDE = 31                            # 6*4 fleet + 7 flag
MAP_SEA_END = MAP_SEA_START + NUM_SEA * MAP_SEA_STRIDE  # 3098

SELECTED_TERRITORY_START = 3098                # 62 floats
SELECTED_TERRITORY_END = 3160
MANEUVER_PHASE_START = 3160                    # 4 floats
MANEUVER_PHASE_END = 3164
INTEREST_OWED_START = 3164                     # 6 floats (per nation)
INTEREST_OWED_END = 3170
INVESTOR_PREVIEW_START = 3170                  # 2 floats
INVESTOR_PREVIEW_END = 3172                    # LegacySize

BATTLE_HEADER_START = 3172                     # 13 floats (active + 6 attacker + 6 defender)
BATTLE_HEADER_END = 3185
BATTLE_TERRITORY_START = 3185                  # 62 floats
BATTLE_TERRITORY_END = 3247

DECISION_KIND_START = 3247                     # 11 floats
DECISION_KIND_END = 3258

HOSTILITY_TERRITORY_START = 3258               # 62 floats
HOSTILITY_TERRITORY_END = 3320
SUBJECT_TAIL_START = 3320                      # 61 floats (stay + 54 trade-in + 6 swiss bank)
SUBJECT_TAIL_END = 3381

UNMOVED_TERRITORY_START = 3381                 # 62 floats
UNMOVED_TERRITORY_END = 3443

SEAT_BLOCK_START = 3443                        # 7 floats (6 seat order + player count)
SEAT_BLOCK_END = 3450

EXPECTED_STATE_SIZE = SEAT_BLOCK_END           # 3450
EXPECTED_ACTION_SIZE = 220

# Action-index partitions for GnnActionNet (total 220 discrete actions).
BOND_ACTION_START = 9                          # 54 actions: 6 nations x 9 costs -> [9, 63)
BOND_ACTION_END = 63
MANEUVER_SELECT_START = 64                     # 62 actions: territories 0..61 -> [64, 126)
MANEUVER_SELECT_END = 126
MANEUVER_MOVE_START = 127                      # 62 actions: territories 0..61 -> [127, 189)
MANEUVER_MOVE_END = 189

GLOBAL_ACTION_INDICES: tuple[int, ...] = (
    tuple(range(0, 9))            # 0..6 Rondel, 7 Fight, 8 Retreat
    + (63, 126)                   # 63 Pass, 126 Maneuver DoNotMove
    + tuple(range(189, 220))      # 189..219 Destroy/Keep/Import/Factory/FirstPlacement/Hostility/SwissBank/TradeIn
)


def build_home_by_id_to_home_province_indices() -> tuple[int, ...]:
    """Return length-24 index mapping from RLStateEncoder's HomeById-ordered city blocks to HomeProvinceIds order.

    In RLStateEncoder.Encode, each nation's 4 home cities at [n*89 + 66 : n*89 + 82] are sorted
    lexicographically by Territory.Id (HomeById), whereas HomeProvinceIds uses TerritoryData order.
    For each home province index h in 0..23, result[h] gives its flat slot in [0..23] of HomeById.
    """
    indices: list[int] = []
    for n_idx in range(NUM_NATIONS):
        nation_homes = HOME_PROVINCE_IDS[n_idx * HOME_PER_NATION : (n_idx + 1) * HOME_PER_NATION]
        sorted_homes = sorted(nation_homes)
        for tid in nation_homes:
            indices.append(n_idx * HOME_PER_NATION + sorted_homes.index(tid))
    return tuple(indices)


def build_static_territory_features() -> np.ndarray:
    """Return [62, 9] static node features: [is_home, is_neutral_land, is_sea, home_nation_onehot(6)]."""
    feats = np.zeros((NUM_TERRITORIES, 9), dtype=np.float32)
    for idx in range(NUM_TERRITORIES):
        if idx < NUM_HOME:
            feats[idx, 0] = 1.0
            feats[idx, 3 + (idx // HOME_PER_NATION)] = 1.0
        elif idx < NUM_LAND:
            feats[idx, 1] = 1.0
        else:
            feats[idx, 2] = 1.0
    return feats


def build_home_flag_control_features() -> np.ndarray:
    """Return [24, 7] fixed flag-control one-hot for home provinces (home nations own their own provinces)."""
    flags = np.zeros((NUM_HOME, NUM_NATIONS + 1), dtype=np.float32)
    for idx in range(NUM_HOME):
        flags[idx, idx // HOME_PER_NATION] = 1.0
    return flags


def _row_normalize(adj: np.ndarray) -> np.ndarray:
    deg = adj.sum(axis=1, keepdims=True)
    return np.divide(adj, deg, out=np.zeros_like(adj), where=deg > 0)


def build_typed_adjacencies() -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Build 4 row-normalized [62, 62] float32 adjacency matrices: (A_land, A_sea, A_coast, A_rail)."""
    a_land = np.zeros((NUM_TERRITORIES, NUM_TERRITORIES), dtype=np.float32)
    a_sea = np.zeros((NUM_TERRITORIES, NUM_TERRITORIES), dtype=np.float32)
    a_coast = np.zeros((NUM_TERRITORIES, NUM_TERRITORIES), dtype=np.float32)
    a_rail = np.zeros((NUM_TERRITORIES, NUM_TERRITORIES), dtype=np.float32)

    for src, neighbors in ADJACENCY.items():
        u = TERRITORY_TO_INDEX[src]
        u_is_sea = u >= NUM_LAND
        for dst in neighbors:
            v = TERRITORY_TO_INDEX[dst]
            v_is_sea = v >= NUM_LAND
            if not u_is_sea and not v_is_sea:
                a_land[u, v] = 1.0
                a_land[v, u] = 1.0
            elif u_is_sea and v_is_sea:
                a_sea[u, v] = 1.0
                a_sea[v, u] = 1.0
            else:
                a_coast[u, v] = 1.0
                a_coast[v, u] = 1.0

    # Rail edges connect each nation's 4 home provinces to one another (free rail movement).
    for n_idx in range(NUM_NATIONS):
        base = n_idx * HOME_PER_NATION
        for a in range(HOME_PER_NATION):
            for b in range(HOME_PER_NATION):
                if a != b:
                    a_rail[base + a, base + b] = 1.0

    return (
        _row_normalize(a_land),
        _row_normalize(a_sea),
        _row_normalize(a_coast),
        _row_normalize(a_rail),
    )
