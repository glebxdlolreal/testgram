# NFT Mint Wallet

Testgram's NFT mint issuer must use a TON `wallet_highload_v3r1` contract. The
WalletTg contract used by the Telegram wallet overlay is not the mint wallet.

The prepared testnet mint wallet is:

`0QC5lr8s7yvXqZXZnt1ntd2sGjugO58Nxj0IPnCaIpe3jAX5`

Its code hash is:

`11acad7955844090f283bf238bc1449871f783e7cc0979408d3f4859483e8525`

This matches both reference mainnet wallets. The testnet wallet is active.
Its first deployment was [Blue Star, GiftId 1](https://testnet.tonviewer.com/kQAK2FRi2tEYz64kDJCS38niDFZtYBzxAybjeNzcZ1ZIalHi),
transaction `886b1d1da1a9bf1bc0e19894b28b7a948250036c44cce590010ffc6ec3769188`.

Configuration uses `TESTGRAM_GIFT_ISSUER_WALLET_ADDRESS` and
`TESTGRAM_GIFT_ISSUER_CONTRACT=wallet_highload_v3r1`. Set
`TESTGRAM_GIFT_ISSUER_SECRET_FILE` to a private host file outside the repository.
Compose mounts it only in the issuer. Do not share the signing wallet with
other processes: the issuer allocates its Highload query IDs in SQLite.

Metadata and images are served from `https://testgramnft.xie.su`; the profile's
external link is `https://testgramfragment.xie.su`.

Load both overlays for the testnet issuer. In `docker/compose/.env` set
`COMPOSE_FILE=docker-compose.yml:docker-compose.override.yml:wallet-testnet.yml:wallet-gift-issuer.testnet.yml`.
An explicit `-f` list replaces this setting. Omitting `wallet-testnet.yml`
would remove `/run/testgram/engine.sock` from both messengers, so the issuer
overlay requires the wallet engine. From docker/compose:

```sh
docker compose -p mytelegram run --rm --no-deps wallet-gift-issuer status 1
docker compose -p mytelegram run --rm --no-deps wallet-gift-issuer address 1 40
```

The long-running issuer exposes a private Unix socket to Messenger. The website
has only the separate confirmation socket. An export link expires in ten minutes;
only a POST consumes it. The URL fragment is removed by the page before confirmation.
The command server leases pending jobs in `unique-star-gifts.NftJob`. A successful
withdrawal RPC means the request is reserved; check `NftTransaction` and the
item owner for settlement. A deposit returns a TEP-62 transfer to the issuer
with 0.05 test TON attached. Credit requires both the expected NFT owner and a
finalized transaction with the matching sender and transfer body. An unsigned
deposit remains pending; reissue the same request for the same payload.

`address GIFT_ID [NUM]` calculates an address. `status GIFT_ID [NUM [SLUG]]`
checks code, state, URI and finality on testnet. Supply the exact gift slug for
new items. The CLI is read-only. Only the private withdrawal worker can request
a mint after authorization and reservation.
Pending sends reuse the signed message across restarts. Reconcile expired
requests against the chain; never reset or discard the issuer state volume.

TEP-62 uses non-sequential indices (`next_item_index=-1`): index = Num,
not UniqueId. Supply IDs as decimal strings. Each series has its own TEP-64
collection URI and each item points at `/gift/<slug>.json`.
`TESTGRAM_GIFT_ISSUER_COLLECTION_ADDRESS` pins only
`TESTGRAM_GIFT_ISSUER_COLLECTION_GIFT_ID`. Every positive GiftId is eligible.
The first authorized withdrawal deploys the collection if needed and waits for
the correct code and state before minting. Subsequent withdrawals reuse it.
The title comes from the stored gift. `TESTGRAM_GIFT_ISSUER_SERIES` is an
optional JSON map of title overrides, never an allowlist. Before first mint the
issuer reads both the model and pattern documents as `<DocumentId>.tgs` or
`<DocumentId>.lottie.json` from the `testgram-nft-art` volume. It combines them
with the backdrop colors and renders the WebP from the same scene as the TGS.
Use each exact decimal document ID from `unique-star-gifts.Attributes`, without
rounding it to a JavaScript number. New collections also require
`collection-<GiftId>.webp` from the catalogue artwork.
Changing the metadata base, issuer or compiled code changes collection addresses.
The existing pinned GiftId 1 and any already deployed legacy collection retain
their original `testnet-<GiftId>` code and URI. New series use the distinct v2
collection code and `/gift/collection/testnet-v2-<GiftId>.json` URI; item images have per-item URLs.

In nft-issuer, use Node 22, `npm ci --omit=peer --ignore-scripts`, `npm run compile`
and `npm test`. The compiler checks the pinned TON reference sources. Runtime
uses the checked-in BOCs, without downloading contracts. Mainnet parameters
use a separate prefix and have no signer.
