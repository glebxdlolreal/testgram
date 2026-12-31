import { existsSync, readFileSync } from 'node:fs';
import { gunzipSync } from 'node:zlib';
import sharp from 'sharp';
import { composeGift, renderCover } from './composition.mjs';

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

function requiredDocumentId(attrs, type) {
  const raw = attrs.get(type)?.documentId;
  const id = Number.isSafeInteger(raw) ? String(raw) : raw;
  if (typeof id !== 'string' || !/^[1-9][0-9]{0,18}$/.test(id) || BigInt(id) > 9223372036854775807n)
    throw Error(`Missing real gift ${type} documentId`);
  return id;
}

function readAnimation(root, documentId, type) {
  const jsonPath = `${root}/${documentId}.lottie.json`;
  const tgsPath = `${root}/${documentId}.tgs`;
  let bytes;
  if (existsSync(jsonPath)) bytes = readFileSync(jsonPath);
  else if (existsSync(tgsPath)) bytes = gunzipSync(readFileSync(tgsPath));
  else throw Error(`Missing real gift ${type} animation for document ${documentId}`);
  let animation;
  try { animation = JSON.parse(bytes.toString('utf8')); }
  catch { throw Error(`Invalid Lottie animation for document ${documentId}`); }
  if (!animation || typeof animation !== 'object' || !Array.isArray(animation.layers) ||
      animation.w !== 512 || animation.h !== 512)
    throw Error(`Invalid Lottie animation for document ${documentId}`);
  return animation;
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

// Explorers do not receive Telegram's webPageAttributeUniqueStarGift.
// Bake the same three attributes into both published representations.
export async function renderGift(id, num, values = [], options = {}) {
  const root = sourceRoot(options.artRoot);
  if (num === 'collection') return {
    webp: await readWebp(root, `collection-${String(id)}.webp`, 'collection'), animation: null
  };
  const attrs = attrsFor(values);
  const model = readAnimation(root, requiredDocumentId(attrs, 'model'), 'model');
  const pattern = readAnimation(root, requiredDocumentId(attrs, 'pattern'), 'pattern');
  const backdrop = attrs.get('backdrop');
  if (!backdrop) throw Error('Missing real gift backdrop');
  const animation = Buffer.from(JSON.stringify(composeGift(model, pattern, backdrop)));
  const webp = await renderCover(animation);
  return { webp, animation };
}
