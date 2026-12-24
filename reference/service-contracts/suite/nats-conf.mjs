// The broker's configuration: an account for each tenant, and in it one credential that only sends, one that only reads,
// both for this product alone, and one for the platform. The limits of an
// account keep a tenant that fills its space from filling the server for the others. Passwords come from the environment.
import { loginsOf, spaceOf } from '../service/names.mjs';

const { env } = process; const q = JSON.stringify;
export const TENANTS = ['acme', 'globex'];
const account = (t) => {
  const { subjects, stream } = spaceOf(t); const { send, read, platform } = loginsOf(t); const user = (n, pass, publish, subscribe) => `{ user: ${q(n)}, password: ${q(pass)}, permissions: { publish: { allow: ${q(publish)} }, subscribe: { allow: ${q(subscribe)} } } }`;
  const T = t.toUpperCase(); const need = (k) => { if (!env[k]) throw new Error(`${k} is not set`); return env[k]; };
  return `${T}: { jetstream: { max_mem: 24MB, max_file: 24MB }, users: [
    ${user(send, need(`SC_SEND_${T}`), [subjects], [`_INBOX_${send}.>`])}
    ${user(read, need(`SC_READ_${T}`), [`$JS.API.CONSUMER.INFO.${stream}.*`, `$JS.API.CONSUMER.MSG.NEXT.${stream}.*`, `$JS.ACK.${stream}.>`], [`_INBOX_${read}.>`])}
    { user: ${q(platform)}, password: ${q(need('SC_PLATFORM'))} }
  ] }`;
};
if (import.meta.main) console.log(`server_name: cad-svccon
listen: 0.0.0.0:4222
max_payload: 1MB
jetstream: { store_dir: "/run/nats/js", max_memory_store: 64MB, max_file_store: 64MB }
tls: { cert_file: "/run/nats/crt", key_file: "/run/nats/key" }
accounts: {
  ${TENANTS.map(account).join('\n  ')}
}`);
