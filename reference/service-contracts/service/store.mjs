// PostgreSQL: connections and transactions.
import pg from 'pg';
import { tls } from './tls.mjs';

const { env } = process;
export function pool({ host = env.SC_DB_HOST, port = env.SC_DB_PORT, database, user, password, max = 6 }) {
  const p = new pg.Pool({ host, port: Number(port), database, user, password, max, ssl: tls(host, env.SC_DB_CA) ?? false, connectionTimeoutMillis: 10000 });
  p.on('error', () => {}); // a connection that ends while nobody uses it; the next query opens another
  return p;
}
export async function tx(p, work) {
  const c = await p.connect(); let bad;
  try { await c.query('begin'); const r = await work(c); await c.query('commit'); return r; } catch (e) { bad = e; await c.query('rollback').catch(() => {}); throw e; } finally { c.release(bad && !bad.code ? bad : undefined); }
}
/** The engine is away or closing: nothing is wrong with the message. */
export const away = (e) => !e.code || !/^[0-9A-Z]{5}$/.test(e.code) || /^(08|53|57)/.test(e.code);
