# Offline collectible recovery

Run with Python 3 and PyMongo. Restore an independently verified **pre-action**
archive into an isolated, read-only database (`SNAPSHOT_MONGO_URI`). Set
`INCIDENT_MONGO_URI` for the target, initially another throwaway copy. Never
put credentials in command arguments. Stop writers and back up the target first.

Prepare one restricted case file per transfer or complete craft. Specify
`kind` ("transfer" or "craft"), `slugs` (one transfer or all 1–4 craft inputs),
`evidence` (reference to independently verified ownership, event IDs and any
subsequent transfers), `snapshot` (archive digest), and `classification`.
A craft also requires `consumed` (all still-burned slugs) and `result`
(the reused slug, null on failure). Do not infer membership from time alone.
A successful craft reuses an existing ID. Never reinstate just one of its
materials. Only a reviewed "confirmed" case is eligible for apply.

    python3 tools/incident/collectibles.py dry-run CASE --database TARGET --snapshot-db HISTORICAL

Store output privately: it includes full BSON images, including file references.
Check all changes, evidence, current saved IDs, later operations and any related
payments. Refuse approval on any unexplained change, message-ID-only collection
reference, missing history, pending payment or unrelated operation. The tool
does not determine attribution, reverse payments or replay message history.

With one operator, use `apply` in place of `dry-run` and append
`--digest SHA256 --attestation FREEZE_REFERENCE`. Use `verify` with the
same digest. Repeat apply must return zero pending changes. Keep writers stopped
until every step verifies. Resume an interrupted apply only with the same case
and digest. Resolve conflicting states separately; never delete a journal.
