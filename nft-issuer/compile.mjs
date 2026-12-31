import { compileFunc } from '@ton-community/func-js';
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';

const upstream = 'https://raw.githubusercontent.com/ton-blockchain/token-contract/1182ad99413242f09925d50e70ccb7e0e09f94d4/';
const hashes = {
  'stdlib.fc': '67b941b5fd9b900ad2b7f0259e98f8c359521f75107ade4bfc10a7676ada516d',
  'nft/params.fc': '65925e6e45e20dbc836dbec2dfd660e874aa7f1049d187ae543b469018de9a7a',
  'nft/op-codes.fc': 'e25604a74fed44d484af0b68267f9f270dcd075a9b1d34441ed9817d714e0135',
  'nft/nft-item.fc': '96b2245792b157a4e5575aa8e02a549739ba550d589d50fed65c9f3d26a8a551'
};
const sources = Object.fromEntries(await Promise.all(Object.entries(hashes).map(async ([file, digest]) => {
  const res = await fetch(upstream + file);
  const source = await res.text();
  if (!res.ok || createHash('sha256').update(source).digest('hex') !== digest) throw Error('Bad source: ' + file);
  return [file, source];
})));
sources['collection.fc'] = readFileSync('collection.fc', 'utf8');
sources['collection-v2.fc'] = readFileSync('collection-v2.fc', 'utf8');

async function compile(targets) {
  const result = await compileFunc({ targets, sources });
  if (result.status !== 'ok') throw Error(result.message);
  return result.codeBoc;
}
writeFileSync('contracts.json', JSON.stringify({
  collection: await compile(['stdlib.fc', 'collection.fc']),
  collectionV2: await compile(['stdlib.fc', 'collection-v2.fc']),
  item: await compile(Object.keys(hashes))
}, null, 2) + '\n');
