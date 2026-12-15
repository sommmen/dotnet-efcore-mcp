using Microsoft.EntityFrameworkCore;
using RollForwardLib;

namespace RollForwardApp;

/// <summary>Derives from a base class compiled against EF Core 10, so loading this type needs the library's
/// reference to Microsoft.EntityFrameworkCore 10.0.14.0 to bind to the EF Core 11 the app itself resolves.</summary>
public class AppDbContext : LibraryDbContextBase
{
    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
    }
}
