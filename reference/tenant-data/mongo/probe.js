// One probe of a tenant user, run by mongosh --nodb inside the MongoDB
// container. Every user connects with the same connection-string form,
// authenticating against its own database. Parameters come from the
// environment, so the password never appears on a command line:
//   MUSER, MPW   the user and its password
//   TDB          the database the operation targets
//   OP           count | insert_delete | find | insert
// Prints one JSON line: {"ok":true,...} or {"ok":false,"code":..,"codeName":..}.
const { MUSER, MPW, TDB, OP } = process.env;
const uri = `mongodb://${encodeURIComponent(MUSER)}:${encodeURIComponent(MPW)}@127.0.0.1:27017/${MUSER}?authSource=${MUSER}`;
try {
  const conn = new Mongo(uri);
  const items = conn.getDB(TDB).getCollection('items');
  let res;
  if (OP === 'count') {
    res = { count: items.countDocuments({}) };
  } else if (OP === 'insert_delete') {
    const ins = items.insertOne({ tenant_id: MUSER.replace('tenant_', ''), payload: 'probe-control' });
    const del = items.deleteOne({ _id: ins.insertedId });
    res = { inserted: ins.acknowledged ? 1 : 0, deleted: del.deletedCount, count: items.countDocuments({}) };
  } else if (OP === 'find') {
    res = { found: items.find({}).toArray().length };
  } else if (OP === 'insert') {
    const ins = items.insertOne({ tenant_id: 'x', payload: 'probe-refused' });
    res = { inserted: ins.acknowledged ? 1 : 0 };
  } else {
    throw new Error(`unknown OP ${OP}`);
  }
  print(JSON.stringify({ ok: true, ...res }));
} catch (e) {
  print(JSON.stringify({ ok: false, code: e.code ?? null, codeName: e.codeName ?? null, message: String(e.message) }));
}
