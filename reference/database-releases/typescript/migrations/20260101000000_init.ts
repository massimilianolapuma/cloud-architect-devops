// Each step is outside a transaction: it checks its own result, and a second run finishes what a killed one began.
type Db = import('mongodb').Db;

export const up = async (db: Db): Promise<void> => {
  const there = await db.listCollections({ name: 'item' }, { maxTimeMS: 5000 }).toArray();
  if (there.length === 0) await db.createCollection('item', { maxTimeMS: 5000 });
  await db.collection('item').createIndex({ code: 1 }, { name: 'ux_item_code', unique: true, maxTimeMS: 5000 });
};
export const down = async (): Promise<void> => { throw new Error('no down in production: correct the schema forward'); };
