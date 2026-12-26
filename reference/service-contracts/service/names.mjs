// Names that become part of a subject, a stream, a login or a statement are matched in full first.
// An id never has two hyphens in a row (ADR 0006). So what follows an id begins with two hyphens, or two underscores in a
// database: with one, tenant acme of product web-shop and tenant acme-web of product shop would be the same login.
const NAME = /^(?!.*--)[a-z][a-z0-9-]{1,28}[a-z0-9]$/;
export const PRODUCT = 'shop'; export const SERVICES = ['orders', 'billing'];
export const tenant = (t) => { if (typeof t !== 'string' || !NAME.test(t)) throw new Error('not the name of a tenant'); return t; };
export const service = (s) => { if (!SERVICES.includes(s)) throw new Error('not a service of this product'); return s; };
const product = (p) => { if (!/^(?!.*--)[a-z][a-z0-9-]{0,18}[a-z0-9]$/.test(p)) throw new Error('not the name of a product'); return p; };
export const source = (s) => `/${PRODUCT}/${service(s)}`;
/** The space of one tenant and product in the broker. */
export const spaceOf = (t, p = PRODUCT) => ({ prefix: `t.${tenant(t)}.${product(p)}.`, subjects: `t.${t}.${p}.>`, stream: `T_${t}_${p}` });
/** Database and login of one tenant and product. */
export const databaseOf = (t, p = PRODUCT) => `${tenant(t)}__${product(p)}`.replaceAll('-', '_');
/** Credentials in the broker: two for the product, one for the platform. */
export const loginsOf = (t, p = PRODUCT) => ({ send: `${tenant(t)}--${product(p)}-send`, read: `${t}--${p}-read`, platform: `${t}--platform` });
/** A database kept beside the tenant's own, as the damaged one after a restore: <database>__<word>. */
export const copyBeside = (t, name) => { const d = databaseOf(t); if (typeof name !== 'string' || !name.startsWith(`${d}__`) || !/^[a-z0-9]{1,8}$/.test(name.slice(d.length + 2))) throw new Error(`not a copy beside ${d}`); return name; };
export const consumerOf = (receiver) => { if (!/^[a-z]{1,20}\.[a-z]{1,20}$/.test(receiver)) throw new Error('not the name of a receiver'); return receiver.replace('.', '_'); };
