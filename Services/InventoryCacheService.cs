using InventoryAPI.Options;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace InventoryAPI.Services;

public sealed class RedisUnavailableException : Exception
{
    public RedisUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed record CachedStockResult(
    int? Stock,
    CacheStrategy Strategy,
    string CacheStatus,
    string? CacheKey,
    long? Generation,
    bool RedisAvailable);

public sealed record CacheUpdateResult(
    CacheStrategy Strategy,
    string Action,
    string? CacheKey,
    long? Generation,
    bool RedisAvailable);

public class InventoryCacheService
{
    private const int DefaultInventoryId = 1;

    private readonly IConnectionMultiplexer _redis;
    private readonly RedisOptions _options;
    private readonly IHostEnvironment _env;
    private readonly ILogger<InventoryCacheService> _logger;

    public InventoryCacheService(
        IConnectionMultiplexer redis,
        IOptions<RedisOptions> options,
        IHostEnvironment env,
        ILogger<InventoryCacheService> logger)
    {
        _redis = redis;
        _options = options.Value;
        _env = env;
        _logger = logger;
    }

    public bool TestHooksActive => _env.IsDevelopment() && _options.EnableTestHooks;

    public CacheStrategy ResolveStrategy(string? strategyOverride)
    {
        if (TestHooksActive
            && !string.IsNullOrWhiteSpace(strategyOverride)
            && Enum.TryParse<CacheStrategy>(strategyOverride, ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return _options.CacheStrategy;
    }

    public async Task<(bool Healthy, string Status)> CheckHealthAsync()
    {
        try
        {
            if (!_redis.IsConnected)
            {
                return (false, "Disconnected");
            }

            var latency = await _redis.GetDatabase().PingAsync();
            return (true, $"Connected ({latency.TotalMilliseconds:F2} ms)");
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger.LogWarning(ex, "Redis health check failed");
            return (false, $"Error: {ex.Message}");
        }
    }

    public async Task<CachedStockResult> GetStockAsync(
        Func<Task<int?>> loadFromDbAsync,
        string? strategyOverride = null,
        int? refillDelayMs = null,
        int? ttlSecondsOverride = null)
    {
        var strategy = ResolveStrategy(strategyOverride);
        var delayMs = TestHooksActive && refillDelayMs is > 0 and <= 15000 ? refillDelayMs.Value : 0;
        var ttlSeconds = TestHooksActive && ttlSecondsOverride is > 0 and <= 300
            ? ttlSecondsOverride.Value
            : _options.CacheDurationSeconds;
        var expiry = TimeSpan.FromSeconds(ttlSeconds);

        try
        {
            if (!_redis.IsConnected)
            {
                throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Redis multiplexer is not connected.");
            }

            var db = _redis.GetDatabase();

            long? generation = null;
            string cacheKey;

            switch (strategy)
            {
                case CacheStrategy.TtlOnly:
                    cacheKey = $"{_options.InstanceName}inventory:{DefaultInventoryId}:ttl";
                    break;
                case CacheStrategy.DeleteAfterWrite:
                    cacheKey = $"{_options.InstanceName}inventory:{DefaultInventoryId}:del";
                    break;
                case CacheStrategy.VersionedKey:
                    var genKey = GetGenerationKey();
                    var genValue = await db.StringGetAsync(genKey);
                    generation = genValue.HasValue && long.TryParse(genValue, out var parsedGen) ? parsedGen : 0;
                    cacheKey = $"{_options.InstanceName}inventory:{DefaultInventoryId}:v{generation}";
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(strategy), strategy, null);
            }

            var cachedValue = await db.StringGetAsync(cacheKey);
            if (cachedValue.HasValue && int.TryParse(cachedValue, out var hitStock))
            {
                return new CachedStockResult(hitStock, strategy, "HIT", cacheKey, generation, true);
            }

            var dbStock = await loadFromDbAsync();
            if (dbStock is null)
            {
                return new CachedStockResult(null, strategy, "NOT-FOUND", cacheKey, generation, true);
            }

            // Development-only controlled timing hook to reproduce the stale-cache refill race deterministically.
            if (delayMs > 0)
            {
                _logger.LogWarning(
                    "Test hook active: pausing {DelayMs} ms before writing stock {Stock} to Redis key {CacheKey}",
                    delayMs,
                    dbStock.Value,
                    cacheKey);
                await Task.Delay(delayMs);
            }

            await db.StringSetAsync(cacheKey, dbStock.Value, expiry);

            return new CachedStockResult(dbStock.Value, strategy, "MISS", cacheKey, generation, true);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger.LogWarning(ex, "Redis unavailable during GET stock (strategy={Strategy}); FailClosed={FailClosed}",
                strategy, _options.FailClosedOnRedisError);

            if (_options.FailClosedOnRedisError)
            {
                throw new RedisUnavailableException("Redis cache is unavailable and FailClosedOnRedisError is enabled.", ex);
            }

            // Fallback to authoritative SQLite so we never return known stale cache data.
            var fallbackStock = await loadFromDbAsync();
            return new CachedStockResult(
                fallbackStock,
                strategy,
                fallbackStock is null ? "NOT-FOUND" : "BYPASS-FALLBACK",
                null,
                null,
                false);
        }
    }

    public async Task<CacheUpdateResult> OnInventoryUpdatedAsync(string? strategyOverride = null)
    {
        var strategy = ResolveStrategy(strategyOverride);

        try
        {
            if (!_redis.IsConnected)
            {
                throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Redis multiplexer is not connected.");
            }

            var db = _redis.GetDatabase();

            switch (strategy)
            {
                case CacheStrategy.TtlOnly:
                    return new CacheUpdateResult(strategy, "NONE-TTL-ONLY", $"{_options.InstanceName}inventory:{DefaultInventoryId}:ttl", null, true);

                case CacheStrategy.DeleteAfterWrite:
                    var delKey = $"{_options.InstanceName}inventory:{DefaultInventoryId}:del";
                    await db.KeyDeleteAsync(delKey);
                    return new CacheUpdateResult(strategy, "DELETED", delKey, null, true);

                case CacheStrategy.VersionedKey:
                    var genKey = GetGenerationKey();
                    var newGeneration = await db.StringIncrementAsync(genKey);
                    var newDataKey = $"{_options.InstanceName}inventory:{DefaultInventoryId}:v{newGeneration}";
                    return new CacheUpdateResult(strategy, "GEN-INCREMENTED", newDataKey, newGeneration, true);

                default:
                    throw new ArgumentOutOfRangeException(nameof(strategy), strategy, null);
            }
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger.LogWarning(ex, "Redis unavailable during post-write cache update (strategy={Strategy}); FailClosed={FailClosed}",
                strategy, _options.FailClosedOnRedisError);

            if (_options.FailClosedOnRedisError)
            {
                throw new RedisUnavailableException("Redis cache invalidation failed and FailClosedOnRedisError is enabled.", ex);
            }

            return new CacheUpdateResult(strategy, "BYPASS-REDIS-UNAVAILABLE", null, null, false);
        }
    }

    public async Task<bool> ClearTestKeysAsync()
    {
        if (!TestHooksActive)
        {
            return false;
        }

        var db = _redis.GetDatabase();
        await db.KeyDeleteAsync($"{_options.InstanceName}inventory:{DefaultInventoryId}:ttl");
        await db.KeyDeleteAsync($"{_options.InstanceName}inventory:{DefaultInventoryId}:del");
        await db.StringIncrementAsync(GetGenerationKey());
        return true;
    }

    private string GetGenerationKey() => $"{_options.InstanceName}inventory:{DefaultInventoryId}:gen";
}
