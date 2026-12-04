# InventoryAPI Local Environment & Redis Setup

## 1. Starting Redis

### Option A: Local Redis installed on this machine (no Docker required)
Redis `8.12.1` is installed at `/Users/pro/.local/bin/redis-server` and `/Users/pro/.local/bin/redis-cli`:

```bash
/Users/pro/.local/bin/redis-server --bind 127.0.0.1 --port 6379 --dir /Users/pro/.local/var/redis --save "" --appendonly no
```

### Option B: Docker-based Redis (for environments with Docker)
Using Docker Compose ([docker-compose.yml](docker-compose.yml)):

```bash
docker compose up -d
```

Or with a single `docker run` command:

```bash
docker run -d --name inventory-redis -p 6379:6379 redis:7-alpine
```

---

## 2. Checking Redis Connectivity

```bash
/Users/pro/.local/bin/redis-cli ping
# Expected output: PONG
```

(If using Docker: `docker exec inventory-redis redis-cli ping`)

---

## 3. Configuring the Connection String

Settings live in `appsettings.json` (and can be overridden via environment variables without changing code):

```json
"Redis": {
  "ConnectionString": "localhost:6379,abortConnect=false,connectTimeout=1000,syncTimeout=1000",
  "InstanceName": "InventoryAPI:",
  "CacheDurationSeconds": 30,
  "CacheStrategy": "VersionedKey",
  "EnableTestHooks": false,
  "FailClosedOnRedisError": false
}
```

Environment variable overrides (example):

```bash
export Redis__ConnectionString="localhost:6379,abortConnect=false"
export Redis__CacheStrategy="VersionedKey"
```

> **Note:** `EnableTestHooks` is `false` in `appsettings.json` (Production-safe) and `true` only in `appsettings.Development.json`. Set `"EnableTestHooks": false` in `appsettings.Development.json` to disable all `?strategy=`, `?refillDelayMs=`, `?ttlSeconds=`, and `/Inventory/test/clear-cache` hooks in Development too.

---

## 4. Starting the .NET 8 API

Ensure port `5000` is free first (`lsof -i :5000`), then start from `/Users/pro/Documents/InventoryAPI`:

```bash
cd /Users/pro/Documents/InventoryAPI
/Users/pro/.dotnet/dotnet run
```

Or if `/Users/pro/.dotnet` is in your `PATH`:

```bash
dotnet run
```

Verify health:

```bash
curl -s http://localhost:5000/Inventory/health
```

---

## 5. Running the Postman Collection

1. Open **Postman** and import `InventoryAPI.postman_collection.json`.
2. Ensure the collection variable `baseUrl` is `http://localhost:5000`.
3. Open **Postman Console** (`Cmd + Opt + C`) to inspect detailed strategy counts and response-time breakdowns.
4. Run folders `01` through `08` individually or via **Run collection** (Collection Runner).

---

## 6. Resetting the Test Environment

Without overwriting `inventory.db` or removing migrations:

```bash
# Reset SQLite inventory back to 5 and advance cache generation
curl -X POST http://localhost:5000/Inventory/reset

# Optional (Development only): clear TTL/delete keys and advance generation
curl -X POST http://localhost:5000/Inventory/test/clear-cache
```
