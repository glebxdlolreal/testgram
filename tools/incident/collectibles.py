"""Offline, single-operator collectible compensation. Requires pymongo and a restored historical database."""
import argparse
import hashlib
import json
import os
import sys
import time

from bson import BSON, json_util
from pymongo import MongoClient
from pymongo.write_concern import WriteConcern

UNIQUE = "unique-star-gifts"
SAVED = "saved-star-gifts"
SETS = "star-gift-collections"
THEMES = "user_chat_themes"
TYPES = "star-gifts"
JOURNAL = "incident-collectibles"
ALLOWED = {UNIQUE, SAVED, SETS, THEMES, TYPES}


def require(ok, why):
    if not ok:
        raise ValueError(why)


def digest(document):
    return hashlib.sha256(BSON.encode(document)).hexdigest()


def one(db, name, selector):
    rows = list(db[name].find(selector).limit(2))
    require(len(rows) == 1, "Missing or ambiguous " + name)
    return rows[0]


def owner(row):
    return row["OwnerUserId"], row.get("OwnerChannelId", 0)


def read_group(db, slugs):
    groups = {}
    for name, path in [(UNIQUE, "Slug"), (SAVED, "UniqueSlug"), (SETS, "Items.Slug"), (THEMES, "GiftSlug")]:
        groups[name] = {row["_id"]: row for row in db[name].find({path: {"$in": slugs}}).sort("_id")}
    return groups


def plan_group(db, source, case):
    slugs = sorted(case["slugs"])
    require(slugs and all(isinstance(x, str) and x for x in slugs) and
            len(slugs) == len(set(slugs)) <= 4, "Expected one transfer or one craft group")
    require(case["evidence"].strip() and case["snapshot"].strip(), "Missing evidence")
    require(case["kind"] in ("transfer", "craft") and
            (case["kind"] == "craft" or len(slugs) == 1), "Unsupported group")
    old, live = read_group(source, slugs), read_group(db, slugs)
    steps = []

    def add(name, before, after):
        if before != after:
            steps.append(dict(name=name, before=before, after=after))

    def by_slug(group, name, path, slug):
        matches = [r for r in group[name].values() if r[path] == slug]
        require(len(matches) <= 1, "Duplicate " + name)
        return next(iter(matches), None)

    type_ids = set()
    burned = crafted = 0
    for slug in slugs:
        original = by_slug(old, UNIQUE, "Slug", slug)
        current = by_slug(live, UNIQUE, "Slug", slug)
        require(original and current and not original.get("Burned"), "Missing historical collectible")
        require(all(original[k] == current[k] for k in ("_id", "GiftId", "UniqueId", "Slug", "Num")),
                "Collectible identity changed")
        type_ids.add(current["GiftId"])
        if case["kind"] == "craft":
            require(not original.get("Crafted") and bool(current.get("Crafted")) != bool(current.get("Burned")),
                    "Expected consumed input or reused craft result")
            crafted += int(bool(current.get("Crafted")))
            burned += int(bool(current.get("Burned")))
        else:
            require(not current.get("Burned") and owner(current) != owner(original) and
                    current.get("Crafted") == original.get("Crafted") and
                    current.get("Attributes") == original.get("Attributes"), "Not a simple transfer")
        original_saved = by_slug(old, SAVED, "UniqueSlug", slug)
        current_saved = by_slug(live, SAVED, "UniqueSlug", slug)
        require(original_saved and original_saved["IsUnique"] and owner(original_saved) == owner(original)
                and original_saved["GiftId"] == original["GiftId"], "Invalid previous saved gift")
        require((not current_saved and current.get("Burned")) or
                (current_saved and not current.get("Burned") and owner(current_saved) == owner(current)),
                "Invalid current saved gift")
        restored = dict(original)
        if "IncidentHoldUntil" in current:
            restored["IncidentHoldUntil"] = current["IncidentHoldUntil"]
        else:
            restored.pop("IncidentHoldUntil", None)
        add(UNIQUE, current, restored)

    require(len(type_ids) == 1 and crafted <= 1, "Inconsistent craft group")
    if case["kind"] == "craft":
        require(set(case["consumed"]) == {s for s in slugs if
                by_slug(live, UNIQUE, "Slug", s)["Burned"]} and
                case["result"] == next((s for s in slugs if
                by_slug(live, UNIQUE, "Slug", s).get("Crafted")), None),
                "Review all inputs and the craft result together")
        if burned:
            catalogue = one(db, TYPES, {"GiftId": next(iter(type_ids))})
            if catalogue.get("AvailabilityTotal") is not None:
                restored = dict(catalogue, AvailabilityTotal=catalogue["AvailabilityTotal"] + burned)
                add(TYPES, catalogue, restored)

    for name in (SAVED, THEMES, SETS):
        for key in sorted(set(old[name]) | set(live[name]), key=str):
            previous = old[name].get(key)
            current = live[name].get(key)
            if not current:
                current = db[name].find_one({"_id": key})
            if name == SETS:
                require(previous and current and owner(previous) == owner(current),
                        "Collection deleted or newly assigned")
                def without(row):
                    return [i for i in row["Items"] if i.get("Slug") not in slugs]
                require(without(previous) == without(current), "Collection contents changed")
                previous = dict(current, Items=previous["Items"])
            elif name == THEMES:
                require(not current or current == previous, "New theme in use")
            elif current:
                require(current["UniqueSlug"] in slugs, "Saved gift ID reused")
            add(name, current, previous)
    # Remove current saved copies before restoring old copies with the same slug.
    steps.sort(key=lambda step: 0 if step["after"] is None else 1)
    require(steps, "No compensation needed")
    scope = {name: list(group.values()) for name, group in live.items()}
    return {"case": case, "scope": scope, "steps": steps}


def execute(db, source, case, mode, approved, attestation):
    require(not db["star-gift-offers"].find_one({"Slug": {"$in": case["slugs"]}, "Resolved": False}),
            "Open purchase offer")
    db = db.with_options(write_concern=WriteConcern(w="majority", j=True))
    journal = db[JOURNAL]
    key = digest(dict(slugs=sorted(case["slugs"])))
    require(not journal.find_one({"_id": {"$ne": key}, "plan.case.slugs": {"$in": case["slugs"]}}),
            "Another recovery already covers this collectible")
    entry = journal.find_one({"_id": key})
    plan = entry["plan"] if entry else plan_group(db, source, case)
    sha = digest(plan)
    require(case == plan["case"] and (not entry or sha == entry["digest"]), "Journal mismatch")
    require(mode == "dry-run" or sha == approved, "Review the dry-run digest")
    pending = []
    expected = {name: {r["_id"]: r for r in rows} for name, rows in plan["scope"].items()}
    for step in plan["steps"]:
        name, before, after = step["name"], step["before"], step["after"]
        require(name in ALLOWED, "Unknown collection")
        row_id = (before or after)["_id"]
        actual = db[name].find_one({"_id": row_id})
        if actual == after:
            require(entry and not pending, "Unexpected operation order")
            if name in expected:
                if after is None:
                    expected[name].pop(row_id, None)
                else:
                    expected[name][row_id] = after
        else:
            require(actual == before, "Concurrent change in " + name)
            pending.append(step)
    for name, group in read_group(db, case["slugs"]).items():
        require(group == expected[name], "Linked records changed")
    require(not entry or not entry["complete"] or not pending, "Completed case drifted")
    if mode == "dry-run":
        return sha, plan, len(pending)
    if mode == "verify":
        require(entry and entry["complete"] and not pending, "Incomplete journal")
        return sha, plan, 0
    require(mode == "apply" and case["classification"] == "confirmed" and attestation,
            "Attribution and writer freeze required")
    if not entry:
        journal.create_index("plan.case.slugs", unique=True)
        journal.insert_one({"_id": key, "digest": sha, "attestation": attestation, "plan": plan,
                            "complete": False, "started": int(time.time())})
    for step in pending:
        collection = db[step["name"]]
        before, after = step["before"], step["after"]
        if before is None:
            collection.insert_one(dict(after))
            continue
        guard = {"_id": before["_id"], "$expr": {"$eq": ["$$ROOT", {"$literal": before}]}}
        if after is None:
            require(collection.delete_one(guard).deleted_count == 1, "Delete conflict")
        else:
            require(collection.replace_one(guard, after).modified_count == 1, "Replace conflict")
    if not entry or not entry["complete"]:
        journal.update_one({"_id": key, "digest": sha}, {"$set": {"complete": True}})
    return execute(db, source, case, "verify", sha, None)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["dry-run", "apply", "verify"])
    parser.add_argument("case_file")
    parser.add_argument("--database", required=True)
    parser.add_argument("--snapshot-db", required=True)
    parser.add_argument("--digest")
    parser.add_argument("--attestation")
    args = parser.parse_args()
    with open(args.case_file, encoding="utf8") as f:
        case = json.load(f)
    with MongoClient(os.environ["INCIDENT_MONGO_URI"]) as target, MongoClient(os.environ["SNAPSHOT_MONGO_URI"]) as source:
        sha, plan, count = execute(target[args.database], source[args.snapshot_db], case, args.mode,
                                   args.digest, args.attestation)
        print(json_util.dumps(dict(digest=sha, pending=count, plan=plan if args.mode == "dry-run" else None),
                              json_options=json_util.CANONICAL_JSON_OPTIONS))


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        # Connection exceptions may contain credentials; duplicate-key details can contain personal data.
        sys.exit(str(error) if type(error) is ValueError else type(error).__name__)
