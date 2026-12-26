"""The name of the login of one release. The same rule as dotnet/Names.cs and typescript/names.ts.

<owner>__r_<release>, as tenant_acme__r_1_6. The id of a tenant may end in digits but never has two hyphens in
a row, so no owner has "__", and no tenant's name can be another tenant's login. A login is recognised by
its whole name, never by how it begins: tenant_acme_corp is not a login of tenant_acme.
"""
import re

OWNER = re.compile(r"tenant_[a-z][a-z0-9]*(_[a-z0-9]+)*")
RELEASE = re.compile(r"(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})")


def login(owner, release):
    if not OWNER.fullmatch(owner):
        raise ValueError(f"not the owner of a tenant's database: {owner!r}")
    if not RELEASE.fullmatch(release):
        raise ValueError(f"not a release number: {release!r}")
    return f"{owner}__r_{release.replace('.', '_')}"


def release_of(owner, name):
    """The release that a login of this owner is for; None for every other name."""
    begin = f"{owner}__r_"
    release = name[len(begin):].replace("_", ".") if OWNER.fullmatch(owner) and name.startswith(begin) else ""
    return release if RELEASE.fullmatch(release) and login(owner, release) == name else None
