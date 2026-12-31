import { DatabaseSync } from 'node:sqlite';
import { beginCell, storeMessage } from '@ton/core';

export class Journal {
  constructor(path) {
    this.db = new DatabaseSync(path);
    this.db.exec(`PRAGMA busy_timeout=5000;
      PRAGMA synchronous=FULL;
      CREATE TABLE IF NOT EXISTS sends (
        seq INTEGER PRIMARY KEY AUTOINCREMENT, target TEXT UNIQUE NOT NULL,
        recipient TEXT NOT NULL, created INTEGER NOT NULL, boc TEXT, confirmed TEXT
      )`);
  }

  async prepare(target, recipient, now, sign) {
    this.db.prepare('INSERT OR IGNORE INTO sends(target,recipient,created) VALUES(?,?,?)')
      .run(target, recipient, now - 60);
    const row = this.db.prepare('SELECT * FROM sends WHERE target=?').get(target);
    if (row.recipient !== recipient) throw Error('Recipient conflict');
    if (row.confirmed) throw Error('Already confirmed; check chain state');
    if (now - row.created >= 86400) throw Error('Expired request; reconcile manually before retry');
    if (row.boc) return row.boc;
    const message = await sign(row.seq - 1, row.created);
    const boc = beginCell().store(storeMessage(message)).endCell().toBoc().toString('base64');
    this.db.prepare('UPDATE sends SET boc=? WHERE target=? AND boc IS NULL AND confirmed IS NULL').run(boc, target);
    return this.db.prepare('SELECT boc FROM sends WHERE target=?').get(target).boc;
  }

  hasSigned(target, recipient) {
    const row = this.db.prepare('SELECT recipient, boc IS NOT NULL AS signed, confirmed FROM sends WHERE target=?').get(target);
    if (row && row.recipient !== recipient) throw Error('Recipient conflict');
    return !!(row?.signed || row?.confirmed);
  }

  confirm(target, tx) {
    this.db.prepare('UPDATE sends SET boc=NULL, confirmed=? WHERE target=? AND confirmed IS NULL').run(tx, target);
  }
}
