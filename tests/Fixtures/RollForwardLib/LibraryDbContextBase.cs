using Microsoft.EntityFrameworkCore;

namespace RollForwardLib;

/// <summary>Base context in a library whose metadata references Microsoft.EntityFrameworkCore 10.0.14.0.</summary>
public abstract class LibraryDbContextBase : DbContext
{
    protected LibraryDbContextBase(DbContextOptions options)
        : base(options)
    {
    }

    public DbSet<Widget> Widgets => Set<Widget>();
}

public class Widget
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}
