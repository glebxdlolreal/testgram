import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { randomBytes } from 'node:crypto';
import { holder, listen } from './socket.mjs';
import { wrap } from './backup.mjs';
import { account, accounts, broadcast, checkConfig, domain, friendly, history, network, nfts, proof, proxy } from './chain.mjs';
import { connect, startBridge, stream } from './bridge.mjs';

const all = fn => Promise.all([1, 2, 3].map(fn));
const holders = () => all(dc => holder(dc, 'key', {}));
const erase = ({ backup }) => all(dc => holder(dc, 'erase', { backup }));
async function store({ parts }) {
  const backup = randomBytes(32).toString('hex');
  const results = await Promise.allSettled([1, 2, 3].map(dc =>
    holder(dc, 'store', { backup, envelope: parts[dc - 1] })));
  if (results.some(r => r.status === 'rejected')) {
    await erase({ backup });
    throw Error();
  }
  return { backup };
}

async function create() {
  const keys = await holders();
  const { stdout } = await promisify(execFile)('./bin/testgram', [network], { encoding: 'buffer', timeout: 5000 });
  try {
    if (stdout.length !== 744 || stdout[66] !== 10) throw Error();
    const address = friendly(stdout.subarray(0, 66).toString());
    const publicKey = stdout.subarray(67, 99).toString('base64');
    const parts = keys.map((key, i) => wrap(stdout.subarray(99 + i * 215, 314 + i * 215),
      Buffer.from(key, 'base64')).toString('base64'));
    return { address, publicKey, ...await store({ parts }) };
  } finally { stdout.fill(0); }
}

listen('engine', {
  health: async () => { await holders(); return checkConfig(); },
  create, holders, store, erase, export: args => holder(args.dc, 'export', args),
  normalize: ({ addresses }) => addresses.map(friendly), domain: () => ({ domain }),
  account, accounts, broadcast, history, network, nfts, proof, proxy, stream, ...connect
});
startBridge();
