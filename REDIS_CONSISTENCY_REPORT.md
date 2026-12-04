# InventoryAPI Redis Cache Consistency Report (Project Dawn)

## 1. Executive Summary

`InventoryAPI` (.NET 8 Web API + EF Core 8.0.11 + SQLite WAL + `StackExchange.Redis` 2.8.16) was extended with Redis cache-aside reads (`GET /Inventory/stock`) while preserving SQLite as the authoritative source of truth and keeping EF Core `[ConcurrencyCheck]` optimistic concurrency intact on `POST /Inventory/buy`.

Three cache consistency strategies were implemented behind `InventoryCacheService` and tested under an identical local workload (`Redis 8.12.1` on `127.0.0.1:6379`, SQLite `inventory.db` in WAL mode, Kestrel `.NET 8.0.428` on `http://localhost:5099`):

- **Strategy A (`TtlOnly`)** served stale stock (`5` instead of `4`) on **10/10** immediate post-commit reads until the TTL expired.
- **Strategy B (`DeleteAfterWrite`)** passed sequential reads (`4 == 4`), but failed the controlled refill-race test: an overlapping slow `GET` repopulated stale `5` after a concurrent `POST /buy` deleted the key, causing the subsequent post-commit `GET` to return stale `5` (`X-Cache-Status: HIT`).
- **Strategy C (`VersionedKey`, selected)** prevented the stale refill race completely (`0` stale responses in controlled race reproduction, `0/100` stale responses across 100 post-commit consistency checks), achieved `1.80 ms` warm-cache `p95` latency (`<= 150 ms` threshold), and passed the 20-request optimistic concurrency regression test (`5` x `200 OK`, `15` x `409 Conflict`, final DB stock `0`).

---

## 2. Three Strategies Compared

| Strategy | Read Path | Write / Reset Path | Controlled Refill Race Outcome | Observed Post-Commit Stale Count | Latency (`p95`) |
|---|---|---|---|---|---|
| **A: `TtlOnly`** | `GET inventory:1:ttl`; on miss load SQLite & `SET ... EX 30` | No Redis invalidation | Always stale until TTL expires | **10 / 10** stale immediately after buy (resolved after `2.2s` on `ttl=2s`) | `2.33 ms` (10 reads) |
| **B: `DeleteAfterWrite`** | `GET inventory:1:del`; on miss load SQLite & `SET ... EX 30` | `DEL inventory:1:del` only after `SaveChangesAsync()` succeeds | **Failed**: slow `GET` overwrote deleted key with `5`; next post-commit `GET` returned stale `5` (`HIT`) | Sequential: `0/1`; Under refill race: **Stale `5`** | `2.51 ms` (race check) / `3.15 ms` (seq) |
| **C: `VersionedKey` (Selected)** | `GET inventory:1:gen` -> `GET inventory:1:v{gen}`; on miss load SQLite & `SET inventory:1:v{gen} ... EX 30` | Atomic `INCR inventory:1:gen` only after `SaveChangesAsync()` succeeds | **Immune**: slow `GET` wrote `5` to `v7`; `Buy` incremented `gen` to `8`; next post-commit `GET` read `v8` (`MISS`) -> **`4`** | **0 / 100** post-commit checks | `1.80 ms` (50 warm `HIT`s) |

---

## 3. Controlled Stale-Cache Refill Race Reproduction

### How the Test Is Controlled
In `Development` only (`_env.IsDevelopment() && _options.EnableTestHooks`), `GET /Inventory/stock` accepts `refillDelayMs` (capped at `15000 ms`). Right after reading `Stock` from SQLite (and *after* capturing the current Redis generation for Strategy C) and *before* calling `StringSetAsync`, `InventoryCacheService` executes `await Task.Delay(delayMs)`.

Deterministic sequence used in Postman (`05` / `06`) and our verification script:
1. `POST /Inventory/test/clear-cache` and `POST /Inventory/reset` initialize SQLite `Stock = 5`.
2. **t = 0 ms**: Start `GET /Inventory/stock?strategy=<B|C>&refillDelayMs=1500`. It misses Redis, reads `Stock = 5` from SQLite (and `gen = 7` under Strategy C), and pauses `1500 ms` before writing to Redis.
3. **t = 300 ms**: Execute `POST /Inventory/buy?strategy=<B|C>`. After its `200 ms` processing delay (`t ~ 500 ms`), SQLite commits `Stock = 4` and Redis invalidates (`DEL` under Strategy B, `INCR gen` `7 -> 8` under Strategy C).
4. **t = 1500 ms**: The original `GET` resumes and writes `5` into Redis.
5. **t > 1500 ms**: A new post-commit `GET /Inventory/stock` verifies what subsequent readers observe.

### Observed Outputs
- **Strategy B (`DeleteAfterWrite`)**:
  - Slow `GET` returned `5`; concurrent `Buy` committed `4` (SQLite `(4, 79)`).
  - Subsequent post-commit `GET` returned **`5`** with `X-Cache-Status: HIT` (`2.51 ms`).
- **Strategy C (`VersionedKey`)**:
  - Slow `GET` wrote `5` to `InventoryAPI:inventory:1:v7`.
  - Concurrent `Buy` committed `4` and atomically incremented `gen` to `8`.
  - Subsequent post-commit `GET` read `gen = 8`, missed `InventoryAPI:inventory:1:v8`, read `4` from SQLite, and returned **`4`** (`3.52 ms`).

### How to Disable the Test Mechanism
- **Automatic in Production**: `appsettings.json` sets `"EnableTestHooks": false`, and `InventoryCacheService.TestHooksActive` requires `IHostEnvironment.IsDevelopment()` **and** `EnableTestHooks == true`. Running with `ASPNETCORE_ENVIRONMENT=Production` returns `404` on `/Inventory/test/clear-cache` and ignores `?strategy=`, `?refillDelayMs=`, and `?ttlSeconds=` (verified: `testHooksEnabled: false`, `clear-cache HTTP 404`, no delay applied).
- **In Development**: Set `"EnableTestHooks": false` in `appsettings.Development.json`.

---

## 4. Consistency Guarantees, Failure Handling, and Limitations

### Why `VersionedKey` Was Selected
1. **Immune to stale refill races**: A reader captures `generation` *before* querying SQLite and can only write to `inventory:1:v{generation}`. Any committed `buy` or `reset` atomically advances the generation via Redis `INCR` (`StringIncrementAsync`), isolating future readers onto `v{newGeneration}`.
2. **Atomic generation management**: `INCR` is single-threaded and atomic inside Redis, avoiding read-increment-write races between concurrent writers.
3. **Clean mutation semantics**: Failed, `NotFound`, `409 Conflict` (`Sold out!`), and `DbUpdateConcurrencyException` attempts never advance the generation.

### Consistency Guarantees & Honest Limitations (No False Linearizability Claim)
- **Guarantee provided**: **Post-commit read-your-writes consistency** once the write request's `INCR` completes and returns HTTP `200`. A new `GET` started after a successful `buy` or `reset` sees the new generation and authoritative SQLite value (`0/100` stale observed).
- **Not strictly linearizable across two stores**: Because SQLite commit (`SaveChangesAsync`) and Redis `INCR` are two separate operations without a distributed transaction:
  1. **In-flight overlap window**: A reader that starts *before* `INCR` completes (including the microsecond between SQLite commit and Redis `INCR`) may still read the old generation and return the pre-update value. That is an overlapping read, not a post-commit read.
  2. **Transient Redis outage during write (`FailClosedOnRedisError: false`)**: Currently configured to **fall back to SQLite** when Redis is unavailable (`X-Cache-Status: BYPASS-FALLBACK` on `GET`, `BYPASS-REDIS-UNAVAILABLE` on `POST`). While Redis is down, `GET` never returns stale cache data (verified: `5 -> 4 -> 5` directly from SQLite). However, if Redis experiences a brief connectivity drop *only* during a `POST` (`INCR` skipped) and recovers before old-key TTL (`30s`) expires, previously cached old-generation entries could remain readable until TTL expiry. Setting `"FailClosedOnRedisError": true` switches the API to fail closed (`HTTP 503`) on Redis errors if strict cache coherence is preferred over availability.
  3. **Redis restart without persistence (`--save ""`)**: If Redis loses all memory and restarts while the API is running, `gen` resets to `0` (`v0` is empty -> cold miss -> reads fresh SQLite). Note that if an in-flight slow reader had previously captured `v0` right before a Redis flush, an external flush could allow `v0` collision; in production, enable Redis persistence (AOF/RDB) or avoid `FLUSHALL` on live traffic.

---

## 5. Actual Acceptance-Test Results

Executed on `http://localhost:5099` (`Development`, `VersionedKey`, Redis `8.12.1`, SQLite WAL):

| Acceptance Criterion | Threshold | Measured Result | Status |
|---|---|---|---|
| **Post-commit consistency** | `0` stale across `100` checks (purchase + reset) | **`0` stale / `100` checks** (`GET` avg `2.57 ms`, `p95` `3.13 ms`) | **PASS** |
| **Warm-cache GET latency** | `p95 <= 150 ms` | `50/50` cache `HIT`s: `min=0.87 ms`, `avg=1.17 ms`, `p50=1.01 ms`, **`p95=1.80 ms`**, `max=4.53 ms` | **PASS** |
| **Concurrency regression** | Starting stock `5`, `20` simultaneous buys -> `5` x `200`, `15` x `409`, final DB `0` | **`5` x `HTTP 200`**, **`15` x `HTTP 409`**, **`0` other**, final `GET` = **`0`**, SQLite `(0, 191)` | **PASS** |
| **Concurrent readers + writers** | Overlapping reads tolerated; post-commit `GET` matches SQLite | `3` buys (`200`), `10` overlapping reads `[5..5]`, post-commit `GET` = **`2`** (SQLite `(2, 85)`) | **PASS** |
| **Redis outage fallback** | Deliberate handling, no stale data returned | Redis stopped -> `GET` `BYPASS-FALLBACK` (`5 -> 4`), `POST` `BYPASS-REDIS-UNAVAILABLE`, `health` `Degraded` | **PASS** |
| **Production hook safety** | Test hooks disabled in Production | `ASPNETCORE_ENVIRONMENT=Production`: `testHooksEnabled: false`, `/test/clear-cache` `404`, query overrides ignored | **PASS** |
