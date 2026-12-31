using FluentAssertions;
using NodeGuard.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace NodeGuard.Data.Repositories;

public class UTXOTagRepositoryTests
{
    private readonly Random _random = new();

    private Mock<IDbContextFactory<ApplicationDbContext>> SetupDbContextFactory()
    {
        var dbContextFactory = new Mock<IDbContextFactory<ApplicationDbContext>>();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: "UTXOTagRepositoryTest" + _random.Next())
            .Options;
        var context = () => new ApplicationDbContext(options);
        dbContextFactory.Setup(x => x.CreateDbContext()).Returns(context);
        dbContextFactory.Setup(x => x.CreateDbContextAsync(default)).ReturnsAsync(context);
        return dbContextFactory;
    }

    [Fact]
    public async Task GetByOutpoints_ReturnsEveryTagOfTheGivenOutpointsOnly()
    {
        var dbContextFactory = SetupDbContextFactory();
        var repository = new UTXOTagRepository(null!, null!, dbContextFactory.Object);

        var context = await dbContextFactory.Object.CreateDbContextAsync();
        context.UTXOTags.AddRange(
            new UTXOTag { Key = "frozen", Value = "true", Outpoint = "a:0" },
            new UTXOTag { Key = "analysis", Value = "Processing", Outpoint = "a:0" },
            new UTXOTag { Key = "frozen", Value = "false", Outpoint = "b:1" },
            new UTXOTag { Key = "frozen", Value = "true", Outpoint = "c:2" });
        await context.SaveChangesAsync();

        var result = await repository.GetByOutpoints(new List<string> { "a:0", "b:1", "not-tagged:0" });

        result.Select(t => (t.Outpoint, t.Key)).Should().BeEquivalentTo(new[]
        {
            ("a:0", "frozen"), ("a:0", "analysis"), ("b:1", "frozen")
        });
    }
}
