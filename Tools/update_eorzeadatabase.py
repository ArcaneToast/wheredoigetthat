#!/usr/bin/env python3
"""
Add new items to Data/eorzeadatabase.json and give them a rarity and source.

Run this after a game patch. It:
  1. downloads the game's Item sheet and finds item ids that are not in the database yet,
  2. adds them, and fills in rarity and source using the rules below and Tools/eorzea_rules.json.

Items already in the database are never changed (they carry all the hand edits), with one exception:
move_existing in the rules file moves old items to a new source when the game starts selling them for
another currency (e.g. old tomestone gear moving to the hunt vendors). Only the source changes, never the rarity.
Use --audit to see where the rules disagree with the current database, without changing anything.

Data used (downloaded into Tools/cache/ and reused; pass --refresh after a patch):
  * xivapi/ffxiv-datamining (the game's own sheets): Item, ItemUICategory, ItemAction, Quest, Recipe, FishParameter
  * ffxiv-teamcraft's extracted data: duty drops, shops, recipes, gathering nodes, fishing, FATEs,
    ventures, coffers/containers, Mog Station, achievements.

How an item is classified (first matching step wins for the source):
  * name_rules in eorzea_rules.json (forced source/rarity/comment).
  * Materia: Vendor, Average.
  * Otherwise every place the item comes from is collected, and the first one in source_priority wins:
      - Mog Station -> Promotional; duty drops -> Ultimate / Savage / Extreme / Raid / V&C / Deep Dungeon / ...
      - bought with a currency -> that currency's source (tomestones, PvP marks, MGP, Eureka/Bozja/Occult Crescent
        currencies, Irregular Tomestones -> Moogle Treasure Trove, hunt seals and Sacks of Nuts -> The Hunt,
        raid tokens -> that raid)
      - purple (relic) weapons and tools -> Relic Quest
      - out of a container: Timeworn maps -> Treasure Map, deep dungeon sacks -> Deep Dungeon,
        lockboxes and logograms -> Field Operation, Triad card packs -> Golden Saucer,
        any other coffer -> the coffer's own source
      - FATE drops -> FATE, or Field Operation when the FATE is in a field op zone (Eureka, Bozja, Zadnor, Occult Crescent)
      - quests, crafting, gil vendors, gathering, ventures, ...
  * Rarity starts from rarity_by_source, then:
      - gathered: Inferior, or Good for rare items (hidden items, timed/legendary nodes, hidden fish);
        crystals stay Inferior
      - treasure map loot: mounts Superb, glamour crafting materials (cloth/leather/metal/lumber)
        Excellent, vendor-sold or common mob materials Average, everything else Good
      - mounts from Extreme trials, Savage, maps, deep dungeons, field ops and V&C: at least Superb
      - weapons crafted from an Extreme trial drop: Crafted, Excellent
      - "Augmented X": at least as high as X (one higher for field operation gear)
      - purple (relic) weapons and tools: always Superb
      - name_rules rarity, if set, overrides all of this.

Usage (from the plugin folder):
  py Tools/update_eorzeadatabase.py            # preview -> Data/eorzeadatabase.generated.json,
                                               #   Tools/update_report.txt and Tools/new_items_review.csv
  py Tools/update_eorzeadatabase.py --write    # update Data/eorzeadatabase.json (backed up to Tools/backups/ first)
  py Tools/update_eorzeadatabase.py --refresh  # re-download the game data (do this after every patch)
  py Tools/update_eorzeadatabase.py --audit    # list where the rules disagree with the database -> Tools/audit.csv

Needs only Python 3.8+ (no extra packages).
"""

import argparse
import collections
import csv
import datetime
import io
import json
import re
import shutil
import urllib.request
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent
PLUGIN_DIR = TOOLS_DIR.parent
DATA_DIR = PLUGIN_DIR / "Data"
DB_PATH = DATA_DIR / "eorzeadatabase.json"
PREVIEW_PATH = DATA_DIR / "eorzeadatabase.generated.json"
RULES_PATH = TOOLS_DIR / "eorzea_rules.json"
REPORT_PATH = TOOLS_DIR / "update_report.txt"
REVIEW_PATH = TOOLS_DIR / "new_items_review.csv"
AUDIT_PATH = TOOLS_DIR / "audit.csv"
BACKUP_DIR = TOOLS_DIR / "backups"
CACHE_DIR = TOOLS_DIR / "cache"

DM_URL = "https://raw.githubusercontent.com/xivapi/ffxiv-datamining/master/csv/en/{}.csv"
TC_URL = "https://raw.githubusercontent.com/ffxiv-teamcraft/ffxiv-teamcraft/staging/libs/data/src/lib/json/{}.json"
TC_FILES = ["instances", "instance-sources", "mogstation-sources", "loot-sources", "achievements",
            "quest-sources", "shops", "gathering-items", "nodes", "fishing-sources", "spearfishing-sources",
            "fate-sources", "fates", "venture-sources"]

DEFAULT_RARITY, DEFAULT_SOURCE = "1", "-1"
GIL = 1
WEAPON_SLOTS = ("1", "2", "13")                 # main hand, off hand (shields, tools), two-handed
MOUNT_ACTION, MINION_ACTION = "1322", "853"
GEAR_CATEGORY_WORDS = ("Arm", "Grimoire", "Primary Tool", "Secondary Tool")


# ---------------------------------------------------------------- loading

def fetch(url, path, refresh):
    if refresh or not path.exists():
        print(f"Downloading {url} ...")
        CACHE_DIR.mkdir(exist_ok=True)
        with urllib.request.urlopen(url, timeout=300) as resp:
            path.write_bytes(resp.read())
    return path


def load_sheet(name, refresh):
    """Return (column index by name, rows) for a datamining sheet."""
    path = fetch(DM_URL.format(name), CACHE_DIR / f"{name}.csv", refresh)
    reader = csv.reader(io.StringIO(path.read_text(encoding="utf-8-sig"), newline=""))
    header = next(reader)
    if header and header[0] == "key":          # older 3-row header layout
        header = next(reader)
        next(reader)
    col = {c: i for i, c in enumerate(header)}
    rows = [r for r in reader if r and r[0].isdigit()]
    return col, rows


def load_tc(name, refresh):
    path = fetch(TC_URL.format(name), CACHE_DIR / f"tc-{name}.json", refresh)
    return json.loads(path.read_text(encoding="utf-8"))


def load_json_loose(path):
    """json.load that tolerates /* */ and // comments and trailing commas (like the plugin's data files)."""
    text = path.read_text(encoding="utf-8-sig")
    try:
        return json.loads(text)
    except json.JSONDecodeError:
        text = re.sub(r'("(?:\\.|[^"\\])*")|/\*.*?\*/|//[^\n]*', lambda m: m.group(1) or "", text, flags=re.S)
        return json.loads(re.sub(r",(\s*[\]}])", r"\1", text))


def write_db(path, entries):
    """One item per line, the same layout the database already uses."""
    lines = [json.dumps(e, ensure_ascii=False) for e in entries]
    path.write_text('{\n    "items": [\n        ' + ",\n        ".join(lines) + "\n    ]\n}\n",
                    encoding="utf-8", newline="\n")


def cell(row, col, name, default=""):
    i = col.get(name)
    return row[i] if i is not None and i < len(row) else default


# ---------------------------------------------------------------- classification

class Classifier:
    def __init__(self, rules, db_by_id, refresh):
        self.rules = rules
        self.db = db_by_id                      # itemId (str) -> entry, used for containers and "Augmented" bases

        ucol, urows = load_sheet("ItemUICategory", refresh)
        ui_names = {r[0]: cell(r, ucol, "Name") for r in urows}
        acol, arows = load_sheet("ItemAction", refresh)
        action_type = {r[0]: cell(r, acol, "Action") or cell(r, acol, "Type") for r in arows}

        col, rows = load_sheet("Item", refresh)
        self.items = {}
        for r in rows:
            name = cell(r, col, "Name").strip()
            if not name:
                continue
            self.items[r[0]] = {
                "name": name,
                "rarity": cell(r, col, "Rarity"),
                "slot": cell(r, col, "EquipSlotCategory"),
                "pvp": cell(r, col, "IsPvP") == "True",
                "category": ui_names.get(cell(r, col, "ItemUICategory"), ""),
                "action": action_type.get(cell(r, col, "ItemAction"), "0"),
                "level": int(cell(r, col, "LevelEquip") or 0),
                "jobs": cell(r, col, "ClassJobCategory"),
            }
        jcol, jrows = load_sheet("ClassJobCategory", refresh)
        self.single_job = {r[0] for r in jrows
                           if sum(r[i] == "True" for c, i in jcol.items() if c not in ("#", "Name") and i < len(r)) == 1}
        self.by_name = collections.defaultdict(list)
        for iid, d in self.items.items():
            self.by_name[d["name"].lower()].append(iid)

        tc = {n: load_tc(n, refresh) for n in TC_FILES}
        self.instances = tc["instances"]
        self.instance_sources = {str(k): v for k, v in tc["instance-sources"].items()}
        self.promo = {str(k) for k in tc["mogstation-sources"]}
        self.containers = {str(k): [str(c) for c in v] for k, v in tc["loot-sources"].items()}
        self.achievement = {str(a["itemReward"]) for a in tc["achievements"].values() if a.get("itemReward")}
        self.fate_sources = {str(k): [str(f) for f in v] for k, v in tc["fate-sources"].items()}
        self.fate_map = {str(k): (v.get("position") or {}).get("map") for k, v in tc["fates"].items()}
        self.venture = {str(k) for k in tc["venture-sources"]}

        # Gathering, and which gathered items are rare.
        self.gathered = ({str(g["itemId"]) for g in tc["gathering-items"].values()}
                         | {str(k) for k in tc["fishing-sources"]} | {str(k) for k in tc["spearfishing-sources"]})
        self.rare_gathered = {str(g["itemId"]) for g in tc["gathering-items"].values() if g.get("hidden")}
        for node in tc["nodes"].values():
            if node.get("limited") or node.get("legendary") or node.get("ephemeral"):
                self.rare_gathered |= {str(i) for i in node.get("items", [])}
        fcol, frows = load_sheet("FishParameter", refresh)
        self.rare_gathered |= {cell(r, fcol, "Item") for r in frows if cell(r, fcol, "IsHidden") == "True"}

        # Quests.
        self.quest = {str(k) for k in tc["quest-sources"]}
        qcol, qrows = load_sheet("Quest", refresh)
        reward_cols = [qcol[c] for c in qcol if re.fullmatch(r"(Reward|OptionalItemReward)\[\d+\]", c)]
        for r in qrows:
            for c in reward_cols:
                if c < len(r) and r[c] in self.items:
                    self.quest.add(r[c])

        # Crafting: which items have a recipe, and their ingredients.
        rcol, rrows = load_sheet("Recipe", refresh)
        ing_cols = [rcol[c] for c in rcol if re.fullmatch(r"Ingredient\[\d+\]", c)]
        self.ingredients = collections.defaultdict(set)
        for r in rrows:
            res = cell(r, rcol, "ItemResult")
            if res in self.items:
                self.ingredients[res] |= {r[c] for c in ing_cols if c < len(r) and r[c] in self.items}
        self.crafted = set(self.ingredients)

        # Shops.
        self.gil_shop = set()
        self.currencies = collections.defaultdict(set)  # item -> currencies it is bought with
        for shop in tc["shops"]:
            for trade in shop["trades"]:
                cur = [c["id"] for c in trade["currencies"]]
                for it in trade["items"]:
                    if shop["type"] == "GilShop" or cur == [GIL]:
                        self.gil_shop.add(str(it["id"]))
                    else:
                        self.currencies[str(it["id"])].update(str(c) for c in cur if c != GIL)

        self.priority = rules["source_priority"]
        self.currency_rules = [(re.compile(r["match"]), r["source"]) for r in rules.get("currency_sources", [])]
        self.name_rules = [(re.compile(r["match"]), r) for r in rules.get("name_rules", [])]
        self.field_op_maps = set(rules.get("field_op_fate_maps", []))
        self.relic_tools = re.compile(rules["relic_tool_families"]) if rules.get("relic_tool_families") else None
        self.af_levels = set(rules.get("af_levels", []))
        self._busy = set()

    # ---- helpers

    def name(self, iid):
        return self.items.get(iid, {}).get("name", "")

    def is_mount(self, iid):
        return self.items[iid]["action"] == MOUNT_ACTION

    def is_purple_weapon(self, iid):
        d = self.items[iid]
        return d["rarity"] == "4" and d["slot"] in WEAPON_SLOTS

    def duty_source(self, instance_id):
        d = self.instances.get(str(instance_id), {})
        name, ct = d.get("en", ""), d.get("contentType")
        if ct == 28:
            return "10"                          # Ultimate
        if ct == 30:
            return "9" if "(Savage)" in name else "27"   # V&C dungeons; criterion savage counts as Savage
        if "(Savage)" in name:
            return "9"
        if "(Extreme)" in name or "(Unreal)" in name or "(Minstrel" in name:
            return "6"
        if ct == 21:
            return "16"                          # deep dungeons
        if ct == 5:
            return "8"                           # raids (normal and alliance)
        if ct == 37:
            return "11"                          # chaotic alliance raid
        if ct == 4:
            return "5"
        if ct == 2:
            return "4"
        if ct == 6:
            return "21"
        if ct == 9:
            return "15"                          # treasure dungeons
        if ct == 22:
            return "19"                          # seasonal event duties
        return None

    def duty_sources(self, iid):
        return {s for s in map(self.duty_source, self.instance_sources.get(iid, [])) if s}

    def currency_sources(self, iid):
        found = set()
        for cur in self.currencies.get(iid, ()):
            cname = self.name(cur)
            ruled = [src for rx, src in self.currency_rules if rx.search(cname)]
            if ruled:
                found.add(ruled[0])
            else:
                # Bought with a token that drops in a duty (raid coins, totems, savage books): count as that duty.
                found |= self.duty_sources(cur)
        return found

    def container_source(self, cid):
        cname = self.name(cid)
        if re.search(r"Map$", cname):
            return "15"
        if re.search(r"Sack|-haloed|Silvered Light|Gilded Light", cname):
            return "16"
        if re.search(r"Lockbox|Logogram|Forgotten Fragment", cname):
            return "17"
        if re.search(r"Triad Card$", cname):
            return "22"
        entry = self.db.get(cid)
        if entry and entry.get("source") not in (None, "-1", "15"):
            return entry["source"]
        if cid in self.items and cid not in self._busy:
            self._busy.add(cid)
            try:
                src = self.pick_source(cid, self.sources(cid))
            finally:
                self._busy.discard(cid)
            if src not in ("-1", "15"):
                return src
        return None

    def fate_source(self, iid):
        maps = {self.fate_map.get(f) for f in self.fate_sources.get(iid, [])}
        maps.discard(None)
        if maps and maps <= self.field_op_maps:
            return "17"
        return "25"

    # ---- sources

    def sources(self, iid):
        d = self.items[iid]
        s = set()
        if iid in self.promo: s.add("20")
        s |= self.duty_sources(iid)
        if iid in self.currencies:
            s |= self.currency_sources(iid) or {"3"}
        if self.is_purple_weapon(iid): s.add("14")
        if d["pvp"]: s.add("21")
        for c in self.containers.get(iid, []):
            cs = self.container_source(c)
            if cs: s.add(cs)
        if iid in self.achievement: s.add("18")
        if iid in self.quest: s.add("1")
        if iid in self.crafted: s.add("7")
        if iid in self.fate_sources: s.add(self.fate_source(iid))
        if iid in self.gil_shop: s.add("2")
        if iid in self.gathered: s.add("23")
        if iid in self.venture: s.add("24")
        return s

    def pick_source(self, iid, found):
        priority = self.priority
        if self.items[iid]["slot"] in ("", "0"):
            # Not gear: an easy everyday source (vendor, gathering, crafting) says more than a duty drop.
            easy = self.rules.get("non_gear_first", [])
            priority = easy + [p for p in priority if p not in easy]
        return next((p for p in priority if p in found), DEFAULT_SOURCE)

    # ---- rarity adjustments

    def map_loot_rarity(self, iid):
        d = self.items[iid]
        if self.is_mount(iid):
            return "4"
        common = {"Bone", "Reagent", "Stone", "Part"}
        if iid in self.gil_shop or d["category"] in common or "Sinew" in d["name"]:
            return "1"
        if d["category"] in ("Cloth", "Leather", "Metal", "Lumber") or d["name"] == "Dichromatic Dye":
            return "3"
        return "2"

    def is_tool(self, iid):
        return "Tool" in self.items[iid]["category"]

    def is_af(self, iid, source):
        """Job artifact gear: single-job armour at an AF level, from a vendor, quest, tomestones or a dungeon."""
        d = self.items[iid]
        return (d["slot"] not in ("", "0") + WEAPON_SLOTS and d["category"] not in ("Earrings", "Necklace", "Bracelets", "Ring")
                and d["jobs"] in self.single_job and d["level"] in self.af_levels
                and source in ("1", "2", "4", "6", "12") and not re.search(r"\+\d$", d["name"]))

    def from_extreme(self, iid):
        return "6" in self.duty_sources(iid)

    def classify(self, iid):
        """Return (rarity, source, comment, reason) for an item id in the game data."""
        d = self.items[iid]
        name = d["name"]

        rule = next((r for rx, r in self.name_rules if rx.search(name)), None)

        if d["category"] == "Materia":
            source, rarity, reason = "2", "1", "materia"
        else:
            found = self.sources(iid)
            source = self.pick_source(iid, found)
            rarity = self.rules["rarity_by_source"].get(source, DEFAULT_RARITY)
            reason = "data"

            if source == "23":
                rare = iid in self.rare_gathered and d["category"] != "Crystal"
                rarity, reason = ("2", "rare gathered") if rare else ("0", "gathered")
            elif source == "15":
                rarity, reason = self.map_loot_rarity(iid), "treasure map loot"
            if self.is_mount(iid) and source in self.rules.get("mount_min_rarity_sources", []):
                rarity, reason = max(rarity, "4"), "mount"
            if (source == "7" and d["slot"] in WEAPON_SLOTS
                    and any(self.from_extreme(i) for i in self.ingredients.get(iid, ()))):
                rarity, reason = "3", "crafted from an Extreme trial drop"
            floor = self.rules.get("min_rarity_by_game_rarity", {}).get(d["rarity"])
            if floor and d["slot"] not in ("", "0") and int(floor) > int(rarity):
                rarity, reason = floor, reason + "; game colour"
            if self.relic_tools and self.is_tool(iid) and self.relic_tools.search(name):
                source, rarity, reason = "14", "4", "relic tool"
            if self.is_af(iid, source):
                rarity = "3" if source == "6" else "2"
                source, reason = "0", "job artifact gear"
            if name.startswith("Augmented "):
                base = self.db_entry_by_name(name[len("Augmented "):])
                if base:
                    floor = int(base["rarity"]) + (1 if source == "17" else 0)
                    if floor > int(rarity):
                        rarity, reason = str(min(floor, 5)), "augmented version of " + base["itemName"]

        comment = None
        if rule:
            source = rule.get("source", source)
            rarity = rule.get("rarity", rarity)
            comment = rule.get("comment")
            reason = f"name rule {rule['match']!r}"
        if self.is_purple_weapon(iid) and int(rarity) < 4:
            rarity, reason = "4", reason + "; purple relic weapon"
        return rarity, source, comment, reason

    def db_entry_by_name(self, name):
        for iid in self.by_name.get(name.lower(), []):
            if iid in self.db:
                return self.db[iid]
        return None


# ---------------------------------------------------------------- main

def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--write", action="store_true", help="update Data/eorzeadatabase.json (backed up first)")
    ap.add_argument("--refresh", action="store_true", help="re-download the game data into Tools/cache/")
    ap.add_argument("--audit", action="store_true",
                    help="only compare the rules with the current database and write Tools/audit.csv")
    args = ap.parse_args()

    rules = load_json_loose(RULES_PATH)
    entries = load_json_loose(DB_PATH).get("items", [])
    db_by_id = {str(e.get("itemId")): e for e in entries}
    names = {s["id"]: s["sourceName"] for s in load_json_loose(DATA_DIR / "genericsources.json")["genericSources"]}
    rnames = {r["id"]: r["rarityName"] for r in load_json_loose(DATA_DIR / "rarity.json")["rarity"]}

    clf = Classifier(rules, db_by_id, args.refresh)

    if args.audit:
        rows = []
        for e in entries:
            iid = str(e.get("itemId"))
            if iid not in clf.items:
                continue
            r, s, _, why = clf.classify(iid)
            if (r, s) != (e.get("rarity"), e.get("source")):
                rows.append([clf.items[iid]["category"], e.get("itemName", ""), iid,
                             names.get(e.get("source"), e.get("source")), rnames.get(e.get("rarity"), e.get("rarity")),
                             names.get(s, s), rnames.get(r, r), why])
        with AUDIT_PATH.open("w", encoding="utf-8-sig", newline="") as f:
            w = csv.writer(f)
            w.writerow(["Category", "Item", "ItemId", "Database source", "Database rarity",
                        "Rules source", "Rules rarity", "Why"])
            w.writerows(sorted(rows))
        agree = len([e for e in entries if str(e.get("itemId")) in clf.items]) - len(rows)
        print(f"Rules agree with the database on {agree} items and differ on {len(rows)}. See {AUDIT_PATH}")
        return

    # Add the items the database doesn't have yet, and classify only those.
    added = []
    for iid in sorted(clf.items, key=int):
        if iid in db_by_id:
            continue
        r, s, comment, why = clf.classify(iid)
        entry = {"itemId": iid, "itemName": clf.items[iid]["name"], "rarity": r, "source": s,
                 "customComment": comment}
        entries.append(entry)
        db_by_id[iid] = entry
        added.append((entry, why))
    # Existing items that are now sold for another currency (e.g. old tomestone gear -> hunt vendors).
    moved = []
    for rule in rules.get("move_existing", []):
        rx = re.compile(rule["currency"])
        for e in entries:
            iid = str(e.get("itemId"))
            if e.get("source") not in rule["from"] or e.get("customComment") or iid not in clf.items:
                continue
            if rule.get("gear_only") and clf.items[iid]["slot"] in ("", "0"):
                continue
            if any(rx.search(clf.name(c)) for c in clf.currencies.get(iid, ())):
                moved.append((e, e["source"]))
                e["source"] = rule["to"]
    entries.sort(key=lambda e: int(e["itemId"]) if str(e.get("itemId", "")).isdigit() else 10 ** 9)
    gone = [e for e in entries if str(e.get("itemId")) not in clf.items]

    missing = sorted({e["source"] for e, _ in added if e["source"] not in names}, key=int)
    if missing:
        print(f"WARNING: source ids {missing} are not in genericsources.json - add them there.")

    if args.write:
        BACKUP_DIR.mkdir(exist_ok=True)
        stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
        backup = BACKUP_DIR / f"eorzeadatabase-{stamp}-before-update.json"
        shutil.copy2(DB_PATH, backup)
        print(f"Backed up old database to {backup}")
        write_db(DB_PATH, entries)
        out = DB_PATH
    else:
        write_db(PREVIEW_PATH, entries)
        out = PREVIEW_PATH

    with REPORT_PATH.open("w", encoding="utf-8", newline="\n") as f:
        f.write(f"Run {datetime.datetime.now():%Y-%m-%d %H:%M}  ({'written' if args.write else 'preview'})\n\n")
        f.write(f"New items added: {len(added)}\n")
        for e, why in added:
            f.write(f"  {e['itemId']:>6}  {e['itemName']:<50} {names.get(e['source'], e['source']):<20} "
                    f"{rnames.get(e['rarity'], e['rarity']):<10} ({why})\n")
        f.write(f"\nExisting items moved to a new source (move_existing): {len(moved)}\n")
        for e, old in moved:
            f.write(f"  {e['itemId']:>6}  {e['itemName']:<50} {names.get(old, old)} -> {names.get(e['source'], e['source'])}\n")
        f.write(f"\nIn the database but no longer in the game data (kept): {len(gone)}\n")
        for e in gone:
            f.write(f"  {e.get('itemId'):>6}  {e.get('itemName')}\n")

    with REVIEW_PATH.open("w", encoding="utf-8-sig", newline="") as f:
        w = csv.writer(f)
        w.writerow(["Category", "Source", "Rarity", "Item", "ItemId", "Why"])
        w.writerows(sorted([clf.items[e["itemId"]]["category"], names.get(e["source"], e["source"]),
                            rnames.get(e["rarity"], e["rarity"]), e["itemName"], e["itemId"], why]
                           for e, why in added))

    print(f"New items: {len(added)}   moved to a new source: {len(moved)}   total items: {len(entries)}")
    print(f"Written to {out}; details in {REPORT_PATH}, review sheet in {REVIEW_PATH}")
    if not args.write:
        print("Preview only. Rerun with --write to update eorzeadatabase.json.")


if __name__ == "__main__":
    main()
