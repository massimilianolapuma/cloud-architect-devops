// NATS: one connection for each credential. The space of a tenant and product is a stream; every receiver has a durable consumer.
import { connect } from '@nats-io/transport-node';
import { tls } from './tls.mjs';

const { env } = process;
export function broker({ host = env.SC_NATS_HOST, port = env.SC_NATS_PORT, user, pass, wait = true }) {
  // The servers that a cluster announces are not followed: the rule of the connection was applied to this host.
  return connect({ servers: `${host.includes(':') ? `[${host}]` : host}:${port}`, user, pass, tls: tls(host, env.SC_NATS_CA), inboxPrefix: `_INBOX_${user}`, name: user,
    ignoreClusterUpdates: true, maxReconnectAttempts: wait ? -1 : 0, reconnectTimeWait: 500, timeout: 10000 });
}
