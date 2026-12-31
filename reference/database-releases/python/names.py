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


def receivers(owner, own, releases, there):
    """Who gets rights at the end of a run: the logins, and the releases that have none.

    None when the login of the run's own release is missing: then nobody gets any, because its application
    would be left without rights. The release before may be without a login, and that is no error.
    """
    if login(owner, own) not in there:
        return None
    has = [(r, login(owner, r)) for r in releases if r]
    return {"give": [n for _, n in has if n in there], "lacking": [r for r, n in has if n not in there]}
