import { existsSync, readFileSync } from 'node:fs';
import { gunzipSync } from 'node:zlib';
import sharp from 'sharp';

function attrsFor(values = []) {
  return new Map(values.filter(a => a && typeof a.type === 'string').map(a => [a.type, a]));
}

function sourceRoot(root) {
  return root || process.env.NFT_GIFT_ART_ROOT || '/art';
}

// Messenger sends Int64 document IDs as JSON numbers. Node 22 exposes the
// original token to the reviver, before conversion to Number loses digits.
export function preserveDocumentId(key, value, context) {
  return key === 'documentId' && typeof value === 'number' ? context.source : value;
}

function requiredDocumentId(values) {
  const raw = attrsFor(values).get('model')?.documentId;
  const id = Number.isSafeInteger(raw) ? String(raw) : raw;
  if (typeof id !== 'string' || !/^[1-9][0-9]{0,18}$/.test(id) || BigInt(id) > 9223372036854775807n)
    throw Error('Missing real gift model documentId');
  return id;
}

function readModelAnimation(root, documentId) {
  const jsonPath = `${root}/${documentId}.lottie.json`;
  const tgsPath = `${root}/${documentId}.tgs`;
  let bytes;
  if (existsSync(jsonPath)) bytes = readFileSync(jsonPath);
  else if (existsSync(tgsPath)) bytes = gunzipSync(readFileSync(tgsPath));
  else throw Error(`Missing real gift model animation for document ${documentId}`);
  let animation;
  try { animation = JSON.parse(bytes.toString('utf8')); }
  catch { throw Error(`Invalid Lottie animation for document ${documentId}`); }
  if (!animation || typeof animation !== 'object' || !Array.isArray(animation.layers) ||
      !Number.isFinite(animation.w) || !Number.isFinite(animation.h))
    throw Error(`Invalid Lottie animation for document ${documentId}`);
  return bytes;
}

async function readWebp(root, file, label) {
  const path = `${root}/${file}`;
  if (!existsSync(path)) throw Error(`Missing real gift ${label} WebP`);
  const bytes = readFileSync(path);
  const image = sharp(bytes);
  const metadata = await image.metadata();
  if (metadata.format !== 'webp' || metadata.width !== 512 || metadata.height !== 512)
    throw Error(`Invalid gift ${label} WebP`);
  return bytes;
}

// Telegram clients render the model document with their Lottie renderer. Preserve that
// document and publish a WebP from the same source; never infer art from a gift id.
export async function renderGift(id, num, values = [], options = {}) {
  const root = sourceRoot(options.artRoot);
  if (num === 'collection') return {
    webp: await readWebp(root, `collection-${String(id)}.webp`, 'collection'), animation: null
  };
  const documentId = requiredDocumentId(values);
  const animation = readModelAnimation(root, documentId);
  const webp = await readWebp(root, `${documentId}.webp`, `model ${documentId}`);
  return { webp, animation };
}
