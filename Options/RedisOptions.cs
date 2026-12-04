namespace InventoryAPI.Options;

public enum CacheStrategy
{
    TtlOnly,
    DeleteAfterWrite,
    VersionedKey
}

public class RedisOptions
{
    public const string SectionName = "Redis";

    public string ConnectionString { get; set; } = "localhost:6379,abortConnect=false,connectTimeout=1000,syncTimeout=1000";
    public string InstanceName { get; set; } = "InventoryAPI:";
    public int CacheDurationSeconds { get; set; } = 30;
    public CacheStrategy CacheStrategy { get; set; } = CacheStrategy.VersionedKey;
    public bool EnableTestHooks { get; set; } = false;
    public bool FailClosedOnRedisError { get; set; } = false;
}
