// The name of the login of one release. The same rule as python/names.py and dotnet/Names.cs.
// <owner>__r_<release>, as tenant_acme__r_1_6. The id of a tenant may end in digits but never has two hyphens
// in a row, so no owner has "__", and no tenant's name can be another tenant's login. A login is recognised by
// its whole name, never by how it begins: tenant_acme_corp is not a login of tenant_acme.
const OWNER = /^tenant_[a-z][a-z0-9]*(_[a-z0-9]+)*$/; const RELEASE = /^(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})$/;

export function login(owner: string, release: string): string {
  if (!OWNER.test(owner)) throw new Error(`not the owner of a tenant's database: ${JSON.stringify(owner)}`);
  if (!RELEASE.test(release)) throw new Error(`not a release number: ${JSON.stringify(release)}`);
  return `${owner}__r_${release.replace('.', '_')}`;
}
/** The release that a login of this owner is for; null for every other name. */
export function releaseOf(owner: string, name: string): string | null {
  const begin = `${owner}__r_`; const release = OWNER.test(owner) && name.startsWith(begin) ? name.slice(begin.length).replaceAll('_', '.') : '';
  return RELEASE.test(release) && login(owner, release) === name ? release : null;
}
