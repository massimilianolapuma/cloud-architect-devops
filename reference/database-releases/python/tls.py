"""How a client of PostgreSQL protects its connection. The same rule as dotnet/Tls.cs and typescript/tls.ts.

Encrypted, with the certificate and the host's name verified. Only a server on this machine may go without
the check, as a throwaway test container does: the host is one of three exact names, never a prefix.
DR_DB_CA is a file with the CA to trust, and with it loopback is verified too. There is no other switch.
"""
LOOPBACK = {"127.0.0.1", "::1", "localhost"}


def options(host, ca):
    """The options of libpq for a host and a CA file ("" without one: the CAs of the system)."""
    if host in LOOPBACK and not ca:
        return {"sslmode": "prefer"}
    return {"sslmode": "verify-full", "sslrootcert": ca or "system"}
