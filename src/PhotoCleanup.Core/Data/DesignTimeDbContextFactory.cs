using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace PhotoCleanup.Core.Data;

/// <summary>Lets `dotnet ef migrations add` work without booting the web host.</summary>
public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<PhotoCleanupDbContext>
{
    public PhotoCleanupDbContext CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("PHOTOCLEANUP_CS")
                 ?? "Server=.;Database=PhotoCleanup;Trusted_Connection=True;TrustServerCertificate=True";
        var options = new DbContextOptionsBuilder<PhotoCleanupDbContext>()
            .UseSqlServer(cs)
            .Options;
        return new PhotoCleanupDbContext(options);
    }
}
