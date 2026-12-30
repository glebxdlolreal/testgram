import { existsSync, mkdirSync, readFileSync, writeFileSync, linkSync, unlinkSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { cover } from './art.mjs';

function publish(path, data) {
  const tmp = path + '.' + randomUUID();
  writeFileSync(tmp, data, { mode: 0o644, flag: 'wx' });
  try {
    linkSync(tmp, path);
  } catch (e) {
    if (e.code !== 'EEXIST' || !readFileSync(path).equals(data)) throw Error('Metadata conflict');
  } finally {
    unlinkSync(tmp);
  }
}

async function check(url, data) {
  const response = await fetch(url, { redirect: 'error', signal: AbortSignal.timeout(10000) });
  if (!response.ok || !Buffer.from(await response.arrayBuffer()).equals(data)) throw Error('Publication failed: ' + url);
}

export async function publishMetadata(config, series, giftId, num, catalogTitle) {
  const title = config.titles[giftId] || catalogTitle?.trim() || ('Testgram Gift ' + giftId);
  const target = num ? series.item(num) : series;
  const art = giftId === '1' ? 'blue-star.png' : '/art/' + giftId + '.png';
  const imagePath = '/data/images/' + series.name + '.png';
  const jsonPath = '/data/metadata/' + target.name + '.json';
  const png = existsSync(imagePath) ? readFileSync(imagePath)
    : existsSync(art) ? readFileSync(art) : cover(giftId);
  const image = config.images + '/' + series.name + '.png';
  const json = existsSync(jsonPath) ? readFileSync(jsonPath) : Buffer.from(JSON.stringify({
    name: num ? title + ' #' + num : title,
    description: 'Testgram collectible gifts · TON testnet',
    image, external_link: config.externalLink,
    ...(num ? { attributes: [{ trait_type: 'Number', value: num }] } : {})
  }));
  mkdirSync('/data/images', { recursive: true });
  mkdirSync('/data/metadata', { recursive: true });
  publish(imagePath, png);
  publish(jsonPath, json);
  await Promise.all([check(image, png), check(target.uri, json)]);
}
