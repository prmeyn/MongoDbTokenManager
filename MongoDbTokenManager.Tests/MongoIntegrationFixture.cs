using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using MongoDbService;
using MongoDbTokenManager.Database;

namespace MongoDbTokenManager.Tests;

/// <summary>
/// Per-test MongoDB scope: builds a <see cref="MongoDbTokenService"/> against a uniquely
/// named database and drops it on disposal, so tests cannot interfere with one another.
/// Requires a reachable server; set MONGODB_CONNECTION_STRING to point somewhere other than
/// localhost.
/// </summary>
internal sealed class MongoIntegrationFixture : IAsyncDisposable
{
    private readonly MongoService _mongoService;
    private readonly string _databaseName;

    public MongoDbTokenService TokenService { get; }

    /// <summary>
    /// The raw database, so tests can set up state the service would not create itself - such
    /// as a TTL index left behind by an earlier release.
    /// </summary>
    public IMongoDatabase Database => _mongoService.Database;

    public MongoIntegrationFixture(TimeSpan? cleanupAfterExpiry = null, string? hashPepper = null, List<string>? log = null)
    {
        var connectionString = Environment.GetEnvironmentVariable("MONGODB_CONNECTION_STRING") ?? "mongodb://localhost:27017";
        _databaseName = "TokenManagerTestDb_" + Guid.NewGuid();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                { "MongoDbSettings:ConnectionString", connectionString },
                { "MongoDbSettings:DatabaseName", _databaseName }
            })
            .Build();

        _mongoService = new MongoService(configuration, NullLogger<MongoService>.Instance);
        TokenService = new MongoDbTokenService(_mongoService, cleanupAfterExpiry, hashPepper, log is null ? null : new ListLogger(log));
    }

    /// <summary>Another service over the same database.</summary>
    public MongoDbTokenService Restarted(TimeSpan? cleanupAfterExpiry) => new(_mongoService, cleanupAfterExpiry);

    private sealed class ListLogger(List<string> log) : ILogger<MongoDbTokenService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (log) { log.Add(formatter(state, exception)); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Index creation still running would bring the database back after the drop.
        await TokenService.IndexesSettled;
        // Deliberately not passing TestContext.Current.CancellationToken: cleanup must still
        // run when a test is cancelled or times out, otherwise the database is left behind.
        await _mongoService.Database.Client.DropDatabaseAsync(_databaseName);
    }
}
