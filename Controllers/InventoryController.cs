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

        // Simulate processing time to open the race condition window
        await Task.Delay(200);
        item.Stock--;
        try
        {
            await _context.SaveChangesAsync();
             return Ok(new
        {
            Message = "Purchased!",
            RemainingStock = item.Stock
        });
         
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _context.ChangeTracker.Clear();
        }
        }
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