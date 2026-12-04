using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models;

public class Inventory
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Stock { get; set; }

    // Optimistic concurrency token: uncomment [ConcurrencyCheck] during recording
    [ConcurrencyCheck]
    public int Version { get; set; } = 1;
}
