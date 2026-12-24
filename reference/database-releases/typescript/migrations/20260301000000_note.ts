// Each step is outside a transaction: it checks its own result, and a second run finishes what a killed one began.
type Db = import('mongodb').Db;

// A new optional field needs nothing. The file keeps the list of this build equal on every engine.
export const up = async (_db: Db): Promise<void> => {};
export const down = async (): Promise<void> => { throw new Error('no down in production: correct the schema forward'); };
