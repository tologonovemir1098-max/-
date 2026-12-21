using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Rbx.Api.Data;

public class DesignTimeAppDbFactory : IDesignTimeDbContextFactory<AppDb>
{
    public AppDb CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("ConnectionStrings__Default")
            ?? throw new InvalidOperationException("ConnectionStrings__Default is not set.");

        var options = new DbContextOptionsBuilder<AppDb>()
            .UseNpgsql(cs)
            .Options;

        return new AppDb(options);
    }
}
