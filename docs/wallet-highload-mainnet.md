# NFT Mint Wallet: Mainnet Profile

The mainnet issuer uses the standard TEP-62/TEP-64 collection and item contracts
compiled into `nft-issuer/contracts.json`. New collections use the versioned
`mainnet-v2-<GiftId>` metadata URI and have addresses distinct from legacy
testnet collections. Existing testnet collection addresses remain on the legacy
contract and are never migrated.

Load `wallet-gift-issuer.mainnet.yml` together with `wallet-mainnet.yml` from
`docker/compose/`. Copy `wallet-gift-issuer.mainnet.env.example` to a private
environment file, set a mainnet highload-v3r1 wallet and secret outside the
repository, and keep `TESTGRAM_MAINNET_GIFT_ISSUER_ENABLED=false` until the
wallet and funding have been reviewed. The overlay provides an isolated Unix
socket and journal volume. It does not create a wallet, deploy a collection, or
send a transaction while disabled.

Mainnet RPC and addresses use TON Center's mainnet endpoint and non-test-only
friendly form. The signer checks the mnemonic-derived wallet, network, contract
code hash, and available balance before it signs. Collection and item JSON are
immutable after publication; each item gets its own image URI.

Testnet and mainnet settlement jobs are tagged with their network and processed
inside that network's wallet context. A pending send reuses its journaled BOC
after restart. Mainnet mint/withdraw/deposit acceptance still requires a funded
wallet and external mainnet operation; this profile intentionally leaves those
operations disabled by default.
