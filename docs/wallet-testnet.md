# Testgram native wallet on TON testnet

The base stack leaves `wallet_available=false`. The opt-in Compose overlay starts three
backup holders, the private wallet engine and its public bridge. It also enables the
one-time account migration. Use an isolated test deployment for the first run.

## Build and start

The server image uses the [wallet-engine](https://github.com/dkaraush/wallet-engine)
revision pinned in `wallet-engine/Dockerfile`. The build checks and applies
`testnet.patch` before the locked Rust build. The helper sends its result through a
private pipe; never run it with output redirected to a file or logs. Only a testnet
WalletTg address, its public keys, owner, generation and opaque backup handle enter
EventFlow. No funding wallet belongs in server configuration.

1. Check free space. Rebuild both messenger images from `build/docker` using
   `./1.build-messenger-command-server.sh` and `./2.build-messenger-query-server.sh`.
2. For native streaming, set the optional `TONCENTER_TESTNET_API_KEY` in
   `docker/compose/.env` from a testnet plan with streaming quota. Anonymous REST access is paced at about one request per second;
   a successful WebSocket upgrade can still return a zero connection limit.
   The public HTTP proxy never forwards this key. Keep `wallet_staking=false`,
   `wallet_gasless_daily_transfers=0` and `wallet_transfer_min_nanos=100000000`.
3. From `docker/compose`, use the overlay on **every** invocation for this deployment.
   To make it the local default on Linux, set
   `COMPOSE_FILE=docker-compose.yml:docker-compose.override.yml:wallet-testnet.yml`
   in the local `.env`. Always specify `-p mytelegram`. Equivalent explicit commands:

```sh
docker compose -p mytelegram -f docker-compose.yml -f docker-compose.override.yml -f wallet-testnet.yml config --quiet
docker compose -p mytelegram -f docker-compose.yml -f docker-compose.override.yml -f wallet-testnet.yml build wallet-engine
docker compose -p mytelegram -f docker-compose.yml -f docker-compose.override.yml -f wallet-testnet.yml up -d wallet-engine
docker compose -p mytelegram -f docker-compose.yml -f docker-compose.override.yml -f wallet-testnet.yml ps wallet-engine
```

Health requires all three holders and the testnet config cell at index `-123`.
Active accounts must use the [WalletTg](https://github.com/ton-blockchain/tg-wallet-contract)
trampoline, revision 0 and subwallet ID `0x7fff7ffd`. Engine RPC is on a Unix socket,
not the bridge port. The stock .NET container user and socket group are 1654.
The holders have separate network-disabled containers, sockets and persistent
volumes. These are three logical DCs on one host; host administrators can access
all three. Preserve independent secure volume backups including each holder key.
Loss of any one share prevents reconstruction.

For local verification use Node 22 with node:sqlite. From `wallet-engine/`, run
`npm ci --ignore-scripts` and `npm test`. To run the provisioning and backup
round trip, first extract the binary from the image (otherwise this test skips):

```sh
mkdir -p bin
wallet_container=$(docker create testgram-wallet-engine:testnet)
docker cp "$wallet_container:/app/bin/testgram" bin/testgram
docker rm "$wallet_container"
```

The test uses temporary vaults and independently checks that the three recovered
shares yield the WalletTg public key and testnet contract address. From the
repository root, run `dotnet test source/MyTelegram.slnx` for server checks.

## TLS and routing

Point `testgramton.xie.su` at the nginx host. Allow inbound 80 and 443. Install the
port 80 server block from `docker/nginx/testgramton.conf` first, without the TLS
server. Create `/var/www/testgramton`, run `nginx -t`, reload, then obtain the
certificate using the host's registered ACME account:

```sh
certbot certonly --webroot -w /var/www/testgramton -d testgramton.xie.su
```

Replace the bootstrap vhost with the complete file in nginx's http context.
Run `nginx -t` before reloading. Enable the host's certbot timer, add a deploy hook
to test and reload nginx on renewal, and check `certbot renew --dry-run`.
Keep port 18931 loopback-only. Never log streaming ticket URLs, bridge bodies,
export tokens or session credentials.

- `/bridge/events` is an SSE stream. `/bridge/message` accepts encrypted envelopes.
- `/stream/<ticket>` accepts a single use ticket from `toncenter.getStreamingUrl`
  for up to five minutes. Check an actual ping response, not just HTTP 101.
  With a key, the bridge forwards to TON Center's native testnet streaming API.
  Without a key it polls the REST index every six seconds after the previous
  poll finishes. This supports up to 50 subscriptions, one address per socket,
  for finalized `account_state_change` and `transactions` only. It does not
  deliver pending events. A key with zero streaming quota should be left unset.
- `/api/` only proxies listed testnet read and simulation endpoints. Broadcasting
  requires a validated signed transaction through `wallet.sendTransfer`.
- For an independent testnet signer open
  `https://testgramton.xie.su/confirm?address=<test-only-friendly-address>&amount=100000000`.
  The page displays the destination and amount in nanotons and opens a
  `ton://transfer/` link. Select testnet (-3) and the correct source wallet before
  signing. A mainnet signature cannot be converted. This link initiates a separate
  payment; it does not resubmit a failed Telegram RPC or sign on the server.
  External deposits appear in chain state/history, not the RPC confirmation queue.

## Running mainnet alongside testnet

Load `wallet-mainnet.yml` after `wallet-testnet.yml` and start
`wallet-mainnet-engine`. The mainnet engine uses its own Unix socket, state
volume, three backup holders and TON Center credentials (`TONCENTER_MAINNET_API_KEY`).
Use the nginx `/mainnet/` routes on the same wallet host. Testnet keeps its
existing endpoint, vaults and data. Mainnet uses the WalletTg subwallet ID
`0x7fff7f11`; its users create a wallet explicitly and are never included in
the testnet migration.

Keep `TESTGRAM_WALLET_MAINNET_ENABLED=false` until both messenger services run
the same code. The installed session server rejects private TL constructors,
so Android carries mainnet wallet requests through `toncenter.performApiRequest`
with POST and the reserved endpoint `/testgram/wallet/mainnet/v1`. The payload
and returned `dataJSON.data` carry base64 TL; messenger handles the endpoint
locally, using the original authenticated input and wallet policies. Ordinary
TON Center calls still use the configured chain proxy. Enable the flag on
both messengers, check authenticated state requests in each network, and
verify `wallet_mainnet_available=true` with `help.getAppConfig(hash=0)`. Existing
clients without the network wrapper continue to call testnet. Mainnet and
testnet deposits, balances, history, backups and transfer confirmations are
separate. The testnet explorer is `https://testnet.tonscan.org/`; Android uses
`https://tonviewer.com/` for mainnet.

## Activation and recovery

Use a fresh test deployment with an ordinary Layer 231 Telethon account A already
registered. The following step changes DC routing and starts the migration:

```sh
docker compose -p mytelegram -f docker-compose.yml -f docker-compose.override.yml -f wallet-testnet.yml up -d gateway-server messenger-command-server messenger-query-server
```

The command server snapshots eligible user IDs into EventFlow once. It excludes
deleted, bot, support and system accounts. It then assigns wallets in batches of
25; after restart it resumes pending IDs, without adding later registrations.
An empty pending set means the migration has finished. Do not reset this state,
edit the event store, or discard holder volumes to retry. For a failed batch
check holder health, disk space, socket permissions and testnet access first.
An uncertain write may have committed: reconcile backup handles before any cleanup.

The overlay routes 20543 to DC 1, 20644 to DC 2 and 20643 to DC 3, matching
the generic endpoints in `help.getConfig`. Testgram Android can keep its initial
DC 2 connection on 20443, so that listener must also route to DC 2. Mapping
20443 and 20543 to the same DC causes one of the three wallet requests to fail
with `TOKEN_INVALID`. Check both port combinations after changing the gateway.
Export requires a mature session and SRP if 2FA is set. Each grant
lasts two minutes and is usable once per DC with the same ephemeral public key.
Recover shares only on the signing device. Never record phrases, decrypted shares,
export tokens or signing keys in test reports. Save recovery material securely
before changing ownership or disabling backup.

For wallet OAuth the login service must set `request_wallet: true` and a fresh
64-hex-character dApp `tc_client_id` in the pending OAuth session. Serve a
same-origin HTTPS manifest at `/tonconnect-manifest.json`. The backend reserves
`tc_session_id` for the URL auth request. The client must approve that session,
supply the challenge response and prove ownership for the login domain. Use
`https://testgramton.xie.su/bridge` as the dApp bridge. Ordinary logins omit
the wallet fields.

## Optional providers

- For legacy WALT balances configure `App__WaltBalanceEndpoint` and
  `App__WaltBalanceToken` on both messengers. The operator must provide an HTTPS
  adapter mapping Testgram IDs to the custodial ledger. It receives a bearer
  authenticated POST with JSON `{"userId":123}` and returns
  `{"userId":123,"hasBalance":true,"url":"https://t.me/..."}`. The ID must match
  and the HTTPS link must use the provider authority or t.me. Missing or invalid
  provider data yields `WALT_UNAVAILABLE`. On-chain funds do not count as WALT.
- `App__Push__Apns__VerifyWalletOperations` defaults to false. This is an iOS
  push possession check, not Apple App Attest. It requires matching APNs
  `AuthKeyP8`, `TeamId`, `KeyId`, `BundleId` under `App__Push__Apns__`, a
  registered device and a session server that forwards `invokeWithApnsSecret`
  (#0dae54f8). The installed session server rejects this constructor before
  messenger dispatch; leave the flag off until the session server is updated.
  Check the background push and retry on iOS before rollout. The one-use
  secret expires after 30 seconds and is bound to the account, permanent
  session and original request. Session age and SRP checks still apply.

## Acceptance checks

Use isolated test accounts, final Layer 231 bindings and an unmodified official
client. Check Layer 237 separately. Record public addresses, transaction hashes,
amounts, all fees and individual RPC results. Keep **all** test spending including
fees below 0.5 test TON: reserve room for both transfers and rotation before
funding, and stop if the next operation could exceed the remaining budget.

1. Check A's `wallet.getState` and `help.getAppConfig(hash=0)`. Verify a test-only
   non-bounceable WalletTg address and `wallet_available=true`. Reuse the returned
   hash and expect NotModified. Verify the explorer base is
   `https://testnet.tonscan.org/` and open an actual transaction in the client.
2. Check the public funding address and contract against the external signer.
   Sign the deposit there. Confirm a non-bounced credit in testnet history
   and the updated A balance before continuing. Do not import the funding wallet.
3. Create B after migration. Verify an empty state and `wallet_available=false`.
   A lookup without force should leave B unchanged. Make the funded A request
   B via `wallet.getUserAddresses(force=true)`. Requote B's previous AppConfig
   hash and verify a changed hash and true flag. Repeating the lookup must return
   the same wallet.
4. Sign a 0.1 test TON A → B transfer and confirm both account transactions,
   balances, history by ID and message hash, and the service message in each
   chat. Check the return payment, exact replay with the same random ID,
   conflicting replay and insufficient funds. B needs enough for the return
   amount **and** its fees; use a smaller return payment if needed.
5. Verify three-DC recovery, token reuse rejection, and ownership proof expiry.
   Import A's X into B. Verify B gets X and its balance, A gets a new Z, and
   B's old wallet remains recoverable with its own proof. Reject outside wallets.
   Confirm rotation on chain before submitting the new key proof and changing
   backup state. Ensure old session and export grants no longer work.
6. Exercise TON Connect connect, login, request, decline, disconnect and replay,
   a real WSS subscription, NFT pagination, rates and bot alias limits. Compare
   official client rendering with Telegram where applicable. Gasless, onramp
   and the legacy custodial WALT ledger have no provider here. Expect no onramp
   providers and explicit errors for unavailable operations.

To disable, remove the wallet entry from local `COMPOSE_FILE` (or unset it).
Check that the base `.env` still sets `App__AppConfig__wallet_available=false`,
then recreate the gateway and messengers without the overlay and stop the engine:

```sh
docker compose -p mytelegram -f docker-compose.yml -f docker-compose.override.yml up -d gateway-server messenger-command-server messenger-query-server
docker compose -p mytelegram -f docker-compose.yml -f docker-compose.override.yml -f wallet-testnet.yml stop wallet-engine wallet-dc1 wallet-dc2 wallet-dc3
```

Disable the nginx vhost and check AppConfig again. Preserve all volumes and the
event stream. Rollback stops new operations; it cannot undo a chain transaction.
