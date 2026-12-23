using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ctrack.Admin.Pages;

/// <summary>One technical table, a page at a time. Only those on the list, and only the columns on it.</summary>
public class DatabaseTableModel(AdminData data) : PageModel
{
    public TechnicalTable Table { get; private set; } = AdminData.TechnicalTables[0];
    public TablePage Rows { get; private set; } = new([], false);
    public int Number { get; private set; } = 1;

    public async Task<IActionResult> OnGetAsync(string id, int number, CancellationToken ct)
    {
        if (AdminData.TechnicalTables.FirstOrDefault(t => t.Id == id) is not { } table) return NotFound();
        Table = table;
        Number = Math.Clamp(number, 1, 100_000);
        Rows = await data.TechnicalTableAsync(table, Number, ct);
        return Page();
    }
}
