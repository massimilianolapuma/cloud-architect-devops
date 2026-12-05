// MongoDB 8 setup for the tenant-data proof: one database per tenant, one
// user per tenant created in that database with readWrite on it only.
// Run by mongosh --nodb as root (MONGO_INITDB_ROOT_*, authentication on).
// Passwords come from the environment, never from this file.
const root = new Mongo(
  `mongodb://root:${encodeURIComponent(process.env.MONGO_INITDB_ROOT_PASSWORD)}@127.0.0.1:27017/admin?authSource=admin`,
);

const tenants = [
  { id: 'a', pw: process.env.PW_TENANT_A, docs: ['a-1', 'a-2', 'a-3'] },
  { id: 'b', pw: process.env.PW_TENANT_B, docs: ['b-1', 'b-2'] },
];

for (const t of tenants) {
  const name = `tenant_${t.id}`;
  const tdb = root.getDB(name);
  // tenant_id is kept in every document, in every tier.
  tdb.items.insertMany(t.docs.map((payload) => ({ tenant_id: t.id, payload })));
  // Created in the tenant's database, with a role on that database only.
  // Never readAnyDatabase or readWriteAnyDatabase for application users.
  tdb.createUser({ user: name, pwd: t.pw, roles: [{ role: 'readWrite', db: name }] });
}
print('setup done');
