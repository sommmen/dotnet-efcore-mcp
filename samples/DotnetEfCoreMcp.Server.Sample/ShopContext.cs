using Microsoft.EntityFrameworkCore;

namespace DotnetEfCoreMcp.Server.Sample;

/// <summary>The sample's own tiny EF Core model: the application the server is pointed at. The sample passes its own
/// DLL to <c>--assembly</c>, so the server discovers this context the way it would in any compiled EF Core app.</summary>
public class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
{
    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<Order> Orders => Set<Order>();
}

public class Customer
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string City { get; set; } = string.Empty;

    public List<Order> Orders { get; set; } = [];
}

public class Order
{
    public int Id { get; set; }

    public int CustomerId { get; set; }

    public Customer? Customer { get; set; }

    public string Reference { get; set; } = string.Empty;

    public int TotalInCents { get; set; }
}