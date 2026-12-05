#!/usr/bin/env python3
"""Writes tests/vectors/sync-protocol-vectors.json from an independent Python implementation of the Phase 12 sync protocol
decisions (blueprint 7.3-7.6):
- retry delay after n transport failures: 5 s, 10 s, 30 s, 1 min, 5 min, then 15 min for ever, spread by a jitter given in
  permille (0 = a fifth sooner, 500 = on time, 1000 = a fifth later), in whole milliseconds, truncated;
- how many of the next events go in one batch: at most the event limit, and no more bytes than the byte limit unless it is
  the first event (a batch always carries at least one);
- what a receiver does with a batch given the next sequence it expects: invalid (sequence numbers not running without a hole
  from first to last), gap (starts after the expected one), duplicate (ends before it), accept (acknowledged up to its last);
- which event shapes a server accepts: its own (apply), one older (upcast), newer (gate), older still (refuse);
- the digest a batch signature covers: SHA-256 of "kite-batch-v1|<batch id>|<from>|<to>" then, per event, a new line with
  "<event id>|<seq>|<payload sha-256 hex, lower case>".
Kite.Platform.SyncRules and Kite.Identity.SyncCrypto (C#) must reproduce every vector.
Run: python3 tests/vectors/generators/sync_vectors.py"""
import hashlib, json, random, uuid
from pathlib import Path

rng = random.Random(12)
STEPS = [5, 10, 30, 60, 300, 900]

def backoff_ms(failures, jitter):
    if failures <= 0: return 0
    ms = STEPS[min(failures, len(STEPS)) - 1] * 1000
    j = max(0, min(1000, jitter))
    return ms * (800 + j * 400 // 1000) // 1000

def cut(sizes, max_events, max_bytes):
    total = n = 0
    for s in sizes:
        if n >= max_events or (n > 0 and total + s > max_bytes): break
        total += s; n += 1
    return n

def judge(expected, first, last, seqs):
    if first < 1 or last < first or len(seqs) != last - first + 1: return "Invalid", expected - 1
    if any(seqs[i] != first + i for i in range(len(seqs))): return "Invalid", expected - 1
    if first > expected: return "Gap", expected - 1
    if last < expected: return "Duplicate", expected - 1
    return "Accept", last

def schema(shape, current):
    if shape == current: return "Apply"
    if shape == current - 1: return "Upcast"
    if shape > current: return "Gate"
    return "Refuse"

def digest(batch, first, last, events):
    text = f"kite-batch-v1|{batch}|{first}|{last}"
    for (eid, seq, h) in events: text += f"\n{eid}|{seq}|{h.lower()}"
    return hashlib.sha256(text.encode("utf-8")).hexdigest()

def uid(): return str(uuid.UUID(int=rng.getrandbits(128), version=4))

out = {"backoff": [], "cut": [], "judge": [], "schema": [], "digest": []}
for f in range(-1, 10):
    for j in (0, 1, 250, 499, 500, 777, 1000, 1500, -20):
        out["backoff"].append({"failures": f, "jitter": j, "ms": backoff_ms(f, j)})
for _ in range(60):
    sizes = [rng.choice([10, 200, 4000, 70000, 900000, 3000000]) for _ in range(rng.randint(0, 12))]
    me, mb = rng.choice([1, 3, 5, 500]), rng.choice([1000, 100000, 2 * 1024 * 1024])
    out["cut"].append({"sizes": sizes, "maxEvents": me, "maxBytes": mb, "n": cut(sizes, me, mb)})
cases = [(1, 1, 3, [1, 2, 3]), (4, 1, 3, [1, 2, 3]), (3, 1, 3, [1, 2, 3]), (2, 5, 7, [5, 6, 7]), (5, 5, 5, [5]),
         (1, 0, 2, [0, 1, 2]), (1, 1, 3, [1, 3, 2]), (1, 3, 1, []), (1, 1, 3, [1, 2]), (10, 4, 12, list(range(4, 13)))]
for _ in range(40):
    first = rng.randint(1, 30); last = first + rng.randint(0, 8)
    seqs = list(range(first, last + 1))
    if rng.random() < 0.15 and len(seqs) > 1: seqs[rng.randrange(len(seqs))] += 1
    cases.append((rng.randint(1, 40), first, last, seqs))
for (e, a, b, s) in cases:
    v, ack = judge(e, a, b, s)
    out["judge"].append({"expected": e, "from": a, "to": b, "seqs": s, "verdict": v, "ack": ack})
for cur in (1, 2, 5):
    for sh in range(0, 8):
        out["schema"].append({"schema": sh, "current": cur, "verdict": schema(sh, cur)})
for _ in range(8):
    first = rng.randint(1, 1000); n = rng.randint(0, 5)
    events = []
    for k in range(n):
        payload = json.dumps({"rows": [{"t": "sales.sale", "o": "i", "r": {"id": uid(), "n": rng.randint(1, 99)}}]}, separators=(",", ":"))
        events.append((uid(), first + k, hashlib.sha256(payload.encode()).hexdigest().upper() if k % 2 else hashlib.sha256(payload.encode()).hexdigest()))
    batch = uid(); last = first + max(n, 1) - 1
    out["digest"].append({"batchId": batch, "from": first, "to": last,
                          "events": [{"eventId": a, "seq": b, "payloadSha256": c} for (a, b, c) in events], "sha256": digest(batch, first, last, events)})
out["payloadHash"] = [{"text": t, "sha256": hashlib.sha256(t.encode("utf-8")).hexdigest()} for t in ["", '{"rows":[]}', "مرحبا", "kite"]]
path = Path(__file__).resolve().parents[1] / "sync-protocol-vectors.json"
path.write_text(json.dumps(out, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
print(f"wrote {path} ({sum(len(v) for v in out.values())} vectors)")
