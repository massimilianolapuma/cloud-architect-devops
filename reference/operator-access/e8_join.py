"""E8: join OpenBao's audit records (one JSON object per line on stdin) from a generated
name to the requester, the approver, the requested path and the time.

Arguments: label=name=hmac ... (the hmac is the name hashed by sys/audit-hash/to-file).
Prints a JSON list, one object per label. Reads only HMAC'd values and values the mounts
leave in clear; prints no credential.
"""
import json
import sys


def leaves(o, p=""):
    if isinstance(o, dict):
        for k, v in o.items():
            yield from leaves(v, f"{p}.{k}")
    elif isinstance(o, list):
        for v in o:
            yield from leaves(v, f"{p}[]")
    elif isinstance(o, str):
        yield p, o


def g(r, *ks):
    for k in ks:
        if not isinstance(r, dict):
            return None
        r = r.get(k)
    return r


def ident(r):
    a = r.get("auth") or {}
    return {
        "display_name": a.get("display_name"),
        "entity_id": a.get("entity_id"),
        "metadata_username": (a.get("metadata") or {}).get("username"),
    }


recs = []
for line in sys.stdin:
    line = line.strip()
    if line.startswith("{"):
        try:
            recs.append(json.loads(line))
        except ValueError:
            pass


def find(val):
    return [(i, p) for i, r in enumerate(recs) for p, v in leaves(r) if v == val]


def wrapped_response(tok_hmac):
    for q in recs:
        if q.get("type") == "response" and g(q, "response", "wrap_info", "token") == tok_hmac:
            return q
    return None


def authorizations(acc_hmac):
    out = []
    for q in recs:
        if q.get("type") == "response" and g(q, "request", "path") == "sys/control-group/authorize" \
                and g(q, "request", "data", "accessor") == acc_hmac:
            out.append({"approver": ident(q), "time": q.get("time"),
                        "approved": g(q, "response", "data", "approved"), "error": q.get("error") or None})
    return out


def trace(label, clear, hmac):
    out = {"label": label, "name": clear}
    hits, cls = find(clear), "clear"
    if not hits and hmac:
        hits, cls = find(hmac), "hash lookup"
    if not hits:
        out["class_of_name"] = "not found"
        return out
    out["class_of_name"] = cls
    out["name_in"] = sorted({f"{recs[i].get('type')} {g(recs[i], 'request', 'path')} {p}" for i, p in hits})
    chains = []
    for i, p in hits:
        r = recs[i]
        if r.get("type") != "response":
            continue
        path = g(r, "request", "path")
        c = {"record": path, "field": p, "time": r.get("time"), "caller": ident(r)}
        orig = None
        if path == "sys/wrapping/unwrap":
            tok = g(r, "request", "data", "token") or g(r, "auth", "client_token")
            orig = wrapped_response(tok) if tok else None
            c["link"] = "unwrap request.data.token = wrap_info.token of the held response (both HMAC'd)"
        else:
            # The request replayed at unwrap keeps the id of the held request; the held
            # response (same request.id) carries the wrapping accessor the approvers used.
            orig = r
            rid = g(r, "request", "id")
            held = [q for q in recs if q.get("type") == "response" and g(q, "request", "id") == rid
                    and g(q, "response", "wrap_info", "accessor")]
            if held:
                orig = dict(r)
                orig["response"] = held[0]["response"]
                c["link"] = "replayed request.id = request.id of the held response (in clear)"
        if orig is not None:
            c["requester"] = ident(orig)
            c["requested_path"] = g(orig, "request", "path")
            c["requested_at"] = held[0].get("time") if path != "sys/wrapping/unwrap" and held else orig.get("time")
            acc = g(orig, "response", "wrap_info", "accessor")
            c["authorizations"] = authorizations(acc) if acc else []
            c["approval_link"] = "authorize request.data.accessor = wrap_info.accessor of the held response (both HMAC'd)" if acc else None
        chains.append(c)
    out["chains"] = chains
    return out


result = []
for arg in sys.argv[1:]:
    label, clear, hmac = arg.split("=", 2)
    result.append(trace(label, clear, hmac))
json.dump(result, sys.stdout)
print()
