// Each step is outside a transaction: it checks its own result, and a second run finishes what a killed one began.
type Db = import('mongodb').Db;

// A new optional field needs nothing; R2 reads by it, so it gets an index.
export const up = async (db: Db): Promise<void> => {
  await db.collection('item').createIndex({ number: 1 }, { name: 'ix_item_number', maxTimeMS: 5000 });
};
export const down = async (): Promise<void> => { throw new Error('no down in production: correct the schema forward'); };
