"""Offline incident containment: one expiring collectible hold or permanent key retirement."""
import argparse
import json
import os
import sys
import time

from bson import Int64, json_util
from pymongo import MongoClient
from pymongo.write_concern import WriteConcern

from collectibles import UNIQUE, digest, one, require

REGISTRY = "authkey-owner-registry"
JOURNAL = "incident-containment"


def identify(case):
    require(isinstance(case["evidence"], str) and case["evidence"].strip(), "Missing evidence")
    require(case["classification"] in ("confirmed", "suspected"), "Invalid classification")
    if case["kind"] == "hold":
        require(isinstance(case["slug"], str) and case["slug"].strip() and type(case["until"]) is int,
                "Invalid hold")
        return UNIQUE, {"Slug": case["slug"]}
    require(case["kind"] == "retire" and case["classification"] == "confirmed" and
            type(case["key"]) is int and case["key"] != 0, "Confirmed permanent key required")
    return REGISTRY, {"PermAuthKeyId": case["key"]}


def plan_change(case, row):
    if case["kind"] == "hold":
        require(not row.get("Burned") and row["OwnerUserId"] == case["owner"] and
                row.get("OwnerChannelId", 0) == case["channel"], "Burned or changed owner")
        require((row.get("IncidentHoldUntil") or 0) < case["until"], "Existing hold is sufficient")
        fields = {"IncidentHoldUntil": Int64(case["until"])}
    else:
        require(row["State"] in ("Active", "Quarantined"), "Unknown or retired key")
        fields = {"State": "Retired", "RetirementEvidence": case["evidence"]}
    return dict(case=case, before=digest(row), after=digest({**row, **fields}),
                previous={k: row.get(k) for k in fields}, fields=fields, id=row["_id"])


def execute(db, case, mode, approved=None, attestation=None):
    db = db.with_options(write_concern=WriteConcern(w="majority", j=True))
    name, selector = identify(case)
    key = digest(case)
    journal = db[JOURNAL]
    entry = journal.find_one({"_id": key})
    row = one(db, name, selector)
    plan = entry["plan"] if entry else plan_change(case, row)
    sha = digest(plan)
    require(not entry or (sha == entry["digest"] and plan["case"] == case), "Invalid journal")
    require(mode == "dry-run" or sha == approved, "Review dry-run digest")
    actual = digest(row)
    pending = actual != plan["after"]
    require(actual == plan["before"] if pending else entry, "Object changed")
    require(not entry or not entry["complete"] or not pending, "Completed object changed")
    if mode == "dry-run":
        return sha, plan, int(pending)
    if mode == "verify":
        require(entry and entry["complete"] and not pending, "Incomplete containment")
        return sha, plan, 0
    require(mode == "apply" and attestation and attestation.strip(), "Writer freeze required")
    now = int(time.time())
    if pending and name == UNIQUE:
        require(now < case["until"] <= now + 86400, "Holds must expire within 24 hours")
    if not entry:
        journal.insert_one(dict(_id=key, digest=sha, plan=plan, started=now,
                                attestation=attestation, complete=False))
    if pending:
        guard = {"_id": row["_id"], "$expr": {"$eq": ["$$ROOT", {"$literal": row}]}}
        require(db[name].update_one(guard, {"$set": plan["fields"]}).modified_count == 1,
                "Concurrent change")
    require(digest(one(db, name, selector)) == plan["after"], "Verification failed")
    if not entry or not entry["complete"]:
        require(journal.update_one({"_id": key, "digest": sha}, {"$set": {"complete": True}}).matched_count,
                "Journal conflict")
    return execute(db, case, "verify", sha)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["dry-run", "apply", "verify"])
    parser.add_argument("case_file")
    parser.add_argument("--database", required=True)
    parser.add_argument("--digest")
    parser.add_argument("--attestation")
    args = parser.parse_args()
    with open(args.case_file, encoding="utf8") as f:
        case = json.load(f)
    with MongoClient(os.environ["INCIDENT_MONGO_URI"]) as target:
        sha, plan, count = execute(target[args.database], case, args.mode, args.digest, args.attestation)
        print(json_util.dumps(dict(digest=sha, pending=count, plan=plan if args.mode == "dry-run" else None),
                              json_options=json_util.CANONICAL_JSON_OPTIONS))


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        sys.exit(str(error) if type(error) is ValueError else type(error).__name__)
