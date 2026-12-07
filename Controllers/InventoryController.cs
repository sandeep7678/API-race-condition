using InventoryAPI.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Controllers;

[ApiController]
[Route("[controller]")]
public class InventoryController : ControllerBase
{
    private readonly AppDbContext _context;

    public InventoryController(AppDbContext context)
    {
        _context = context;
    }

  
[HttpPost("buy")]
public async Task<IActionResult> Buy()
{
    // Simulate processing time under the same test conditions
    await Task.Delay(200);

    var affectedRows = await _context.Inventories
        .Where(i => i.Id == 1 && i.Stock > 0)
        .ExecuteUpdateAsync(setters => setters
            .SetProperty(i => i.Stock, i => i.Stock - 1));

    if (affectedRows == 0)
    {
        var itemExists = await _context.Inventories
            .AnyAsync(i => i.Id == 1);

        if (!itemExists)
        {
            return NotFound(new
            {
                Message = "Inventory item not found."
            });
        }

        return Conflict(new
        {
            Message = "Sold out!",
            RemainingStock = 0
        });
    }

    var remainingStock = await _context.Inventories
        .AsNoTracking()
        .Where(i => i.Id == 1)
        .Select(i => i.Stock)
        .FirstAsync();

    return Ok(new
    {
        Message = "Purchased!",
        RemainingStock = remainingStock
    });
}


    [HttpGet("stock")]
    public async Task<IActionResult> GetStock()
    {
        var item = await _context.Inventories.AsNoTracking().FirstOrDefaultAsync(i => i.Id == 1);
        if (item == null)
        {
            return NotFound(new { Message = "Inventory item not found." });
        }

        return Ok(new
        {
            RemainingStock = item.Stock
        });
    }

    [HttpPost("reset")]
    public async Task<IActionResult> Reset()
    {
        var item = await _context.Inventories.FirstOrDefaultAsync(i => i.Id == 1);
        if (item == null)
        {
            return NotFound(new { Message = "Inventory item not found." });
        }

        item.Stock = 5;
        await _context.SaveChangesAsync();

        return Ok(new
        {
            Message = "Stock reset to 5.",
            RemainingStock = item.Stock
        });
    }
}