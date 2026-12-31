// Each step is outside a transaction: it checks its own result, and a second run finishes what a killed one began.
type Db = import('mongodb').Db;

// A small collection. On a large one this is long work, which the migrator only opens after the gate.
export const up = async (db: Db): Promise<void> => {
  await db.collection('item').updateMany({ code: { $exists: true } }, { $unset: { code: '' } }, { maxTimeMS: 5000 });
};
export const down = async (): Promise<void> => { throw new Error('no down in production: correct the schema forward'); };
