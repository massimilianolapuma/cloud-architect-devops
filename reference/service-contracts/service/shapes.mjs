// The shapes of an order's events in v1 and v2. Every one carries the whole state that a copy keeps.
import { MANIFEST } from '../contracts/releases.mjs';

/** An amount, in cents. */
export const positive = (n) => Number.isSafeInteger(n) && n > 0;
const FIELD = { 'order-address-changed': 'address', 'order-status-changed': 'status' };
/** `major` and `partial` are there for the proof: a version sent early, and an event that carries only what changed. */
export function orderEvent(kind, { order, address, status, amount }, build, { major = MANIFEST[build].sends, partial = false } = {}) {
  const data = { order, address, status, total: major === 1 ? amount : { amount, currency: 'EUR' } };
  const f = FIELD[kind];
  return { type: `orders.${kind}.v${major}`, data: partial && f ? { order, [f]: data[f] } : data };
}
export function readOrder(type, { order, address, status, total }) {
  return { order, address, status, amount: type.endsWith('.v1') ? total : total?.amount };
}
