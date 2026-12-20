# Historical profiles

For the seven deleted profiles, run [profiles.py](profiles.py) from the repository
root with Python 3 and PyMongo. It reads the pinned December archive and replay
files and writes profiles.bson and audit.json under the private incident directory
profiles-offline. These are historical records with IsDeleted preserved, without
login numbers. Never import them into EventFlow projections. Reference counts
include indirect matches; they are not instructions to reinsert related records.

From the repository root, set HISTORY_MONGO_URI for the selected instance and run

    dotnet run --project tools/incident/ProfileHistory -c Release -- check trial

Run check, apply and verify first on trial, then on tg. Apply verifies the
December 20 backup and the reviewed BSON. It publishes one command per deleted
user. DeletedProfileHistoryAttachedEvent populates HistoricalProfile in the
existing user projection; no phone, login, public name or entitlement is assigned.
The previous incident_profile_history collection is not used. A matching replay
is a no-op. An event without its matching projection requires projection repair,
not a second command. Keep event readers on a build supporting this event before
replaying the affected streams. Do not remove individual journal entries.

## One-time profile reactivation (isolated rehearsal)

Use a separate loopback mongod containing only the trial database and MongoDB
system databases. Restore the scoped BSON dump (seven user projections, their
streams, counters and related records) with mongorestore, mapping tg.* to
trial.*. Preserve original BSON UUID subtypes. Do not import authentication data.

    export HISTORY_MONGO_URI='mongodb://127.0.0.1:27841/?directConnection=true'
    dotnet run --project tools/incident/ProfileHistory -c Release -- reactivate trial
    dotnet run --project tools/incident/ProfileHistory -c Release -- verify-active trial

The command pins seven deletion IDs and post-attachment stream versions. Each
successful stream gets one DeletedProfileReactivatedEvent (operation, OS user
and host, user ID, deletion ID, EventFlow timestamp). The batch is not atomic:
rerun after interruption to skip completed streams. A projection mismatch
requires repair, not a second event. The event restores display names and bio
only. HistoricalProfile remains intact. No phone, username, photo, business
location, entitlement or login material is assigned. This is not a login.

The production profile-only operation was applied on 2026-12-20 after updating
both messenger services. For read-only verification with HISTORY_MONGO_URI set:

    dotnet run --project tools/incident/ProfileHistory -c Release -- verify-active tg incident-20261218-profiles7-v1

Live modes require the pinned backup and reject active device/key bindings,
passkeys, key ownership records and scheduled deletion. Verification checks
the immediate post-operation versions, not future edits. Do not roll back
readers to builds missing either event. Restoring access or associating a
phone is a separate operation requiring normal owner verification.

## Verified phone recovery

`IncidentPhone` is an offline command-server mode, not an RPC. `Mode=status`
and `User` (original numeric ID) check the reviewed stream, empty binding,
number availability and registration cooldown without exposing the number.
An active cooldown is not overridden.

For each profile, an independent reviewer must first verify the original
account owner, not just the current holder of a SIM. A trusted review system
must supply an approved record in `incident-phone-owner-reviews` keyed by
the review UUID (canonical D string), with `User`, `Deletion`, `Approved`,
`Reviewer` and `ReviewedAt` (Unix seconds). No such approval is created by
this command. Restrict write access to the review system. Without this
evidence leave the profile unbound.

The owner then requests a new login code and enters it in the official
client on the same device. Stop at the signup prompt, do not register.
Require first-attempt success without resend, within the code lifetime.
Never collect the code, phone hash or device keys. The private case file
contains `User`, `Deletion`, `OwnerReview`, `ReviewedAt` and `ProofEvent`
(the successful CheckSignInCodeCompletedEvent sequence ID). Do not commit it.

After draining and stopping registration and phone-change writers, use
`IncidentPhone:Mode=apply`, `IncidentPhone:User`, `IncidentPhone:Case` and
`IncidentPhone:WritersStopped=true` on one maintenance instance. The phone
index is non-unique: the writer freeze is mandatory. The operation journals
the review, cancels the signup challenge and emits UserPhoneNumberChangedEvent
for the original aggregate only. A journal entry without a completed binding
needs manual review, not a retry. Run `Mode=verify` before resuming writers,
restart readers to discard cached profiles, and have the owner sign in anew.
Neither restored sessions nor the proof challenge authorize this new login.

## Reviewed two-step verification recovery

`IncidentTwoFactor` runs on a single offline command-server instance, not via
an RPC. It removes 2FA immediately, even during a pending reset or retry
delay. It does not grant a session or reveal a code. The owner loses Telegram
Passport data, including files. No account deletion or phone change is involved.
Use the normal settings timer or confirmed recovery email whenever possible.

Use a dedicated authenticated MongoDB principal with the database role
`incidentTwoFactorOperator`. Never give that role to the normal server.
Restrict writes to `incident-two-factor-owner-reviews` to the independent
review system; do not let operators issue their own approvals. The command
does not provision roles or reviews. Without this separation do not run it.

1. `IncidentTwoFactor:Mode=status` and `IncidentTwoFactor:User` (numeric ID)
   report password presence, UTC version and projected flag. A legacy password
   without a version is not eligible. Deleted, system, support and bot accounts
   are excluded.
2. Independently verify ownership, not merely possession of the SIM, and
   obtain explicit consent to Passport loss. The trusted review record needs
   `_id` (canonical GUID string), `User` (Int64), `PasswordUpdatedAt` (exact
   BSON UTC date from status), `ReviewedAt` (BSON UTC date, within 30 minutes),
   distinct `Reviewer` and `Operator` principals (`authDatabase/username`),
   and boolean `Approved`, `OwnerVerified`, `PassportLossAccepted` all true.
   Never request the owner's password, codes, keys or session.
3. Drain and stop all competing account, password and Passport writers.
   On the isolated instance use the same user, `IncidentTwoFactor:Mode=apply`,
   `IncidentTwoFactor:Ticket` (review GUID) and `IncidentTwoFactor:WritersStopped=true`.
   The flag attests to an operational freeze, it does not stop other instances.
   Inspect `incident-two-factor-recovery` after any interruption. Keep writers
   stopped. Retry only the same ticket and only after the prior process has
   stopped and its five-minute cleanup lease has expired. A completed ticket
   cannot be reused. Never edit the journal to retry.
4. Run `Mode=verify` with the same user and ticket after EventFlow has projected
   `HasPassword=false`. Check cleanup before returning to service. Restart
   readers and the normal command server without maintenance settings. On
   startup it submits a service message for each completed, unnotified ticket;
   `NotifiedAt` records submission, not delivery. Ask the owner to review
   devices and set a new password. Existing sessions are not revoked.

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
Snapshot recovery keeps the live issuance counters and incident hold. Simple
transfers reject later edits, including new sale listings and theme assignments.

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

For a previously self-crafted personal gift still intact after free transfers,
`kind: self-craft-transfer` can instead use the original delivery event. Omit
the snapshot and supply `owner`, one slug, and `events` (ordered EventFlow IDs:
the original self-craft, then every outgoing transfer through the current
owner). Check for intervening operations independently. This retains the current
saved document ID and restores the original message anchor and issuance value.
It cannot reconstruct lost collection membership or past chat themes. Do not
use for sales, destroyed gifts, or an intervening change to the attributes.

For an intact gift previously received by free personal transfer, use
`kind: incoming-transfer` with the same fields, starting at the inbound
sender's outbox event. The recipient's matching inbox record must still
exist with the original sender, sender message ID, gift ID, slug and date.
The sender and recipient have independent message numbers. Never substitute
the sender's number for a missing inbox record. Confirm the original saved
visibility and check all intervening events before approving the digest.

For a single free transfer immediately following a confirmed defacement,
`kind: deleted-owner-transfer` supports a still-deleted, inactive original
account whose owner had already deleted the delivery message before the incident.
Include the two outbox IDs in `events`, plus `inbox` (original delivery),
`link` (outbox acknowledgement), `removed` (inbox deletion), `defacement`
and `deletion` (user events). Verify absence of intervening sales, competing
rights and later transfers. The original inbox number must be independently
recorded by both aggregates. Only the two gift documents change. This neither
republishes the deleted message nor enables login. Verify while still frozen.

For a personal purchase through an accepted Stars offer subsequently sent
to a recipient and then to their own new single-member channel, use
`kind: offer-recipient-channel`. Include the original buyer in `owner`,
one slug, and nine ordered event IDs in `events`: the accepted offer
update on the buyer's message, sale outbox and inbox, disputed transfer
outbox, release of the buyer's name, channel creation, channel name
assignment, defacement, and channel admin notification outbox. The
channel notification has a different random ID from the saved gift.
Review attribution, channel control, subsequent operations, original
sale and both message copies independently. Keep the original settlement:
`Stars` on the saved item records its purchase price, not a wallet credit.
Only restore an intact item with unchanged attributes. A pre-existing
crafted attribute does not mean the disputed transfer consumed craft inputs.

For an intact personal gift upgraded by the original recipient, use
`kind: upgrade-transfer`, the upgrading user as `owner`, and `events` starting
with the outbox upgrade notice followed by every free transfer. This covers
ordinary gifts from another user, not auctions or prepaid upgrades. The original
incoming message must point to the upgrade notice, and both copies of the notice
must exist. The original gift date comes from the unique record: its service
message may be created in the next second. As with other event cases, confirm
visibility, pins and historical collection membership independently. Do not
combine this with a snapshot recovery for the same slug.

## Temporary holds and permanent retirement

Use `containment.py dry-run CASE --database TARGET` with the same target URI,
backup, private output, digest, apply/verify and writer-freeze rules above.
Each JSON file covers one object. Include an independent evidence reference
in `evidence` and a `classification` of `suspected` or `confirmed`.

* `kind: hold` requires `slug`, current numeric `owner` and `channel` (0 for
  a personal gift), and absolute Unix seconds `until` within the next 24 hours.
  Only movement is restricted. Expiry needs no write. Never renew on retry.
* `kind: retire` requires a **confirmed** compromise and numeric permanent
  `key`. Never paste this identifier into tickets or command arguments.
  Retirement denies messenger authorization even after a fresh login.
  Separately revoke active sessions via the normal authorization service and
  verify vendor-managed routes. Registry retirement cannot evict vendor caches.

Verification checks the full original document plus the requested changes.
Verify immediately while quiesced. Later unrelated edits will report drift.

## Session eviction

Use a one-off command-server process with the deployment configuration and
`--IncidentSession:Mode=dry-run --IncidentSession:Case=/private/case.json`.
The process builds the normal services without starting hosted workers. Pass
canonical MongoDB Extended JSON fields `Key` (Int64), `User` (the *current*
numeric account), and `Evidence`. Never enter secrets or IDs on the command line.
Both projections must agree on the user, and the permanent key must already be
quarantined or retired. Keep the vendor session service running to consume events.

Review the state and digest. Use one operator and `Mode=apply` with
`--IncidentSession:Digest=...` and `--IncidentSession:Attestation=...`.
Exit 3 means the command was sent but projections are unverified. Wait for
projection catch-up, inspect before retry, then rerun apply with the same
case and digest to close the journal. Run `Mode=verify` with the digest.
Neither a submitted command nor inactive projections prove vendor cache
eviction; check subsequent requests and remaining temporary keys separately.
If a later metadata event reactivated the device, first stop the source of
the replay. Only for an already closed case whose key is still inactive,
add the observed integer `RecreatedVersion` of the same user's device to
the private case. Preview and review this new digest separately. This creates
a child journal, preserving the original revocation record.

## Remove an incident push registration

Use an offline command server with the deployment configuration. Back up the
affected documents and preserve BSON types. Confirm the transfer independently
and ensure the registration cannot be updated during the operation. Run:

    --IncidentPush:Mode=dry-run --IncidentPush:Registration=REGISTRATION_EVENT_ID --IncidentPush:Transfer=TRANSFER_EVENT_ID

Both numbers are EventFlow global sequence numbers. The first must identify
the current per-account push registration. The second must identify a later
outgoing gift transfer on the same account, keys, session and connection.
Only permanently retired, inactive keys qualify. A match alone does not
establish misconduct. Verify the digest on an isolated copy first.

Use one operator. For apply, switch Mode to apply and add
`--IncidentPush:Digest=...` and `--IncidentPush:Attestation=...` referencing
the review. Exit 3 means the command was submitted. Check projection catch-up,
then repeat apply with the original digest to close the journal. Use verify
with the same digest; require Pending=0 and exit 0. If anything differs,
inspect the journal before proceeding. Never clear it for a retry. The
command unregisters one push binding and does not revoke a session.

## Profile, primary username and account lifetime correction

Use a one-off command server with the same configuration, a quiesced application,
and only one operator. Back up first. Supply `--IncidentAccount:Mode=dry-run`
and `--IncidentAccount:Case=/private/case.json`. The file contains integer
`User`, integer `Event` (the user aggregate's UserNameUpdatedEvent,
UserProfileUpdatedEvent or UserAccountTtlUpdatedEvent, not the reservation event), `Evidence` and
`Classification`. Protect stdout: it contains both profile states. Confirm
the account, timeline, prior rights and current name ownership independently.
The case must say `confirmed` before the final review and digest calculation.

For an unauthorized shortening of the inactivity period, review the prior
creation or TTL event and the current `AccountTtl` in days. Only an increase
back to that recorded value (30–730 days) is supported. A later TTL event
blocks correction, even if it selected the same number of days. A later
profile or photo edit is preserved. This does not cancel pending deletions,
restore deleted accounts, or change a login credential.

Use `Mode=apply` with `--IncidentAccount:Digest=...` and
`--IncidentAccount:Attestation=...` identifying the review and writer freeze.
Each invocation executes at most one domain command. Exit 3 means check the
event and projection and rerun with identical arguments. Reservation precedes
renaming; the old reservation is released last and only for its recorded owner.
Exit 0 from apply means the journal is closed. Run `Mode=verify` with the
same case and digest. On error inspect the journal and event history; never
delete the journal to force a retry. Recheck caches and client views after restart.

This mode handles an existing editable slot without reordering collectibles.
It refuses Fragment conflicts, deleted accounts and intervening changes to
the same fields. It does not restore login credentials, deleted documents,
photo bodies, removed collectible slots or channel usernames.

## Failed single-input auction craft after an unauthorized transfer

For a self-won, self-upgraded auction gift, `kind: single-auction-loss` takes one
slug, the original `owner`, and four ordered `events`: auction inbox, upgrade
outbox, link updating the auction message, and free transfer outbox. Supply
`results` with **every** successful craft outbox ID for that finished auction.
Use the same dry-run, digest, freeze, backup and verification procedure above.
No historical database is required for this narrowly constrained case.

Check the transfer attribution independently. Check both participants' history
for later settlement, resale, pins, themes and previously removed collection
links. This procedure reconstructs a visible, unpinned saved gift with a new
storage key. It keeps the original unique ID and both original message numbers.
Do not use if the original presentation is disputed or cannot be reconciled.

Each success must reconcile to precisely one disjoint group of 1–4 original
bids, including the surviving serial. Consumed inputs retain the crafter as
owner. The recipient must have exactly one burned serial, no successful craft
of this type, and no payment conflict. Verify the issuance and remaining
quantities separately. Only the catalogue total increases by one; the auction,
payments, service messages and successful craft results stay intact. Perform
all checks with writers stopped before reopening the service.

## Album repair before account recovery

Use the same offline `IncidentAccount` procedure with one case per still-deleted
user. Specify `AccountDeletion` (the user deletion event), `Event` (the final
unauthorized profile photo upload), `Defacement` (an independently reviewed
profile edit in the same session), `User`, `Evidence` and `Classification`.
For a confirmed removal of the previous photo, also supply `Original` (user
photo selection event) and `PhotoDeletion` (photo aggregate deletion event).
Check the original file exists first. This mode supports only a single remaining
foreign upload, not an album containing other photos. Verify the retired key,
absence of active authorizations and exact history independently. Back up the
affected records and test on a copy before running with writers stopped.

Only the photo aggregates change. A restored photo is added back to the album;
the deleted user remains hidden, with no selected photo or login restored.
Reconcile selection at account recovery. Keep the same digest across all
steps, checking projections after each exit 3. Require verify and repeat apply
to show zero pending operations. File bodies are retained.
