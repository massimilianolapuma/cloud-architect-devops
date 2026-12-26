#!/usr/bin/env python3
"""The store, as each of its users. Runs in the Pod `s3` of the namespace rec-store, whose Secrets are
mounted as /creds/<user>.ak and /creds/<user>.sk, and the backup keys as /keys/<server> (32 bytes in base64).

  s3.py <user> <command> [arguments]             what a file holds comes and goes on standard input and output

  setup                          buckets with their lock, users and policies (as root)
  put|get <bucket> <key>         one object; `get` ends with 4 when there is none
  list <bucket> <prefix>         the names
  versions <bucket> <prefix>     one JSON line for each version, with its lock
  backups <server>               one JSON line for each complete base backup, oldest first
  newest-log <server>            name and time of the newest log file
  attack <key>                   what that user may do to a locked file of the bucket `backup`
  control                        deletes a file in a bucket without lock (as root)
  scan <server> <since>          standard input: a value; every version since then, decrypted, unpacked, searched
  rescue <server> <before>       each file's last version before that time, into the bucket `clean` (as root)
  forget <bucket> <prefix>       every version under a prefix, in a bucket without a lock (as root)
  lend <recovery> <folder>       a user for one recovery, which reads that server's folder only; its keys as JSON (as root)
  take-back <recovery>           that user is gone (as root)
  may-read <bucket/file>...      standard input: such keys; what they may do with these files
  copy-objects <folder> [since]  the tenants' objects into a dated folder of the backup account
"""
import base64, datetime as dt, gzip, hashlib, io, json, os, re, secrets, ssl, sys, tarfile, urllib.error, urllib.request
import boto3
from botocore.auth import SigV4Auth
from botocore.awsrequest import AWSRequest
from botocore.config import Config
from botocore.credentials import Credentials
from botocore.exceptions import ClientError

EP, CA = os.environ["ENDPOINT"], "/tls/ca.crt"
AS = sys.argv[1] if len(sys.argv) > 2 else sys.exit(__doc__)
BACKUP, EVIDENCE, OBJECTS, COPIES, SCRATCH, CLEAN = "backup", "evidence", "objects", "copies", "scratch", "clean"
# The shortest that a bucket's rule takes. The design asks for 32; here the bucket goes with its Pod.
LOCK_DAYS = 1


def cred(user, part):
    with open(f"/creds/{user}.{part}") as f:
        return f.read().strip()


def client(user=AS):
    return boto3.client("s3", endpoint_url=EP, verify=CA, region_name="us-east-1",
        aws_access_key_id=cred(user, "ak"), aws_secret_access_key=cred(user, "sk"),
        config=Config(s3={"addressing_style": "path"}, retries={"max_attempts": 3}, connect_timeout=5, read_timeout=60))


def key_for(name):
    """The key of the server under whose path a file lies. A recovered server keeps the key of the first."""
    server = name.split("/")[0]
    f = f"/keys/{server.split('--')[0]}"
    with open(f) as h:
        return dict(SSECustomerAlgorithm="AES256", SSECustomerKey=base64.b64decode(h.read()))


def admin(method, path, body=b"", answer=False):
    url = f"{EP}/rustfs/admin/v3/{path}"
    r = AWSRequest(method=method, url=url, data=body, headers={"x-amz-content-sha256": hashlib.sha256(body).hexdigest()})
    SigV4Auth(Credentials(cred("root", "ak"), cred("root", "sk")), "s3", "us-east-1").add_auth(r)
    q = urllib.request.Request(url, data=body or None, method=method, headers=dict(r.headers))
    try:
        with urllib.request.urlopen(q, context=ssl.create_default_context(cafile=CA), timeout=20) as f:
            return f.read() if answer else f.status
    except urllib.error.HTTPError as e:
        sys.exit(f"store administration: {path.split('?')[0]}: {e.code} {e.read().decode()[:200]}")


READ_BUCKET = ["s3:ListBucket", "s3:GetBucketLocation"]
READ = ["s3:GetObject"]
WRITE = READ + ["s3:PutObject", "s3:AbortMultipartUpload", "s3:ListMultipartUploadParts"]
# user: [(bucket, prefixes, rights on objects)]. Nobody here may delete, lengthen or read an old version.
USERS = {
    "shared": [(BACKUP, ["shared/*", "shared--*"], WRITE)],
    "globex": [(BACKUP, ["tenant-rec-globex/*", "tenant-rec-globex--*"], WRITE)],
    "reader": [(BACKUP, ["*"], READ), (CLEAN, ["*"], READ), (COPIES, ["*"], READ)],
    "incidents": [(EVIDENCE, ["*"], READ + ["s3:PutObject"])],
    "copier": [(OBJECTS, ["*"], READ), (COPIES, ["*"], ["s3:PutObject"])],
    "product": [(OBJECTS, ["*"], WRITE + ["s3:DeleteObject"])],
}


def policy(grants, list_all=True):
    """With list_all=False the names of other folders are closed too. A server that archives needs the whole bucket:
    barman-cloud-check-wal-archive asks for the bucket itself (HeadBucket), which has no prefix."""
    st = []
    for bucket, prefixes, rights in grants:
        if list_all:
            st.append({"Effect": "Allow", "Action": READ_BUCKET + ["s3:ListBucketMultipartUploads"], "Resource": [f"arn:aws:s3:::{bucket}"]})
        else:
            st.append({"Effect": "Allow", "Action": ["s3:GetBucketLocation"], "Resource": [f"arn:aws:s3:::{bucket}"]})
            st.append({"Effect": "Allow", "Action": ["s3:ListBucket"], "Resource": [f"arn:aws:s3:::{bucket}"], "Condition": {"StringLike": {"s3:prefix": prefixes}}})
        st.append({"Effect": "Allow", "Action": rights, "Resource": [f"arn:aws:s3:::{bucket}/{p}" for p in prefixes]})
    return json.dumps({"Version": "2012-10-17", "Statement": st}).encode()


def setup():
    c = client("root")
    have = {b["Name"] for b in c.list_buckets()["Buckets"]}
    for b in (BACKUP, EVIDENCE, OBJECTS, COPIES, SCRATCH, CLEAN):
        if b in have:
            continue
        locked = b in (BACKUP, EVIDENCE, CLEAN)
        c.create_bucket(Bucket=b, **({"ObjectLockEnabledForBucket": True} if locked else {}))
        if locked:
            c.put_object_lock_configuration(Bucket=b, ObjectLockConfiguration={"ObjectLockEnabled": "Enabled",
                "Rule": {"DefaultRetention": {"Mode": "COMPLIANCE", "Days": LOCK_DAYS}}})
        elif b != SCRATCH:
            c.put_bucket_versioning(Bucket=b, VersioningConfiguration={"Status": "Enabled"})
        print("bucket", b, f"locked {LOCK_DAYS} day, COMPLIANCE" if locked else "no lock")
    for user, grants in USERS.items():
        admin("PUT", f"add-canned-policy?name=rec-{user}", policy(grants))
        admin("PUT", "add-user?accessKey=" + cred(user, "ak"), json.dumps({"secretKey": cred(user, "sk"), "status": "enabled"}).encode())
        admin("PUT", f"set-user-or-group-policy?isGroup=false&policyName=rec-{user}&userOrGroup=" + cred(user, "ak"))
        print("user", user, "; ".join(f"{b}/{','.join(p)}: {' '.join(r[3:] for r in x)}" for b, p, x in grants))


def lend(name, folder):
    """A user for one recovery: it reads and lists one server's folder, in the backups and in the clean bucket."""
    if not re.fullmatch(r"recovery--[a-z0-9]{1,10}", name) or not re.fullmatch(r"[a-z0-9-]{1,63}", folder):
        sys.exit("not the name of a recovery or of a folder")
    sk = secrets.token_hex(20)
    admin("PUT", f"add-canned-policy?name=rec-{name}", policy([(BACKUP, [f"{folder}/*"], READ), (CLEAN, [f"{folder}/*"], READ)], list_all=False))
    admin("PUT", f"add-user?accessKey={name}", json.dumps({"secretKey": sk, "status": "enabled"}).encode())
    admin("PUT", f"set-user-or-group-policy?isGroup=false&policyName=rec-{name}&userOrGroup={name}")
    print(json.dumps({"ak": name, "sk": sk}))


def take_back(name):
    if not re.fullmatch(r"recovery--[a-z0-9]{1,10}", name):
        sys.exit("not the name of a recovery")
    if name in json.loads(admin("GET", "list-users", answer=True)):
        admin("DELETE", f"remove-user?accessKey={name}")
    if name in json.loads(admin("GET", "list-users", answer=True)):
        sys.exit(f"the store's user {name} is still there")
    print("TAKEN BACK", name)


def may_read(*files):
    """What a credential on standard input may do with these files (<bucket>/<file>)."""
    k = json.load(sys.stdin)
    c = boto3.client("s3", endpoint_url=EP, verify=CA, region_name="us-east-1", aws_access_key_id=k["ak"], aws_secret_access_key=k["sk"],
        config=Config(s3={"addressing_style": "path"}, retries={"max_attempts": 1}, connect_timeout=5, read_timeout=60))
    for f in files:
        bucket, key = f.split("/", 1)
        sse = key_for(key) if bucket in (BACKUP, CLEAN) else {}
        attempt(f"read {f}", lambda: c.get_object(Bucket=bucket, Key=key, **sse) and None)
        folder = key.split("/")[0] + "/"
        attempt(f"list {bucket}/{folder}", lambda: c.list_objects_v2(Bucket=bucket, Prefix=folder) and None)
        attempt(f"list {bucket}", lambda: c.list_objects_v2(Bucket=bucket) and None)
        attempt(f"write {f}", lambda: c.put_object(Bucket=bucket, Key=key, Body=b"x", **sse) and None)


def every_version(c, bucket, prefix):
    for page in c.get_paginator("list_object_versions").paginate(Bucket=bucket, Prefix=prefix):
        for kind in ("Versions", "DeleteMarkers"):
            for v in page.get(kind, []):
                yield kind, v


def put(bucket, key):
    client().put_object(Bucket=bucket, Key=key, Body=sys.stdin.buffer.read())


def get(bucket, key):
    try:
        sys.stdout.buffer.write(client().get_object(Bucket=bucket, Key=key)["Body"].read())
    except ClientError as e:
        if e.response["Error"]["Code"] == "NoSuchKey":
            sys.exit(4)
        raise


def names(bucket, prefix):
    for page in client().get_paginator("list_objects_v2").paginate(Bucket=bucket, Prefix=prefix):
        for o in page.get("Contents", []):
            print(o["Key"])


def versions(bucket, prefix):
    c = client("root")
    for kind, v in every_version(c, bucket, prefix):
        row = {"key": v["Key"], "version": v["VersionId"], "kind": kind, "latest": v["IsLatest"], "at": v["LastModified"].isoformat()}
        if kind == "Versions":
            try:
                r = c.get_object_retention(Bucket=bucket, Key=v["Key"], VersionId=v["VersionId"])["Retention"]
                row.update(size=v["Size"], mode=r["Mode"], until=r["RetainUntilDate"].isoformat())
            except ClientError as e:
                row.update(size=v["Size"], mode=None, why=e.response["Error"]["Code"])
        print(json.dumps(row))


def backups(server):
    c = client("reader")
    rows = []
    for page in c.get_paginator("list_objects_v2").paginate(Bucket=BACKUP, Prefix=f"{server}/base/"):
        for o in page.get("Contents", []):
            if o["Key"].endswith("/backup.info"):
                text = c.get_object(Bucket=BACKUP, Key=o["Key"], **key_for(o["Key"]))["Body"].read().decode()
                info = dict(line.split("=", 1) for line in text.splitlines() if "=" in line)
                if info.get("status") == "DONE":
                    rows.append({"id": o["Key"].split("/")[2], "end": dt.datetime.fromisoformat(info["end_time"].strip("'\"")).astimezone(dt.timezone.utc).isoformat()})
    for r in sorted(rows, key=lambda r: r["end"]):
        print(json.dumps(r))


def newest_log(server):
    c = client("reader")
    best = None
    for page in c.get_paginator("list_objects_v2").paginate(Bucket=BACKUP, Prefix=f"{server}/wals/"):
        for o in page.get("Contents", []):
            if best is None or o["LastModified"] > best["LastModified"]:
                best = o
    if best:
        print(json.dumps({"key": best["Key"], "at": best["LastModified"].isoformat()}))


def attempt(label, fn):
    try:
        r = fn() or {}
        if r.get("Errors") and not r.get("Deleted"):
            print("REFUSED", label, r["Errors"][0].get("Code"))
        else:
            print("ALLOWED", label)
    except ClientError as e:
        print("REFUSED", label, e.response["Error"].get("Code"))


def attack(key):
    c, root = client(), client("root")
    v = next(v for k, v in every_version(root, BACKUP, key) if k == "Versions" and v["Key"] == key)
    ref = dict(Bucket=BACKUP, Key=key, VersionId=v["VersionId"])
    soon = dt.datetime.now(dt.timezone.utc) + dt.timedelta(minutes=2)
    attempt("delete the version", lambda: c.delete_object(**ref))
    attempt("delete the version, bypassing", lambda: c.delete_object(**ref, BypassGovernanceRetention=True))
    attempt("shorten the lock", lambda: c.put_object_retention(**ref, Retention={"Mode": "COMPLIANCE", "RetainUntilDate": soon}))
    if AS != "root":  # root may hide a file; that is what the reader's and the writers' missing right is for
        attempt("hide it behind a delete marker", lambda: c.delete_object(Bucket=BACKUP, Key=key))
    n = [x for x in every_version(root, BACKUP, key) if x[1]["Key"] == key and x[1]["VersionId"] == v["VersionId"]]
    print("STILL THERE" if n else "GONE", "the version")


def control():
    c = client()
    c.put_object(Bucket=SCRATCH, Key="x", Body=b"x")
    attempt("delete a file without a lock", lambda: c.delete_object(Bucket=SCRATCH, Key="x"))
    print("GONE" if not c.list_objects_v2(Bucket=SCRATCH).get("KeyCount") else "STILL THERE", "the file")


def scan(server, since):
    needle, c = sys.stdin.buffer.read().strip(), client("root")
    if not needle:
        sys.exit("no value to look for")
    start, n = dt.datetime.fromisoformat(since.replace("Z", "+00:00")), 0
    for kind, v in every_version(c, BACKUP, f"{server}/"):
        if kind != "Versions" or v["LastModified"] < start:
            continue
        data = c.get_object(Bucket=BACKUP, Key=v["Key"], VersionId=v["VersionId"], **key_for(v["Key"]))["Body"].read()
        n += 1
        if v["Key"].endswith(".gz"):
            data = gzip.decompress(data)
        if needle in data:
            inside = ""
            if ".tar" in v["Key"]:
                with tarfile.open(fileobj=io.BytesIO(data)) as t:
                    inside = " " + ",".join(m.name for m in t if m.isfile() and needle in t.extractfile(m).read())
            print("HOLDS", v["Key"] + inside)
    print("SEARCHED", n)


def rescue(server, before):
    """What the custodian does after an attack. It takes s3:GetObjectVersion, which the reader does not have."""
    c, end, best = client(), dt.datetime.fromisoformat(before.replace("Z", "+00:00")), {}
    for kind, v in every_version(c, BACKUP, f"{server}/"):
        if kind == "Versions" and v["LastModified"] < end and (v["Key"] not in best or v["LastModified"] > best[v["Key"]]["LastModified"]):
            best[v["Key"]] = v
    for k, v in best.items():
        body = c.get_object(Bucket=BACKUP, Key=k, VersionId=v["VersionId"], **key_for(k))["Body"].read()
        c.put_object(Bucket=CLEAN, Key=k, Body=body, **key_for(k))
    print("RESCUED", len(best))


def copy_objects(folder, since=None):
    c, start, n = client(), dt.datetime.fromisoformat(since.replace("Z", "+00:00")) if since else None, 0
    for page in c.get_paginator("list_objects_v2").paginate(Bucket=OBJECTS):
        for o in page.get("Contents", []):
            if start is None or o["LastModified"] >= start:
                c.put_object(Bucket=COPIES, Key=f"{folder}/{o['Key']}", Body=c.get_object(Bucket=OBJECTS, Key=o["Key"])["Body"].read())
                n += 1
    print("COPIED", n)


def forget(bucket, prefix):
    c, n = client(), 0
    for _, v in list(every_version(c, bucket, prefix)):
        c.delete_object(Bucket=bucket, Key=v["Key"], VersionId=v["VersionId"])
        n += 1
    print("FORGOTTEN", n)


COMMANDS = {f.__name__.replace("_", "-"): f for f in (setup, put, get, versions, backups, newest_log, attack, control, scan, rescue, forget, copy_objects, lend, take_back, may_read)}
COMMANDS["list"] = names
if __name__ == "__main__":
    COMMANDS[sys.argv[2]](*sys.argv[3:])
