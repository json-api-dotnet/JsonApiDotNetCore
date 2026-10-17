using System.Diagnostics;
using System.Text.Json;
using JetBrains.Annotations;
using JsonApiDotNetCore.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using Xunit;

namespace TestBuildingBlocks;

/// <summary>
/// Base class for a test context that creates a new database and server instance before running tests and cleans up afterward. You can either use this
/// as a fixture on your tests class (init/cleanup runs once before/after all tests) or have your tests class inherit from it (init/cleanup runs once
/// before/after each test). See <see href="https://xunit.net/docs/shared-context" /> for details on shared context usage.
/// </summary>
/// <typeparam name="TStartup">
/// The Startup class that configures the server.
/// </typeparam>
/// <typeparam name="TDbContext">
/// The Entity Framework Core database context that defines the entity models.
/// </typeparam>
[UsedImplicitly(ImplicitUseKindFlags.InstantiatedNoFixedConstructorSignature)]
public class IntegrationTestContext<TStartup, TDbContext> : IntegrationTest, IAsyncLifetime
    where TStartup : IStartup, new()
    where TDbContext : TestableDbContext
{
    private readonly Lazy<WebApplication> _lazyApp;
    private readonly TestControllerProvider _testControllerProvider = new();
    private Action<ILoggingBuilder>? _configureLogging;
    private Action<NpgsqlDbContextOptionsBuilder>? _configureDbContextOptions;
    private Action<DbContextOptionsBuilder>? _configureDbContext;
    private Action<IServiceCollection>? _configureServices;
    private Action<IServiceCollection>? _postConfigureServices;
    private bool _throttleAcquired;

    protected override JsonSerializerOptions SerializerOptions
    {
        get
        {
            var options = App.Services.GetRequiredService<IJsonApiOptions>();
            return options.SerializerOptions;
        }
    }

    public WebApplication App => _lazyApp.Value;

    public IntegrationTestContext()
    {
        _lazyApp = new Lazy<WebApplication>(BuildApp, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public void UseController<TController>()
        where TController : ControllerBase
    {
        _testControllerProvider.AddController(typeof(TController));
    }

    protected override HttpClient CreateClient()
    {
        TestServer testServer = App.GetTestServer();

#pragma warning disable CA2000 // Dispose objects before losing scope
        // Justification: HttpClient takes ownership.
        var logHandler = new XUnitLogHttpMessageHandler
#pragma warning restore CA2000 // Dispose objects before losing scope
        {
            InnerHandler = testServer.CreateHandler()
        };

        return new HttpClient(logHandler)
        {
            BaseAddress = testServer.BaseAddress,
            Timeout = TimeSpan.FromSeconds(200)
        };
    }

    private WebApplication BuildApp()
    {
        var startup = new TStartup();

        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = startup.GetType().Assembly.GetName().Name
        });

        _configureServices?.Invoke(builder.Services);
        startup.ConfigureServices(builder.Services);
        _postConfigureServices?.Invoke(builder.Services);

        builder.Services.TryAddSingleton<TimeProvider>(new FrozenTimeProvider(DefaultDateTimeUtc));
        builder.Services.ReplaceControllers(_testControllerProvider);

        string dbConnectionString =
            $"Host=localhost;Database=JsonApiTest-{Guid.NewGuid():N};User ID=postgres;Password=postgres;Include Error Detail=true;Command Timeout=600";

        builder.Services.AddDbContext<TDbContext>(options =>
        {
            options.UseNpgsql(dbConnectionString, optionsBuilder =>
            {
                optionsBuilder.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                _configureDbContextOptions?.Invoke(optionsBuilder);
            });

            _configureDbContext?.Invoke(options);

            SetDbContextDebugOptions(options);
        });

        if (_configureLogging == null)
        {
            ClearLoggingProvidersInReleaseBuild(builder.Logging);
        }
        else
        {
            _configureLogging.Invoke(builder.Logging);
        }

        builder.Host.UseDefaultServiceProvider(ConfigureServiceProvider);
        builder.WebHost.UseTestServer();

        WebApplication app = builder.Build();
        startup.Configure(app);

        RunOnDatabase(app, static dbContext => dbContext.Database.EnsureCreated());

        app.Start();

        return app;
    }

    [Conditional("DEBUG")]
    private static void SetDbContextDebugOptions(DbContextOptionsBuilder options)
    {
#if NET11_0
        // Turn off detailed errors to workaround bug at https://github.com/dotnet/efcore/issues/39459.
        // Remove after update to first EF Core 11 patch release.
#else
        options.EnableDetailedErrors();
#endif
        options.EnableSensitiveDataLogging();
        options.ConfigureWarnings(static builder => builder.Ignore(CoreEventId.SensitiveDataLoggingEnabledWarning));
    }

    [Conditional("RELEASE")]
    private static void ClearLoggingProvidersInReleaseBuild(ILoggingBuilder loggingBuilder)
    {
        loggingBuilder.ClearProviders();
    }

    public void ConfigureDbContextOptions(Action<NpgsqlDbContextOptionsBuilder> configureDbContextOptions)
    {
        if (_configureDbContextOptions != null && _configureDbContextOptions != configureDbContextOptions)
        {
            throw new InvalidOperationException($"Do not call {nameof(ConfigureDbContextOptions)} multiple times.");
        }

        _configureDbContextOptions = configureDbContextOptions;
    }

    public void ConfigureDbContext(Action<DbContextOptionsBuilder> configureDbContext)
    {
        if (_configureDbContext != null && _configureDbContext != configureDbContext)
        {
            throw new InvalidOperationException($"Do not call {nameof(ConfigureDbContext)} multiple times.");
        }

        _configureDbContext = configureDbContext;
    }

    public void ConfigureLogging(Action<ILoggingBuilder> configureLogging)
    {
        if (_configureLogging != null && _configureLogging != configureLogging)
        {
            throw new InvalidOperationException($"Do not call {nameof(ConfigureLogging)} multiple times.");
        }

        _configureLogging = configureLogging;
    }

    public void ConfigureServices(Action<IServiceCollection> configureServices)
    {
        if (_configureServices != null && _configureServices != configureServices)
        {
            throw new InvalidOperationException($"Do not call {nameof(ConfigureServices)} multiple times.");
        }

        _configureServices = configureServices;
    }

    public void PostConfigureServices(Action<IServiceCollection> postConfigureServices)
    {
        if (_postConfigureServices != null && _postConfigureServices != postConfigureServices)
        {
            throw new InvalidOperationException($"Do not call {nameof(PostConfigureServices)} multiple times.");
        }

        _postConfigureServices = postConfigureServices;
    }

    private void RunOnDatabase(WebApplication app, Action<TDbContext> action)
    {
        AssertThrottleAcquired();

        using IServiceScope scope = app.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TDbContext>();

        action(dbContext);
    }

    public async Task RunOnDatabaseAsync(Func<TDbContext, Task> asyncAction)
    {
        AssertThrottleAcquired();

        await using AsyncServiceScope scope = App.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TDbContext>();

        await asyncAction(dbContext);
    }

    private void AssertThrottleAcquired()
    {
        if (!_throttleAcquired)
        {
            throw new InvalidOperationException("Database throttle not acquired.");
        }
    }

    public async ValueTask InitializeAsync()
    {
        await AcquireDatabaseThrottleAsync();
        _throttleAcquired = true;
    }

    public virtual async ValueTask DisposeAsync()
    {
        try
        {
            if (_lazyApp.IsValueCreated)
            {
                try
                {
                    await RunOnDatabaseAsync(static async dbContext => await dbContext.Database.EnsureDeletedAsync(TestContext.Current.CancellationToken));
                }
                finally
                {
                    await App.StopAsync(TestContext.Current.CancellationToken);
                    await App.DisposeAsync();
                }
            }
        }
        finally
        {
            ReleaseDatabaseThrottle();
            GC.SuppressFinalize(this);
        }
    }
}
