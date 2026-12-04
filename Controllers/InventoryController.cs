using InventoryAPI.Data;
using InventoryAPI.Options;
using InventoryAPI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InventoryAPI.Controllers;

[ApiController]
[Route("[controller]")]
public class InventoryController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly InventoryCacheService _cache;
    private readonly RedisOptions _redisOptions;

    public InventoryController(
        AppDbContext context,
        InventoryCacheService cache,
        IOptions<RedisOptions> redisOptions)
    {
        _context = context;
        _cache = cache;
        _redisOptions = redisOptions.Value;
    }

    [HttpGet("health")]
    public async Task<IActionResult> Health()
    {
        var sqliteConnected = await _context.Database.CanConnectAsync();
        var (redisConnected, redisStatus) = await _cache.CheckHealthAsync();

        var statusCode = sqliteConnected && (redisConnected || !_redisOptions.FailClosedOnRedisError)
            ? StatusCodes.Status200OK
            : StatusCodes.Status503ServiceUnavailable;

        return StatusCode(statusCode, new
        {
            Status = sqliteConnected && redisConnected ? "Healthy" : "Degraded",
            Sqlite = sqliteConnected ? "Connected" : "Disconnected",
            Redis = redisStatus,
            Strategy = _redisOptions.CacheStrategy.ToString(),
            TestHooksEnabled = _cache.TestHooksActive,
            FailClosedOnRedisError = _redisOptions.FailClosedOnRedisError
        });
    }

    [HttpPost("buy")]
    public async Task<IActionResult> Buy([FromQuery] string? strategy = null)
    {
        while (true)
        {
            var item = await _context.Inventories.FirstOrDefaultAsync(i => i.Id == 1);
            if (item == null)
            {
                return NotFound(new { Message = "Inventory item not found." });
            }

            if (item.Stock <= 0)
            {
                return Conflict(new
                {
                    Message = "Sold out!",
                    RemainingStock = item.Stock
                });
            }

            // Simulate processing time
            await Task.Delay(200);
            item.Stock--;

            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                _context.ChangeTracker.Clear();
                continue;
            }

            try
            {
                var cacheUpdate = await _cache.OnInventoryUpdatedAsync(strategy);
                ApplyCacheHeaders(
                    cacheUpdate.Strategy.ToString(),
                    cacheUpdate.Action,
                    cacheUpdate.CacheKey,
                    cacheUpdate.Generation,
                    cacheUpdate.RedisAvailable);
            }
            catch (RedisUnavailableException ex)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    Message = ex.Message,
                    RemainingStock = item.Stock
                });
            }

            return Ok(new
            {
                Message = "Purchased!",
                RemainingStock = item.Stock
            });
        }
    }

    [HttpGet("stock")]
    public async Task<IActionResult> GetStock(
        [FromQuery] string? strategy = null,
        [FromQuery] int? refillDelayMs = null,
        [FromQuery] int? ttlSeconds = null)
    {
        try
        {
            var result = await _cache.GetStockAsync(
                async () =>
                {
                    var item = await _context.Inventories.AsNoTracking().FirstOrDefaultAsync(i => i.Id == 1);
                    return item?.Stock;
                },
                strategy,
                refillDelayMs,
                ttlSeconds);

            if (result.Stock is null)
            {
                return NotFound(new { Message = "Inventory item not found." });
            }

            ApplyCacheHeaders(
                result.Strategy.ToString(),
                result.CacheStatus,
                result.CacheKey,
                result.Generation,
                result.RedisAvailable);

            return Ok(new
            {
                RemainingStock = result.Stock.Value
            });
        }
        catch (RedisUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                Message = ex.Message
            });
        }
    }

    [HttpPost("reset")]
    public async Task<IActionResult> Reset([FromQuery] string? strategy = null)
    {
        var item = await _context.Inventories.FirstOrDefaultAsync(i => i.Id == 1);
        if (item == null)
        {
            return NotFound(new { Message = "Inventory item not found." });
        }

        item.Stock = 5;
        await _context.SaveChangesAsync();

        try
        {
            var cacheUpdate = await _cache.OnInventoryUpdatedAsync(strategy);
            ApplyCacheHeaders(
                cacheUpdate.Strategy.ToString(),
                cacheUpdate.Action,
                cacheUpdate.CacheKey,
                cacheUpdate.Generation,
                cacheUpdate.RedisAvailable);
        }
        catch (RedisUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                Message = ex.Message,
                RemainingStock = item.Stock
            });
        }

        return Ok(new
        {
            Message = "Stock reset to 5.",
            RemainingStock = item.Stock
        });
    }

    [HttpPost("test/clear-cache")]
    public async Task<IActionResult> ClearTestCache()
    {
        if (!_cache.TestHooksActive)
        {
            return NotFound();
        }

        await _cache.ClearTestKeysAsync();
        return Ok(new { Message = "Test cache keys cleared." });
    }

    private void ApplyCacheHeaders(
        string strategy,
        string status,
        string? cacheKey,
        long? generation,
        bool redisAvailable)
    {
        Response.Headers["X-Cache-Strategy"] = strategy;
        Response.Headers["X-Cache-Status"] = status;
        Response.Headers["X-Redis-Available"] = redisAvailable ? "true" : "false";
        if (!string.IsNullOrEmpty(cacheKey))
        {
            Response.Headers["X-Cache-Key"] = cacheKey;
        }
        if (generation.HasValue)
        {
            Response.Headers["X-Cache-Generation"] = generation.Value.ToString();
        }
    }
}
