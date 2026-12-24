using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDbService;
using MongoDbTokenManager.Database;
using Xunit;

namespace MongoDbTokenManager.Tests;

/// <summary>What callers see while the database is down, or refuses the expiry index.</summary>
public class DatabaseTroubleTests
{
    private const int TimeoutInMilliseconds = 1000;

    private static ServiceProvider Unreachable()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            { "MongoDbSettings:ConnectionString", $"mongodb://127.0.0.1:1/?serverSelectionTimeoutMS={TimeoutInMilliseconds}&connectTimeoutMS={TimeoutInMilliseconds}" },
            { "MongoDbSettings:DatabaseName", "Unreachable" }
        }).Build());
        services.AddMongoDbServices();
        services.AddMongoDbTokenServices();
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Callers used to try to create the index one after another, each waiting out the driver's
    /// timeout (30 seconds by default), so the tenth waited five minutes.
    /// </summary>
    [Fact]
    public async Task Callers_during_an_outage_each_wait_one_timeout_not_everyone_elses()
    {
        await using var services = Unreachable();
        var tokens = services.GetRequiredService<AbstractTokenService>();
        var elapsed = Stopwatch.StartNew();

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Assert.ThrowsAnyAsync<Exception>(() => tokens.Validate("id", "123456"))));

        Assert.InRange(elapsed.ElapsedMilliseconds, 0, 3 * TimeoutInMilliseconds);
    }

    /// <summary>
    /// The index only cleans up; expiry is checked on every use. A database user who may not create
    /// indexes, for one, used to make every call fail.
    /// </summary>
    [Fact]
    public async Task Tokens_work_when_the_index_cannot_be_created()
    {
        var log = new List<string>();
        await using var fixture = new MongoIntegrationFixture(log: log);
        // 64 indexes is MongoDB's limit, so one more is refused.
        await fixture.Database.GetCollection<BsonDocument>("Tokens").Indexes.CreateManyAsync(
            Enumerable.Range(0, 63).Select(i => new CreateIndexModel<BsonDocument>(new BsonDocument($"Filler{i}", 1))),
            TestContext.Current.CancellationToken);

        var token = await fixture.TokenService.Generate("log", "id", 60, 6);
        Assert.True(await fixture.TokenService.Validate("id", token));
        Assert.True(await fixture.TokenService.ConsumeAndValidate("id", token));
        var expired = await fixture.TokenService.Generate("log", "expired", 1, 6);
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.False(await fixture.TokenService.Validate("expired", expired));

        // Reported, and not once per call.
        for (var i = 0; i < 50 && Count() == 0; i++)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.Equal(1, Count());

        int Count() { lock (log) { return log.Count(entry => entry.Contains("expired tokens are not being deleted")); } }
    }
}
