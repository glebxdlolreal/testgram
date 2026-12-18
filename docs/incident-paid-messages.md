# Private paid-message incident recovery

Use only with **all writers stopped** and a verified backup. This is a standalone
command-server maintenance mode. It does not start the service host, send pushes,
change message history, toggle privacy settings or modify EventFlow. Refresh wallet
status on reconnect and check both histories before reopening access.

Prepare one private JSON file per ordered pair with integer `Sender`, `Receiver`,
`OutboxEventIds` (array of EventFlow numeric IDs), `RefundDate` (fixed Unix seconds),
and a nonempty `Evidence` reference to a restricted attribution record. Do not
include keys, message content or credentials. Use a protected environment variable
`INCIDENT_MONGO_URI`. Never commit the case file, digest or console output.

Pass these arguments to the command-server executable:

    --IncidentPaidMessages:Database=DB --IncidentPaidMessages:Case=FILE --IncidentPaidMessages:Mode=dry-run

Archive the file and the JSON report together. Check the parties, events, both
balances before/after, amount and classification independently. Matching payment
rows alone do **not** establish compromise. For a confirmed case only, use the
same file, change Mode to `apply` and add `--IncidentPaidMessages:Digest=SHA256`
from the reviewed report and `--IncidentPaidMessages:Attestation=REFERENCE`
identifying the attribution decision and writer freeze. Run `verify` with the
same digest. Process one pair at a time and preview the next *after* verifying
the last, since they may share wallets. Recheck every pair at the end.

The historical private handler records separate transaction IDs, no fees, and
a revenue row without a stable message link. This operation supports only a
complete unrefunded pair history that matches both ledger legs and private outbox
events by amount and time. A previous refund, fees, channel, fractional amount,
missing evidence or conflicting balance requires separate reconciliation.
Never extend a case to include legitimate messages to make it pass.

Keep writers offline on any failure. The journal records the immutable input
and wallet snapshots before debit. Wallet receipts, deterministic refund IDs and
revenue markers allow the same approved apply to resume a matching prefix.
An unexpected state stops the operation. Do not delete a journal or issue a new
digest to bypass a conflict. A completed verification requires the exact resulting
balances, including any subsequent completed operations from this tool.
