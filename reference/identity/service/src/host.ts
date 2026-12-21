/**
 * The tenant a host names: exactly one label under the base domain, without a port.
 * A wildcard listener also matches hosts of several labels, so they are refused here (D2).
 */
export function tenantOfHost(host: string | undefined, baseDomain: string): string | undefined {
  const name = (host ?? '').toLowerCase().replace(/:\d+$/, '');
  const suffix = `.${baseDomain}`;
  if (!name.endsWith(suffix)) return undefined;
  const label = name.slice(0, -suffix.length);
  return /^[a-z0-9]([a-z0-9-]*[a-z0-9])?$/.test(label) ? label : undefined;
}
