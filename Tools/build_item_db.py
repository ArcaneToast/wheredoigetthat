#!/usr/bin/env python3
"""
Build / refresh Data/eorzeadatabase.json from the game's Item sheet.

Source: the English Item.csv from the xivapi/ffxiv-datamining repo on GitHub
(the game's own Item sheet, extracted after each patch). Every item with a
name gets an entry; ids are the same base ids that GameGui.HoveredItem gives.
If this ever dies an alternative is garlandtools api.

Merge rules (safe to rerun after every patch):
  * Items already in eorzeadatabase.json are kept exactly as they are
    (rarity, source, customComment and name are never touched).
  * Only item ids that are missing get added, with the default rarity and
    source and no customComment.
  * Entries whose id no longer exists in the game data are kept, and listed.

By default the result is written to Data/eorzeadatabase.generated.json so you
can look at it first. Pass --write to replace Data/eorzeadatabase.json; the
old file is backed up to Tools/backups/ first.

Usage (from the plugin folder):
  py Tools/build_item_db.py                 # preview -> Data/eorzeadatabase.generated.json
  py Tools/build_item_db.py --write         # update Data/eorzeadatabase.json (with backup)
  py Tools/build_item_db.py --csv Item.csv  # use a local Item.csv instead of downloading

Needs only Python 3.8+ (no extra packages).
"""

import argparse
import csv
import datetime
import io
import json
import re
import shutil
import sys
import urllib.request
from pathlib import Path

ITEM_CSV_URL = "https://raw.githubusercontent.com/xivapi/ffxiv-datamining/master/csv/en/Item.csv"

TOOLS_DIR = Path(__file__).resolve().parent
PLUGIN_DIR = TOOLS_DIR.parent
DATA_DIR = PLUGIN_DIR / "Data"
DB_PATH = DATA_DIR / "eorzeadatabase.json"
PREVIEW_PATH = DATA_DIR / "eorzeadatabase.generated.json"
BACKUP_DIR = TOOLS_DIR / "backups"


def load_item_sheet(csv_path):
    """Return {item_id: name} for every named item in Item.csv."""
    if csv_path:
        text = Path(csv_path).read_text(encoding="utf-8-sig")
    else:
        print(f"Downloading {ITEM_CSV_URL} ...")
        with urllib.request.urlopen(ITEM_CSV_URL, timeout=120) as resp:
            text = resp.read().decode("utf-8-sig")

    reader = csv.reader(io.StringIO(text, newline=""))
    header = next(reader)
    # Older dumps had 3 header rows (key / name / type); the current one has 1.
    if "Name" not in header:
        header = next(reader)
    id_col = 0
    name_col = header.index("Name")

    items = {}
    for row in reader:
        if len(row) <= name_col or not row[id_col].isdigit():
            continue  # skips the old-format type row and any junk
        item_id = int(row[id_col])
        name = row[name_col].strip()
        if item_id > 0 and name:
            items[item_id] = name
    if not items:
        sys.exit("No items found in Item.csv - has its format changed?")
    return items


def load_existing_db(path):
    """Read eorzeadatabase.json; tolerates /* */ and // comments and trailing commas."""
    if not path.exists() or path.stat().st_size == 0:
        return []
    text = path.read_text(encoding="utf-8-sig")
    try:
        data = json.loads(text)
    except json.JSONDecodeError:
        # Strip comments outside of strings, then trailing commas.
        text = re.sub(r'("(?:\\.|[^"\\])*")|/\*.*?\*/|//[^\n]*',
                      lambda m: m.group(1) or "", text, flags=re.S)
        text = re.sub(r",(\s*[\]}])", r"\1", text)
        data = json.loads(text)
    return data.get("items", [])


def write_db(path, entries):
    """One item per line: still valid JSON, but far easier to search and edit by hand."""
    lines = [json.dumps(e, ensure_ascii=False) for e in entries]
    body = ",\n        ".join(lines)
    path.write_text('{\n    "items": [\n        ' + body + "\n    ]\n}\n",
                    encoding="utf-8", newline="\n")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--csv", help="use a local Item.csv instead of downloading it")
    ap.add_argument("--write", action="store_true",
                    help="replace Data/eorzeadatabase.json (backs it up first) instead of writing a preview file")
    ap.add_argument("--default-rarity", default="1", help='rarity id for new items (default "1" = Average)')
    ap.add_argument("--default-source", default="-1", help='source id for new items (default "-1" = Other)')
    args = ap.parse_args()

    game_items = load_item_sheet(args.csv)
    existing = load_existing_db(DB_PATH)

    by_id = {}
    for e in existing:
        try:
            by_id[int(e["itemId"])] = e
        except (KeyError, ValueError):
            print(f"Warning: keeping entry with bad itemId as-is: {e}")
            by_id.setdefault(-1 - len(by_id), e)  # keep it, sorted to the top

    added = 0
    for item_id, name in game_items.items():
        if item_id not in by_id:
            by_id[item_id] = {
                "itemId": str(item_id),
                "itemName": name,
                "rarity": args.default_rarity,
                "source": args.default_source,
                "customComment": None,
            }
            added += 1

    gone = sorted(i for i in by_id if i >= 0 and i not in game_items)
    entries = [by_id[i] for i in sorted(by_id)]

    if args.write:
        if DB_PATH.exists():
            BACKUP_DIR.mkdir(exist_ok=True)
            stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
            backup = BACKUP_DIR / f"eorzeadatabase-{stamp}.json"
            shutil.copy2(DB_PATH, backup)
            print(f"Backed up old database to {backup}")
        out = DB_PATH
    else:
        out = PREVIEW_PATH
    write_db(out, entries)

    print(f"Items in game data:      {len(game_items)}")
    print(f"Kept existing entries:   {len(existing)}")
    print(f"Added new items:         {added}")
    print(f"Total entries written:   {len(entries)}  ->  {out}")
    if gone:
        print(f"Entries not in game data (kept): {', '.join(map(str, gone[:20]))}"
              + (" ..." if len(gone) > 20 else ""))
    if not args.write:
        print("Preview only. Rerun with --write to update eorzeadatabase.json.")


if __name__ == "__main__":
    main()
