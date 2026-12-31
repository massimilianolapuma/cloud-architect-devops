// Each step is outside a transaction: it checks its own result, and a second run finishes what a killed one began.
type Db = import('mongodb').Db;

export const up = async (db: Db): Promise<void> => {
  const item = db.collection('item');
  await item.createIndex({ number: 1 }, { name: 'ux_item_number', unique: true, partialFilterExpression: { number: { $type: 'number' } }, maxTimeMS: 5000 });
  const there = (await item.indexes({ maxTimeMS: 5000 })).map((i) => i.name);
  if (there.includes('ux_item_code')) await item.dropIndex('ux_item_code', { maxTimeMS: 5000 });
};
export const down = async (): Promise<void> => { throw new Error('no down in production: correct the schema forward'); };
