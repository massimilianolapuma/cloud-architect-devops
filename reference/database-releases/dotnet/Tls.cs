namespace Dbrel;

/// <summary>
/// How a client protects its connection. The same rule as python/tls.py and typescript/tls.ts.
/// Encrypted, with the certificate and the host's name verified. Only a server on this machine may go without
/// the check, as a throwaway test container does: the host is one of three exact names, never a prefix.
/// DR_DB_CA is a file with the CA to trust, and with it loopback is verified too. There is no other switch.
/// </summary>
public static class Tls
{
    /// <summary>Whether to verify, and with which CA file (none: the CAs of the system).</summary>
    public static (bool Verify, string? Ca) Rule(string host, string ca) =>
        (ca.Length > 0 || host is not ("127.0.0.1" or "::1" or "localhost"), ca.Length > 0 ? ca : null);
}
