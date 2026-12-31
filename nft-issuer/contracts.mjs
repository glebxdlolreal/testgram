import { beginCell, Cell, contractAddress, external, internal, SendMode } from '@ton/core';
import { HighloadWalletV3 } from '@tonkite/highload-wallet-v3';
import code from './contracts.json' with { type: 'json' };

const itemCode = Cell.fromBase64(code.item);
const collectionCode = Cell.fromBase64(code.collection);
const collectionV2Code = Cell.fromBase64(code.collectionV2);
export const testAddress = (address, network = 'testnet') => address.toString({ testOnly: network === 'testnet' });
const content = uri => beginCell().storeUint(1, 8).storeStringTail(uri).endCell();

function unsigned(id) {
  if (typeof id !== 'string' || !/^[1-9][0-9]{0,18}$/.test(id) || BigInt(id) > 9223372036854775807n)
    throw Error('Expected a positive decimal gift id or number');
  return BigInt(id);
}

export function collection(issuer, base, giftId, { version = 'legacy', network = 'testnet', itemBase = base, slug } = {}) {
  unsigned(giftId);
  if (!['legacy', 'v2'].includes(version) || !['testnet', 'mainnet'].includes(network)) throw Error('Invalid collection profile');
  const name = version === 'legacy' ? 'testnet-' + giftId : network + '-v2-' + giftId;
  const uri = base + '/' + name + '.json';
  const init = { code: version === 'legacy' ? collectionCode : collectionV2Code, data: beginCell().storeAddress(issuer)
    .storeRef(content(uri)).storeRef(itemCode).endCell() };
  const address = contractAddress(0, init);
  return {
    name, uri, address, init,
    deploy: () => internal({ to: address, init, value: 50000000n }),
    item(num) {
      const index = unsigned(num);
      const data = beginCell().storeUint(index, 64).storeAddress(address).endCell();
      const item = contractAddress(0, { code: itemCode, data });
      const historical = name + '-' + num;
      const itemName = typeof slug === 'string' && slug.length <= 100 &&
        /^[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*$/.test(slug) && slug.endsWith('-' + num) ? slug : historical;
      const uri = itemBase + '/' + itemName + '.json';
      return {
        name: itemName, address: item, uri, legacyUri: new URL('/metadata/' + historical + '.json', base).href, code: itemCode,
        mint(recipient, queryId) {
          if (recipient.workChain !== 0) throw Error('Recipient outside basechain');
          const body = beginCell().storeUint(1, 32).storeUint(queryId, 64).storeUint(index, 64)
            .storeAddress(recipient).storeRef(content(uri)).endCell();
          return internal({ to: address, value: 90000000n, body });
        }
      };
    }
  };
}

export function walletFor(key, sequence) {
  // Highload v3 stores 1023 bits in each 1024-wide query id block.
  const id = sequence + Math.floor(sequence / 1023);
  if (!Number.isSafeInteger(sequence) || sequence < 0 || id >= 8388606) throw Error('Invalid sequence');
  return new HighloadWalletV3(HighloadWalletV3.restoreSequence(id), key.publicKey);
}

export async function signBatch(key, sequence, createdAt, deployWallet, message) {
  const wallet = walletFor(key, sequence);
  let request;
  await wallet.sendBatch({ external: async body => {
    request = external({ to: wallet.address, init: deployWallet ? wallet.init : undefined, body });
  } }, key.secretKey, {
    createdAt, valuePerBatch: message.info.value.coins + 40000000n,
    messages: [{ message, mode: SendMode.PAY_GAS_SEPARATELY }]
  });
  return request;
}

export function transferBody(queryId, owner, recipient, forwardAmount = 0n, payload) {
  return beginCell().storeUint(0x5fcc3d14, 32).storeUint(queryId, 64)
    .storeAddress(recipient).storeAddress(owner).storeBit(false).storeCoins(forwardAmount)
    .storeMaybeRef(payload).endCell();
}
