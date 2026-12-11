# Dotnet Config Server

![CI](https://github.com/sarmkadan/dotnet-config-server/actions/workflows/ci.yml/badge.svg) ![License](https://img.shields.io/github/license/sarmkadan/dotnet-config-server) ![.NET](https://img.shields.io/badge/.NET-10.0-512BD4) [![Build](https://github.com/sarmkadan/dotnet-config-server/actions/workflows/build.yml/badge.svg)](https://github.com/sarmkadan/dotnet-config-server/actions/workflows/build.yml) [![Docker](https://github.com/sarmkadan/dotnet-config-server/actions/workflows/docker.yml/badge.svg)](https://github.com/sarmkadan/dotnet-config-server/actions/workflows/docker.yml)

A production-grade centralized configuration server for .NET microservices with support for hot reload, encryption, versioning, diff tracking, and webhook notifications.

## Table of Contents

- [Quick Start](#quick-start)
- [Health Checks](#health-checks)
- [Observability](#observability)
- [Authentication](#authentication)
- [Rate Limiting](#rate-limiting)
- [Overview](#overview)
- [Features](#features)
- [Architecture](#architecture)
- [Installation](#installation)
- [Usage Examples](#usage-examples)
- [API Reference](#api-reference)
- [Configuration Reference](#configuration-reference)
- [Deployment](#deployment)
- [Troubleshooting](#troubleshooting)
- [Testing](#testing)
- [Performance](#performance)
- [Related Projects](#related-projects)
- [Contributing](#contributing)
- [License](#license)

## Quick Start

```bash
# Clone and run locally (requires .NET 10 SDK and SQL Server LocalDB)
git clone https://github.com/sarmkadan/dotnet-config-server.git
cd dotnet-config-server
dotnet restore
dotnet ef database update
dotnet run
# API: https://localhost:5001 | Swagger: https://localhost:5001/swagger
```

Or with Docker Compose (no local SQL Server needed):

```bash
docker-compose up
# API: http://localhost:80 | Swagger: http://localhost:80/swagger
```

Create your first configuration:

```bash
curl -s -X POST https://localhost:5001/api/v1/applications \
 -H "Content-Type: application/json" \
 -d '{"name":"MyService","description":"My microservice"}' | jq .

curl -s -X POST https://localhost:5001/api/v1/configurations \
 -H "Content-Type: application/json" \
 -d '{"applicationId":"<id>","environment":"Development","description":"Dev config"}' | jq .
```

## Health Checks

The server registers four checks, exposed on three endpoints:

| Endpoint | Checks included | Purpose |
|----------|-----------------|---------|
| `/health` | all | Full diagnostic view |
| `/health/live` | `process` | Liveness: the process is up and serving requests |
| `/health/ready` | `config-store`, `encryption-keys`, `config-server` | Readiness: safe to route traffic to this instance |

The `config-server` check (`ConfigServerHealthCheck`) is a diagnostic check that covers the configuration root, the change watcher and webhook delivery:

| Signal | Source | Effect when it fails |
|--------|--------|----------------------|
| Configuration root reachable | `IConfigStore.IsReachableAsync()` | **Unhealthy** |
| Watcher running | `ConfigWatcherStatus.IsRunning`, set when the change event subscriptions are wired at startup and cleared on shutdown | **Degraded** |
| Last reload time | `ConfigWatcherStatus.LastReloadUtc`, set each time a configuration change event is handled successfully | Reported as data only (`never` until the first change) |
| Last webhook delivery | Most recent `WebhookDelivery` by `SentAt` (or `CreatedAt` if not yet sent) | **Degraded** if its status is `Failed`; **Unhealthy** if the query itself fails |

Status codes follow the ASP.NET Core defaults: `Healthy` and `Degraded` return `200 OK`, and `Unhealthy` returns `503 Service Unavailable`. A degraded watcher or failed webhook delivery therefore does not take the instance out of rotation on its own.

By default the endpoints return only the status word. To see the diagnostic data (`configRootReachable`, `watcherRunning`, `lastReloadUtc`, `lastWebhookDeliveryStatus`, `lastWebhookDeliveryStatusCode`, `lastWebhookDeliveryUtc`), replace the `app.MapHealthChecks("/health")` call in `Program.cs` with one that uses a custom response writer:

```csharp
app.MapHealthChecks("/health", new HealthCheckOptions
{
    ResponseWriter = async (context, report) =>
    {
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new
        {
            status = report.Status.ToString(),
            checks = report.Entries.Select(e => new
            {
                name = e.Key,
                status = e.Value.Status.ToString(),
                description = e.Value.Description,
                data = e.Value.Data
            })
        });
    }
});
```

Example response from the `config-server` check when the watcher has stopped:

```json
{
  "name": "config-server",
  "status": "Degraded",
  "description": "Configuration watcher is not running.",
  "data": {
    "configRootReachable": true,
    "watcherRunning": false,
    "lastReloadUtc": "2026-10-14T09:12:44.0310000Z",
    "lastWebhookDeliveryStatus": "Success",
    "lastWebhookDeliveryStatusCode": 200,
    "lastWebhookDeliveryUtc": "2026-10-14T09:10:02.5520000Z"
  }
}
```

The check is registered in `Program.cs` with `AddConfigServerHealthCheck()`, which lives in `Infrastructure/HealthCheckBuilderExtensions.cs`. It also registers the `ConfigWatcherStatus` singleton. If you host the services in another application, call it the same way:

```csharp
builder.Services.AddHealthChecks()
    .AddConfigServerHealthCheck();
```

Diagnostic output is redacted: `ToString()` and the debugger display of `ConfigurationKey` hide `Value` and `DefaultValue` for encrypted or sensitive keys, and `WebhookSubscription` hides its `Secret`, its custom header values, and everything in its URL except the authority.

## Observability

The change watcher (`WatchService`) and webhook delivery (`WebhookNotifier`, `WebhookService`) emit metrics and structured logs.

### Metrics

All instruments are published on the meter **`DotnetConfigServer`** (exported as `ConfigServerTelemetry.MeterName`).

| Instrument | Type | Tags | Meaning |
|---|---|---|---|
| `config_reloads_total` | Counter | none | Change events dispatched to at least one watch subscriber. |
| `webhook_deliveries_total` | Counter | `status`: `success` or `failure` | Webhook HTTP deliveries. A non-2xx response or a transport exception counts as `failure`. |
| `reload_duration_ms` | Histogram (ms) | none | Time to run all subscriber callbacks for one change event. |

### Log events

Log messages carry the following event ids, so they can be filtered or routed by id:

| Id | Name | Emitted when |
|---|---|---|
| 1001 | `WatchStarted` | A subscriber is registered with `WatchService.Watch`. |
| 1002 | `WatchStopped` | A subscription is disposed, or `WatchService` is disposed. |
| 1003 | `ConfigReloaded` | A change event is dispatched to subscribers. |
| 1004 | `WatchSubscriberFailed` | A subscriber callback throws. |
| 2001 | `WebhookNotificationStarted` | A domain event is fanned out to webhook subscriptions. |
| 2002 | `WebhookNotificationFailed` | Fan-out fails before any delivery is attempted. |
| 2010 | `WebhookSent` | A webhook endpoint returns a 2xx response. |
| 2011 | `WebhookFailed` | A webhook endpoint returns a non-2xx response or the request throws. |

### Exporting to OpenTelemetry

The meter is not exported by default. Add the `OpenTelemetry.Extensions.Hosting` package and an exporter of your choice, then add the meter by name:

```csharp
using OpenTelemetry.Metrics;

builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics
        .AddMeter("DotnetConfigServer")
        .AddAspNetCoreInstrumentation()
        .AddOtlpExporter());
```

To scrape Prometheus instead, replace `AddOtlpExporter()` with `AddPrometheusExporter()` from `OpenTelemetry.Exporter.Prometheus.AspNetCore` and map the endpoint with `app.MapPrometheusScrapingEndpoint()`. The counter names are exported as-is, with `_total` already present, so `config_reloads_total` appears unchanged in Prometheus.

To confirm the instruments are emitting without an exporter, subscribe a `MeterListener` to `DotnetConfigServer` and filter on the instrument names above, as `tests/dotnet-config-server.Tests/WatchServiceMetricsTests.cs` does.

## Authentication

Callers identify themselves with the `X-API-Key` header. The value must match the `ApiKey` of an active, non-deleted application. A request with no key, an unknown key, or the key of a deactivated or deleted application gets `401 Unauthorized`.

```bash
curl -i -H "X-API-Key: <api-key>" https://localhost:5001/api/v1/applications
```

The health endpoints (`/health`, `/health/live`, `/health/ready`) and, in Development, the OpenAPI document and Swagger UI stay anonymous.

**Default: `RequireApiKey` is `true`.** The option is `DotnetConfigServer:RequireApiKey`. Set it to `false` only for local development or tests; every endpoint is then anonymous. For example, for a local run:

```bash
DotnetConfigServer__RequireApiKey=false dotnet run
```

Creating an application (`POST /api/v1/applications`) also requires a key, so the first application has to be created while `RequireApiKey` is `false`. The server does not generate keys on create: send an `apiKey` value in the request body that you generate yourself, keep it, then set `RequireApiKey` back to `true`.

Limitations:

- API keys are stored as plain text in the `Applications` table, so anyone who can read that table can use them.
- Authentication only identifies the calling application. Controllers do not check which application owns the configuration they touch, so any authenticated application can read and change another application's configuration.

## Rate Limiting

`RateLimitingMiddleware` caps the number of requests each client can make per minute using a fixed-window counter. The client is identified by the `X-API-Key` header when it is present, and by the remote IP address otherwise. Requests over the limit receive `429 Too Many Requests` with a `Retry-After` header and the body `{ "error": "Rate limit exceeded" }`.

Every response carries the following headers:

| Header | Value |
|--------|-------|
| `X-RateLimit-Limit` | Configured requests per minute |
| `X-RateLimit-Remaining` | Requests left in the current window (never negative) |
| `X-RateLimit-Reset` | Unix time, in seconds, when the current window ends |

Settings live under `DotnetConfigServer:RateLimit` in `appsettings.json` and are bound to `RateLimitOptions`:

| Setting | Default | Description |
|---------|---------|-------------|
| `RequestsPerMinute` | `100` | Maximum requests per client per window (1-10000) |
| `RetryAfterSeconds` | `60` | Minimum `Retry-After` value on a 429 response (1-3600). The header is raised to the time left in the window when that is longer |
| `EnableRateLimiting` | `true` | When `false`, the middleware passes every request through |
| `UseDistributedStore` | `false` | When `true`, counters are kept in `IDistributedCache` so all instances share one limit |
| `RateLimitExemptPaths` | `[]` | Not read by the middleware yet, so it currently has no effect |

Counter storage is selected by `UseDistributedStore`:

- **`InMemoryRateLimitStore`** (default) keeps counters in the process. Each instance enforces the limit on its own, so behind a load balancer the effective limit is `RequestsPerMinute` multiplied by the number of instances.
- **`DistributedRateLimitStore`** keeps counters in `IDistributedCache`, giving one combined limit across instances. It reads, increments and writes the counter without an atomic operation, so a few extra requests can slip through when many instances hit the same client at the same moment. The default `AddDistributedMemoryCache()` call in `Program.cs` is process-local, so for real multi-instance use register a shared cache such as Redis or SQL Server before the rate-limit block in `Program.cs`.

The window is fixed at one minute, so a client can send up to twice the limit across a window boundary (the end of one window followed by the start of the next).

Example configuration that allows 300 requests per minute per client, shared across instances through Redis:

```json
{
  "DotnetConfigServer": {
    "RateLimit": {
      "RequestsPerMinute": 300,
      "RetryAfterSeconds": 30,
      "UseDistributedStore": true
    }
  }
}
```

```csharp
// Program.cs - register a shared cache before the rate-limit setup
builder.Services.AddStackExchangeRedisCache(options =>
{
    options.Configuration = builder.Configuration.GetConnectionString("Redis");
});
```

Calling the API past the limit returns a response like this:

```bash
curl -i -H "X-API-Key: <api-key>" https://localhost:5001/api/v1/applications
```

```http
HTTP/1.1 429 Too Many Requests
X-RateLimit-Limit: 300
X-RateLimit-Remaining: 0
X-RateLimit-Reset: 1761383460
Retry-After: 30
Content-Type: application/json; charset=utf-8

{"error":"Rate limit exceeded"}
```

## Application

The `Application` class represents a client application that can have configurations managed by the Dotnet Config Server. It serves as the container for all configuration data and provides essential metadata including API keys, webhook URLs, and version history settings. Applications can be activated or deactivated, and each maintains a count of its configurations for quick reference.

Each application has a unique identifier, a human-readable name, a URL-friendly slug, and optional description. It includes security credentials (API key and optional secret key), configuration limits (max version history), and auto-reload capabilities for real-time configuration updates.



### Usage Example

```csharp
using DotnetConfigServer.Models;
using System;

// Create a new application for an order processing service
var orderServiceApp = new Application
{
    Name = "OrderProcessingService",
    Description = "Order processing microservice with payment integration",
    Slug = "order-processing-service",
    CreatedBy = "backend-team@example.com",
    IsActive = true,
    EnableAutoReload = true,
    MaxVersionHistory = 50, // Keep 50 versions of configuration history
    WebhookUrl = "https://order-service.example.com/config/webhook"
};

// Generate secure API keys for authentication
orderServiceApp.GenerateNewApiKey();
orderServiceApp.GenerateNewSecretKey(); // Optional for additional security

Console.WriteLine($"Created application: {orderServiceApp.Name}");
Console.WriteLine($"API Key: {orderServiceApp.ApiKey}");
Console.WriteLine($"Secret Key: {orderServiceApp.SecretKey}");
Console.WriteLine($"Configuration Count: {orderServiceApp.ConfigurationCount}");

// Validate the application configuration
try
{
    orderServiceApp.Validate();
    Console.WriteLine("Application configuration is valid!");
}
catch (ValidationException ex)
{
    Console.WriteLine($"Validation failed: {ex.Message}");
    foreach (var error in ex.Errors)
    {
        Console.WriteLine($" {error.Key}: {error.Value}");
    }
}

// Update last accessed timestamp
orderServiceApp.UpdateLastAccess();

// Deactivate the application when it's no longer needed
orderServiceApp.Deactivate("admin@example.com");
Console.WriteLine($"Application active status: {orderServiceApp.IsActive}");

// Activate the application when needed
orderServiceApp.Activate("admin@example.com");
Console.WriteLine($"Application active status: {orderServiceApp.IsActive}");

// Get a summary view (without sensitive data)
var summary = orderServiceApp.GetSummary();
Console.WriteLine($"Application summary - {summary.Name} ({summary.Id}): {summary.ConfigurationCount} configurations");
```

## ApplicationDbContext

The `ApplicationDbContext` is the Entity Framework Core database context that serves as the primary interface between the application and the database. It manages all database operations including CRUD operations for configurations, applications, webhook subscriptions, audit logs, and encryption keys. The context provides access to all entity collections through its `DbSet<T>` properties, enabling comprehensive configuration management with built-in validation, encryption, and versioning capabilities.

**Key Features:**
- Manages 14 different entity types covering the entire configuration lifecycle
- Supports Entity Framework Core migrations for database schema management
- Provides optimized indexing for common query patterns
- Enables change tracking and audit logging automatically
- Integrates with dependency injection for testability and flexibility

### Usage Example

```csharp
// Configure DbContext with SQL Server (appsettings.json)
services.AddDbContext<ApplicationDbContext>(options =>
options.UseSqlServer(Configuration.GetConnectionString("DefaultConnection")));

// Constructor injection in a service
public class ConfigurationService
{
    private readonly ApplicationDbContext _context;

    public ConfigurationService(ApplicationDbContext context)
    {
        _context = _context;
    }

    public async Task<Application> GetApplicationBySlugAsync(string slug)
    {
        return await _context.Applications
            .Include(a => a.Configurations)
            .ThenInclude(c => c.Versions)
            .FirstOrDefaultAsync(a => a.Slug == slug);
    }

    public async Task AddConfigurationAsync(Configuration configuration)
    {
        _context.Configurations.Add(configuration);
        await _context.SaveChangesAsync();
    }

    public async Task UpdateConfigurationAsync(Configuration configuration)
    {
        _context.Configurations.Update(configuration);
        await _context.SaveChangesAsync();
    }

    public async Task<List<Configuration>> GetActiveConfigurationsAsync(int applicationId)
    {
        return await _context.Configurations
            .Where(c => c.ApplicationId == applicationId && c.IsActive)
            .ToListAsync();
    }

    public async Task<List<WebhookDelivery>> GetFailedWebhookDeliveriesAsync(int subscriptionId)
    {
        return await _context.WebhookDeliveries
            .Where(d => d.WebhookSubscriptionId == subscriptionId && d.Status == "failed")
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync();
    }
}

// Usage in a controller
[ApiController]
[Route("api/v1/configurations")]
public class ConfigurationController : ControllerBase
{
    private readonly ApplicationDbContext _context;

    public ConfigurationController(ApplicationDbContext context)
    {
        _context = context;
    }

## BaseRepository

The `BaseRepository<T>` class is an abstract generic repository implementation that provides common CRUD operations for Entity Framework Core entities. It serves as a foundation for concrete repository implementations, handling database operations such as retrieving entities by ID, adding, updating, and deleting entities, as well as retrieving all entities and saving changes to the database. The repository includes error handling and logging capabilities to ensure robust data access operations.

**Key Features:**
- Abstract base class that can be inherited by any entity-specific repository
- Provides standard CRUD operations with async/await pattern
- Includes comprehensive error handling and logging through `ILogger<T>`
- Supports Entity Framework Core's change tracking and database operations
- Designed for dependency injection with `ApplicationDbContext`

### Usage Example

```csharp
// Create a concrete repository implementation
public class ApplicationRepository : BaseRepository<Application>
{
    public ApplicationRepository(ApplicationDbContext context, ILogger<ApplicationRepository> logger)
        : base(context, logger)
    {
    }

    // Add custom methods specific to Application entity
    public async Task<Application?> GetBySlugAsync(string slug)
    {
        return await _dbSet
            .FirstOrDefaultAsync(a => a.Slug == slug);
    }
}

// Usage in a service
public class ApplicationService
{
    private readonly ApplicationRepository _repository;

    public ApplicationService(ApplicationRepository repository)
    {
        _repository = repository;
    }

    public async Task<Application?> GetApplicationAsync(Guid id)
    {
        return await _repository.GetByIdAsync(id);
    }

    public async Task AddApplicationAsync(Application application)
    {
        await _repository.AddAsync(application);
        await _repository.SaveChangesAsync();
    }

    public async Task UpdateApplicationAsync(Application application)
    {
        await _repository.UpdateAsync(application);
        await _repository.SaveChangesAsync();
    }

    public async Task DeleteApplicationAsync(Application application)
    {
        await _repository.DeleteAsync(application);
        await _repository.SaveChangesAsync();
    }

    public async Task<List<Application>> GetAllApplicationsAsync()
    {
        return await _repository.GetAllAsync();
    }
}

// Register in DI container (Program.cs or Startup.cs)
builder.Services.AddScoped<ApplicationRepository>();
```

## MemoryCacheService

The `MemoryCacheService` provides an in-memory caching implementation using `ConcurrentDictionary` for thread-safe operations. It's designed for single-instance deployments and includes automatic expiration cleanup, cache statistics tracking, and async/await support for all operations. The service implements `ICacheService` interface and provides methods for getting, setting, removing, checking existence, and bulk operations.

**Key Features:**
- Thread-safe concurrent dictionary-based implementation
- Automatic cleanup of expired entries via background timer
- Comprehensive cache statistics (hits, misses, sets, deletes, size)
- Async/await pattern for all operations
- Support for custom expiration times on cache entries
- Pattern-based key retrieval with `GetKeysAsync`
- Bulk operations for removing multiple keys
- Memory-efficient implementation with proper disposal

### Usage Example

```csharp
// Register in DI container (Program.cs)
builder.Services.AddSingleton<MemoryCacheService>();

// Usage in a service
public class ConfigurationService
{
    private readonly MemoryCacheService _cache;
    private readonly ConfigurationRepository _repository;

    public ConfigurationService(MemoryCacheService cache, ConfigurationRepository repository)
    {
        _cache = cache;
        _repository = repository;
    }

    public async Task<Configuration> GetConfigurationWithCachingAsync(Guid configurationId, string environment)
    {
        // Create a cache key based on configuration ID and environment
        var cacheKey = $"config:{configurationId}:{environment}";
        
        // Try to get from cache first
        var cachedConfig = await _cache.GetAsync<Configuration>(cacheKey);
        if (cachedConfig != null)
        {
            return cachedConfig;
        }

        // Cache miss - fetch from database
        var configuration = await _repository.GetByIdAsync(configurationId);
        if (configuration != null)
        {
            // Cache for 5 minutes
            await _cache.SetAsync(cacheKey, configuration, TimeSpan.FromMinutes(5));
        }

        return configuration;
    }

    public async Task UpdateConfigurationWithCacheInvalidationAsync(Guid configurationId, string environment, Configuration updatedConfig)
    {
        // Update in database
        await _repository.UpdateAsync(updatedConfig);
        await _repository.SaveChangesAsync();

        // Invalidate cache for this configuration
        var cacheKey = $"config:{configurationId}:{environment}";
        await _cache.RemoveAsync(cacheKey);
    }

    public async Task<List<Configuration>> GetConfigurationsBatchAsync(IEnumerable<Guid> configurationIds, string environment)
    {
        var results = new List<Configuration>();
        var missingIds = new List<Guid>();
        
        // Try to get from cache first
        foreach (var id in configurationIds)
        {
            var cacheKey = $"config:{id}:{environment}";
            var cachedConfig = await _cache.GetAsync<Configuration>(cacheKey);
            if (cachedConfig != null)
            {
                results.Add(cachedConfig);
            }
            else
            {
                missingIds.Add(id);
            }
        }

        // Fetch missing configurations from database
        if (missingIds.Any())
        {
            var missingConfigs = await _repository.GetByIdsAsync(missingIds);
            foreach (var config in missingConfigs)
            {
                var cacheKey = $"config:{config.Id}:{environment}";
                await _cache.SetAsync(cacheKey, config, TimeSpan.FromMinutes(5));
                results.Add(config);
            }
        }

        return results;
    }

    public async Task CheckCacheStatisticsAsync()
    {
        var stats = await _cache.GetStatsAsync();
        Console.WriteLine($"Cache Stats - Hits: {stats.Hits}, Misses: {stats.Misses}, Sets: {stats.Sets}, Deletes: {stats.Deletes}, Size: {stats.Size}");
    }

    public async Task ClearConfigurationCacheAsync(Guid configurationId)
    {
        // Remove all cache entries related to this configuration
        var pattern = $"config:{configurationId}:*";
        var keys = await _cache.GetKeysAsync(pattern);
        await _cache.RemoveAsync(keys);
    }
}

// Example with GetOrCreateAsync for computed values
public async Task<TimeSpan> GetServiceTimeoutAsync(string serviceName)
{
    var cacheKey = $"service-timeout:{serviceName}";
    
    return await _cache.GetOrCreateAsync(
        cacheKey,
        async () => 
        {
            // Simulate expensive computation or database lookup
            var timeoutConfig = await _repository.GetByNameAsync("Timeouts", serviceName);
            return timeoutConfig != null && TimeSpan.TryParse(timeoutConfig.Value, out var timeout)
                ? timeout
                : TimeSpan.FromSeconds(30);
        },
        TimeSpan.FromHours(1) // Cache for 1 hour
    );
}
```

## ICacheService

The `ICacheService` interface defines the contract for distributed caching operations in the Dotnet Config Server. It abstracts over different cache implementations (in-memory, Redis, etc.) and provides essential caching operations including get, set, remove, existence checks, and bulk operations. The interface also exposes comprehensive cache statistics through `GetStatsAsync()` method, which tracks hits, misses, sets, deletes, and current cache size for monitoring and debugging purposes.

**Key Features:**
- Thread-safe asynchronous operations with async/await pattern
- Support for custom expiration times on cache entries
- Bulk operations for removing multiple keys
- Pattern-based key retrieval with `GetKeysAsync`
- Cache statistics tracking for monitoring and debugging
- Generic methods for type-safe caching operations

### Usage Example

```csharp
// Register in DI container (Program.cs)
builder.Services.AddSingleton<ICacheService, MemoryCacheService>();

// Usage in a service
public class ConfigurationService
{
    private readonly ICacheService _cache;
    private readonly ConfigurationRepository _repository;

    public ConfigurationService(ICacheService cache, ConfigurationRepository repository)
    {
        _cache = cache;
        _repository = repository;
    }

    public async Task<Configuration> GetConfigurationWithCachingAsync(Guid configurationId, string environment)
    {
        // Create a cache key based on configuration ID and environment
        var cacheKey = $"config:{configurationId}:{environment}";

        // Try to get from cache first
        var cachedConfig = await _cache.GetAsync<Configuration>(cacheKey);
        if (cachedConfig != null)
        {
            return cachedConfig;
        }

        // Cache miss - fetch from database
        var configuration = await _repository.GetByIdAsync(configurationId);
        if (configuration != null)
        {
            // Cache for 5 minutes
            await _cache.SetAsync(cacheKey, configuration, TimeSpan.FromMinutes(5));
        }

        return configuration;
    }

    public async Task UpdateConfigurationWithCacheInvalidationAsync(Guid configurationId, string environment, Configuration updatedConfig)
    {
        // Update in database
        await _repository.UpdateAsync(updatedConfig);
        await _repository.SaveChangesAsync();

        // Invalidate cache for this configuration
        var cacheKey = $"config:{configurationId}:{environment}";
        await _cache.RemoveAsync(cacheKey);
    }

    public async Task CheckCacheStatisticsAsync()
    {
        var stats = await _cache.GetStatsAsync();
        Console.WriteLine($"Cache Stats - Hits: {stats.Hits}, Misses: {stats.Misses}, Sets: {stats.Sets}, Deletes: {stats.Deletes}, Size: {stats.Size}");
    }

    public async Task ClearAllCacheAsync()
    {
        // Clear all entries from cache
        await _cache.ClearAsync();
    }

    public async Task RemoveMultipleKeysAsync(IEnumerable<string> keys)
    {
        // Remove multiple cache entries at once
        await _cache.RemoveAsync(keys);
    }

    public async Task<bool> CheckKeyExistsAsync(string key)
    {
        // Check if a key exists in cache
        return await _cache.ExistsAsync(key);
    }
}
```

## StringExtensions

The `StringExtensions` static class provides a comprehensive set of utility methods for string manipulation, validation, and transformation. It includes methods for checking null/empty strings, truncating text, sanitizing filenames, converting between different string cases, validating email addresses, and working with URLs. These extensions are particularly useful for processing configuration keys, environment names, application slugs, and other string-based data in the configuration server.

### Usage Example

```csharp
using DotnetConfigServer.Utilities;
using System;

// Example configuration data processing
var configName = "Database:ConnectionString";
var environment = "Development";
var fileName = "My Application Configuration";

// Check if strings are null or whitespace
if (configName.IsNullOrWhiteSpace() || environment.IsNullOrWhiteSpace())
{
    Console.WriteLine("Configuration name or environment is empty!");
}

// Truncate long configuration names for display
var displayName = configName.Truncate(20); // "Database:Connecti..."

// Create safe filenames from configuration names
var safeFileName = fileName.ToSafeFileName(); // Removes invalid characters

// Convert between different string cases for API endpoints and URLs
var kebabCase = "DatabaseConnectionString".ToKebabCase(); // "database-connection-string"
var pascalCase = "database-connection-string".ToPascalCase(); // "DatabaseConnectionString"
var snakeCase = "DatabaseConnectionString".ToSnakeCase(); // "database_connection_string"

// Validate email addresses
var adminEmail = "admin@example.com";
if (adminEmail.IsValidEmail())
{
    Console.WriteLine("Email is valid!");
}

// Remove whitespace from configuration keys
var compactKey = "Database : Connection : String".RemoveWhitespace(); // "Database:Connection:String"

// Repeat strings for patterns or separators
var separator = "=".Repeat(30); // "=============================="

// URL encoding for API endpoints
var encodedKey = configName.UrlEncode(); // "Database%3AConnectionString"
var decodedKey = encodedKey.UrlDecode(); // "Database:ConnectionString"

// Find common prefix between configuration keys
var prefix1 = "Database:ConnectionString";
var prefix2 = "Database:Timeout";
var common = prefix1.CommonPrefix(prefix2); // "Database:"

// Check if a string matches a pattern
if (environment.MatchesPattern("^[A-Za-z]+"))
{
    Console.WriteLine("Environment name is valid!");
}
```

### Usage Example

```csharp
using DotnetConfigServer.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;

// Create sample configuration data
var configKeys = new List<ConfigurationKey>
{
    new ConfigurationKey { KeyName = "Database:ConnectionString", Value = "Server=localhost;Database=ConfigDb" },
    new ConfigurationKey { KeyName = "Database:Timeout", Value = "30" },
    new ConfigurationKey { KeyName = "Cache:Enabled", Value = "true" },
    new ConfigurationKey { KeyName = "Cache:Size", Value = "100" },
    new ConfigurationKey { KeyName = "Logging:Level", Value = "Information" }
};

// Batch configuration keys into groups of 2
var batchedKeys = configKeys.Batch(2);
foreach (var batch in batchedKeys)
{
    Console.WriteLine($"Batch with {batch.Count()} keys:");
    foreach (var key in batch)
    {
        Console.WriteLine($"  - {key.KeyName} = {key.Value}");
    }
    Console.WriteLine();
}

// Check if collection is null or empty
if (configKeys.IsNullOrEmpty())
{
    Console.WriteLine("No configuration keys found.");
}
else
{
    Console.WriteLine($"Found {configKeys.Count} configuration keys.");
}

// Check if collection has only one item
if (configKeys.IsSingle())
{
    Console.WriteLine("Only one configuration key exists.");
}
else
{
    Console.WriteLine("Multiple configuration keys exist.");
}

// Skip the last configuration key
var allButLast = configKeys.SkipLast(1);
Console.WriteLine($"All keys except last: {allButLast.Count()}");

// Get distinct configuration key prefixes using DistinctBy
var prefixes = configKeys
    .Select(k => k.KeyName.Split(':')[0])
    .DistinctBy(prefix => prefix)
    .ToList();

Console.WriteLine("Unique prefixes:");
prefixes.ForEach(p => Console.WriteLine($"  - {p}"));

// Shuffle configuration keys for random processing order
var shuffledKeys = configKeys.Shuffle().ToList();
Console.WriteLine("Processing configuration keys in random order:");
shuffledKeys.ForEach(k => Console.WriteLine($"  - {k.KeyName}"));

// Zip configuration keys with their values as tuples
var zipped = configKeys.ZipWith(k => k.KeyName, k => k.Value);
Console.WriteLine("Configuration key-value pairs:");
zipped.ForEach(t => Console.WriteLine($"  - {t.Item1} = {t.Item2}"));

// Convert to dictionary for quick lookup
var keyDictionary = configKeys.ToDictionary(k => k.KeyName, k => k.Value);
Console.WriteLine($"Dictionary contains {keyDictionary.Count} entries.");

// Process each configuration key using ForEach extension
Console.WriteLine("Processing all configuration keys:");
configKeys.ForEach(key =>
{
    Console.WriteLine($"  Processing: {key.KeyName}");
    // Additional processing logic here
});

// Check if there are multiple database-related keys
var databaseKeys = configKeys.Where(k => k.KeyName.StartsWith("Database:"));
if (databaseKeys.HasMultiple())
{
    Console.WriteLine("Multiple database configuration keys found.");
}
```

## ValidationExtensions

The `ValidationExtensions` static class provides a comprehensive set of validation extension methods for common validation scenarios. It includes fluent API methods for validating strings, collections, GUIDs, and custom conditions with meaningful error messages. These extensions are particularly useful for validating configuration data, user inputs, and API parameters in the configuration server.

### Usage Example

```csharp
using DotnetConfigServer.Utilities;
using DotnetConfigServer.Exceptions;
using System;
using System.Collections.Generic;

// Validate configuration settings before creating a new application
var appName = "OrderProcessingService";
var description = "";
var maxConnections = 150;
var minConnections = 50;
var email = "admin@example.com";
var url = "https://api.example.com/webhook";
var configId = Guid.NewGuid();
var apiKeys = new List<string>();

// Validate application name is not empty
var nameValidation = appName.ValidateNotEmpty("Application Name");
nameValidation.ThrowIfInvalid();

// Validate description is not empty
var descValidation = description.ValidateNotEmpty("Description");
if (!descValidation.IsValid)
{
    Console.WriteLine($"Validation error: {descValidation.ErrorMessage}");
}

// Validate minimum and maximum length
var lengthValidation = appName.ValidateMinLength(5, "Application Name").Combine(
    new[] { appName.ValidateMaxLength(50, "Application Name") }
);
lengthValidation.ThrowIfInvalid();

// Validate range for connection pool size
var poolSizeValidation = maxConnections.ValidateRange(minConnections, 200, "Connection Pool Size");
poolSizeValidation.ThrowIfInvalid();

// Validate email format
var emailValidation = email.ValidateEmail();
emailValidation.ThrowIfInvalid();

// Validate URL format
var urlValidation = url.ValidateUrl();
urlValidation.ThrowIfInvalid();

// Validate GUID is not empty
var guidValidation = configId.ValidateNotEmpty("Configuration ID");
guidValidation.ThrowIfInvalid();

// Validate collection is not empty
var keysValidation = apiKeys.ValidateNotEmpty("API Keys");
if (!keysValidation.IsValid)
{
    Console.WriteLine($"Error: {keysValidation.ErrorMessage}");
}

// Validate custom condition
var conditionValidation = ValidationExtensions.ValidateCondition(
    maxConnections > minConnections,
    "Maximum connections must be greater than minimum connections",
    "Connection Settings"
);
conditionValidation.ThrowIfInvalid();

// Combine multiple validations
var allValidations = new[]
{
    appName.ValidateNotEmpty("Application Name"),
    appName.ValidateMinLength(3, "Application Name"),
    appName.ValidateMaxLength(50, "Application Name"),
    email.ValidateEmail(),
    url.ValidateUrl(),
    configId.ValidateNotEmpty("Configuration ID"),
    apiKeys.ValidateNotEmpty("API Keys")
};

var combinedValidation = allValidations.Combine();
if (!combinedValidation.IsValid)
{
    Console.WriteLine("Validation failed:");
    Console.WriteLine(combinedValidation.ErrorMessage);
}
```

## DateTimeExtensions

The `DateTimeExtensions` static class provides a comprehensive set of extension methods for `DateTime` manipulation and formatting. It includes utilities for converting dates to human-readable relative time strings, ISO 8601 formatting, and calculating start/end boundaries for days, weeks, months, and years. These extensions are particularly useful for logging, audit trails, scheduling, and date-based filtering in the configuration server.

### Usage Example

```csharp
using DotnetConfigServer.Utilities;
using System;

// Create sample dates for testing
var now = DateTime.UtcNow;
var yesterday = now.AddDays(-1);
var lastWeek = now.AddDays(-7);
var lastMonth = now.AddMonths(-1);
var birthDate = new DateTime(1990, 5, 15);

// Convert to human-readable relative time
Console.WriteLine($"Now: {now.ToRelativeTime()}");      // "just now"
Console.WriteLine($"Yesterday: {yesterday.ToRelativeTime()}"); // "1 day ago"
Console.WriteLine($"Last week: {lastWeek.ToRelativeTime()}");   // "1 week ago"
Console.WriteLine($"Last month: {lastMonth.ToRelativeTime()}"); // "1 month ago"

// Convert to ISO 8601 format
var isoDate = now.ToIso8601();
Console.WriteLine($"ISO 8601: {isoDate}");

// Get start/end of day
var startOfDay = now.StartOfDay();
var endOfDay = now.EndOfDay();
Console.WriteLine($"Start of day: {startOfDay:yyyy-MM-dd HH:mm:ss}");
Console.WriteLine($"End of day: {endOfDay:yyyy-MM-dd HH:mm:ss}");

// Get start/end of week (default Monday)
var startOfWeek = now.StartOfWeek();
var endOfWeek = now.EndOfWeek();
Console.WriteLine($"Start of week: {startOfWeek:yyyy-MM-dd}");
Console.WriteLine($"End of week: {endOfWeek:yyyy-MM-dd}");

// Get start/end of week starting on Sunday
var startOfWeekSunday = now.StartOfWeek(DayOfWeek.Sunday);
var endOfWeekSunday = now.EndOfWeek(DayOfWeek.Sunday);
Console.WriteLine($"Start of week (Sunday): {startOfWeekSunday:yyyy-MM-dd}");
Console.WriteLine($"End of week (Sunday): {endOfWeekSunday:yyyy-MM-dd}");

// Get start/end of month
var startOfMonth = now.StartOfMonth();
var endOfMonth = now.EndOfMonth();
Console.WriteLine($"Start of month: {startOfMonth:yyyy-MM}");
Console.WriteLine($"End of month: {endOfMonth:yyyy-MM-dd}");

// Get start/end of year
var startOfYear = now.StartOfYear();
var endOfYear = now.EndOfYear();
Console.WriteLine($"Start of year: {startOfYear:yyyy}");
Console.WriteLine($"End of year: {endOfYear:yyyy-MM-dd}");

// Check if date is between two dates
var testDate = new DateTime(2024, 6, 15);
var rangeStart = new DateTime(2024, 1, 1);
var rangeEnd = new DateTime(2024, 12, 31);
Console.WriteLine($"Is {testDate:yyyy-MM-dd} between {rangeStart:yyyy-MM-dd} and {rangeEnd:yyyy-MM-dd}? {testDate.IsBetween(rangeStart, rangeEnd)}");

// Get number of business days between two dates
var businessDays = new DateTime(2024, 6, 1).GetBusinessDaysBetween(new DateTime(2024, 6, 15));
Console.WriteLine($"Business days between June 1-15, 2024: {businessDays}");

// Check if year is leap year
Console.WriteLine($"Is 2024 a leap year? {new DateTime(2024, 1, 1).IsLeapYear()}"); // True
Console.WriteLine($"Is 2023 a leap year? {new DateTime(2023, 1, 1).IsLeapYear()}"); // False

// Calculate age from birth date
var age = birthDate.GetAge();
Console.WriteLine($"Age from birth date {birthDate:yyyy-MM-dd}: {age} years");
```

## CliArgumentParser

The `CliArgumentParser` class provides utilities for parsing and validating command-line arguments in the Dotnet Config Server. It supports retrieving argument values by key, checking for flag presence, parsing integers and booleans, and validating required arguments. The parser automatically normalizes argument keys (case-insensitive, strips leading dashes) and provides a static method to generate help text for available options.

### Usage Example

```csharp
using DotnetConfigServer.Utilities;
using Microsoft.Extensions.Logging;
using System;

// Example command-line arguments
var args = new[] { "--port", "8080", "--environment", "Production", "--log-level", "Warning", "--enable-swagger" };

// Create logger (typically injected via DI in real applications)
var loggerFactory = LoggerFactory.Create(builder => builder.AddConsole());
var logger = loggerFactory.CreateLogger<CliArgumentParser>();

// Parse arguments
var parser = new CliArgumentParser(args, logger);

// Get argument values
var port = parser.GetIntValue("port"); // 8080
var environment = parser.GetValue("environment"); // "Production"
var database = parser.GetValue("database"); // null
var logLevel = parser.GetValue("log-level"); // "Warning"
var enableSwagger = parser.GetBoolValue("enable-swagger"); // true
var initDb = parser.HasFlag("init-db"); // false

// Get values with defaults
var timeout = parser.GetIntValue("timeout") ?? 30; // 30 (default)
var enableFeature = parser.GetBoolValue("enable-feature", true); // true (default)

// Check if required arguments are present
var isValid = parser.ValidateRequired("port", "environment"); // true if both are present

// Get help text
var helpText = CliArgumentParser.GetHelpText();
Console.WriteLine(helpText);

// Create configuration object from parsed arguments
var config = CliConfig.FromParser(parser);
Console.WriteLine($"Server will run on port: {config.Port}");
Console.WriteLine($"Environment: {config.Environment}");
Console.WriteLine($"Enable Swagger: {config.EnableSwagger}");
```

## JsonExtensions

The `JsonExtensions` static class provides extension methods for JSON serialization, deserialization, and manipulation. It includes utilities for converting objects to/from JSON strings, validating JSON, merging JSON objects, extracting values by path, and cleaning JSON data by removing null values. These extensions are particularly useful for configuration management, API communication, and data transformation in the configuration server.

### Usage Example

```csharp
using DotnetConfigServer.Utilities;
using System;
using System.Text.Json.Nodes;

// Create a sample configuration object
var config = new
{
    Database = new
    {
        ConnectionString = "Server=localhost;Database=ConfigServer",
        Timeout = 30,
        PoolSize = 100
    },
    Cache = new
    {
        Enabled = true,
        Size = 500
    },
    Logging = new
    {
        Level = "Information",
        FilePath = "/var/log/config-server.log"
    }
};

// Serialize an object to JSON string
var jsonString = config.ToJson();
Console.WriteLine("Serialized JSON:");
Console.WriteLine(jsonString);

// Serialize with pretty printing
var prettyJson = config.ToJson(pretty: true);
Console.WriteLine("\nPretty JSON:");
Console.WriteLine(prettyJson);

// Deserialize JSON back to object
var deserializedConfig = jsonString.FromJson<object>();
Console.WriteLine($"\nDeserialized successfully: {deserializedConfig != null}");

// Safe deserialization that returns null on failure
var safeConfig = invalidJson.TryFromJson<object>();
Console.WriteLine($"Safe deserialization result: {safeConfig == null}");

// Create a JsonObject for manipulation
var jsonObject = new JsonObject
{
    ["name"] = "OrderProcessingService",
    ["environment"] = "Development",
    ["enabled"] = true,
    ["timeout"] = 30
};

// Convert dictionary to JsonObject
var settingsDict = new Dictionary<string, object?>
{
    ["Database:ConnectionString"] = "Server=localhost;Database=Orders",
    ["Database:Timeout"] = 30,
    ["Cache:Enabled"] = true
};
var dictAsJson = settingsDict.ToJsonObject();
Console.WriteLine($"\nDictionary as JsonObject: {dictAsJson}");

// Get value by path (dot notation)
var connectionString = dictAsJson.GetValueByPath("Database:ConnectionString");
Console.WriteLine($"Connection string: {connectionString?.GetValue<string>()}");

// Merge two JSON objects
var baseConfig = new JsonObject
{
    ["name"] = "ConfigServer",
    ["version"] = "1.0"
};

var overrideConfig = new JsonObject
{
    ["version"] = "2.0",
    ["environment"] = "Production"
};

baseConfig.Merge(overrideConfig);
Console.WriteLine($"\nMerged config: {baseConfig}");

// Check if JSON is valid
var isValid = jsonString.IsValidJson();
Console.WriteLine($"\nIs JSON valid: {isValid}");

// Pretty print and minify JSON
var minified = jsonString.Minify();
Console.WriteLine($"\nMinified length: {minified.Length}");

var pretty = jsonString.PrettyPrint();
Console.WriteLine($"Pretty print length: {pretty.Length}");

// Convert JSON to dictionary
var jsonDict = jsonString.ToJsonDictionary();
Console.WriteLine($"\nJSON as dictionary: {jsonDict?.Count} entries");

// Extract values by paths
var extracted = dictAsJson.Extract("Database:ConnectionString", "Cache:Enabled");
Console.WriteLine($"\nExtracted values: {extracted.Count} paths");

// Remove null values from JSON object
var jsonWithNulls = new JsonObject
{
    ["name"] = "TestService",
    ["timeout"] = null,
    ["config"] = new JsonObject
    {
        ["enabled"] = true,
        ["disabled"] = null
    }
};

jsonWithNulls.RemoveNulls();
Console.WriteLine($"\nJSON after removing nulls: {jsonWithNulls}");
```

## CacheKeyGenerator

The `CacheKeyGenerator` static class provides a centralized way to generate consistent and predictable cache keys for various entities and scenarios within the Dotnet Config Server. It ensures cache keys follow a standardized naming convention using colon-separated segments, making cache management more maintainable and reducing the risk of key collisions. The generator provides methods for creating keys for configurations, applications, versions, webhook subscriptions, and search operations, along with helper methods to generate invalidation patterns for cache cleanup.

**Key Features:**
- Static utility class with consistent naming conventions
- Generates keys for all major entity types (configurations, applications, versions, keys, webhooks)
- Provides invalidation patterns for cache cleanup when entities change
- Supports search operations with query-based keys
- Thread-safe and deterministic key generation

### Usage Example

```csharp
using DotnetConfigServer.Caching;

// Generate cache keys for configuration operations
var configId = Guid.NewGuid();
var applicationId = Guid.NewGuid();
var keyId = Guid.NewGuid();
var versionId = Guid.NewGuid();

// Single entity keys
var configKey = CacheKeyGenerator.GetConfigurationKey(configId);
var appKey = CacheKeyGenerator.GetApplicationKey(applicationId);
var keyKey = CacheKeyGenerator.GetConfigurationKeyKey(keyId);
var versionKey = CacheKeyGenerator.GetConfigurationVersionKey(versionId);

// Collection/list keys
var appConfigsKey = CacheKeyGenerator.GetApplicationConfigurationsKey(applicationId);
var configKeysKey = CacheKeyGenerator.GetConfigurationKeysKey(configId);
var configVersionsKey = CacheKeyGenerator.GetConfigurationVersionsKey(configId);

// Relationship-based keys
var diffKey = CacheKeyGenerator.GetConfigurationDiffKey(versionId, Guid.NewGuid());
var webhookSubsKey = CacheKeyGenerator.GetWebhookSubscriptionsKey(applicationId);
var allAppsKey = CacheKeyGenerator.GetAllApplicationsKey();

// Search key with optional application filter
var searchKey = CacheKeyGenerator.GetSearchKey("timeout settings", applicationId);

// Get invalidation patterns when entities change
var configPatterns = CacheKeyGenerator.GetInvalidationPatternsForConfiguration(configId, applicationId);
foreach (var pattern in configPatterns)
{
    Console.WriteLine($"Invalidate: {pattern}");
}

var appPatterns = CacheKeyGenerator.GetInvalidationPatternsForApplication(applicationId);
foreach (var pattern in appPatterns)
{
    Console.WriteLine($"Invalidate: {pattern}");
}
```

## DictionaryExtensions

The `DictionaryExtensions` static class provides extension methods for safe dictionary operations including safe value retrieval, conditional addition, merging, filtering, and nested value manipulation. These utilities help prevent common dictionary-related exceptions and simplify working with configuration data structures in the configuration server.

### Usage Example

```csharp
using DotnetConfigServer.Utilities;
using System;
using System.Collections.Generic;

// Create sample configuration data as nested dictionaries
var appConfig = new Dictionary<string, object?>
{
    ["Name"] = "OrderProcessingService",
    ["Environment"] = "Development",
    ["Settings"] = new Dictionary<string, object?>
    {
        ["Database"] = new Dictionary<string, object?>
        {
            ["ConnectionString"] = "Server=localhost;Database=Orders",
            ["Timeout"] = 30,
            ["PoolSize"] = 100
        },
        ["Cache"] = new Dictionary<string, object?>
        {
            ["Enabled"] = true,
            ["Size"] = 500
        },
        ["Logging"] = new Dictionary<string, object?>
        {
            ["Level"] = "Information",
            ["FilePath"] = "/var/log/order-service.log"
        }
    }
};

// Safe value retrieval with default
var timeout = appConfig.GetValueOrDefault("Settings:Database:Timeout", 15);
Console.WriteLine($"Timeout: {timeout}"); // 30

var missingValue = appConfig.GetValueOrDefault("Settings:NonExistent", "default");
Console.WriteLine($"Missing value: {missingValue}"); // "default"

// Conditional addition
var added = appConfig.AddIfNotExists("Settings:NewFeature", true);
Console.WriteLine($"Added new feature: {added}"); // True

// Try to add again - should return false
var alreadyExists = appConfig.AddIfNotExists("Settings:NewFeature", false);
Console.WriteLine($"Already exists: {alreadyExists}"); // False

// Add or update
appConfig.AddOrUpdate("Settings:Database:Timeout", 60);
Console.WriteLine($"Updated timeout: {appConfig["Settings:Database:Timeout"]}"); // 60

// Merge dictionaries
var additionalSettings = new Dictionary<string, object?>
{
    ["Settings:Database:MaxConnections"] = 50,
    ["Settings:RateLimiting:RequestsPerSecond"] = 100
};

appConfig.Merge(additionalSettings);
Console.WriteLine($"Has MaxConnections: {appConfig.ContainsKey("Settings:Database:MaxConnections")}"); // True

// Filter dictionary
var databaseSettings = appConfig.Where(kvp => 
    kvp.Key.StartsWith("Settings:Database:") && 
    kvp.Value is int intValue && intValue > 0
);
Console.WriteLine($"Database settings count: {databaseSettings.Count}"); // 3

// Transform values
var stringValues = appConfig.Select(kvp => kvp.Value?.ToString() ?? "null");
Console.WriteLine($"String values count: {stringValues.Count}"); // Count of all values

// Flatten nested dictionary
var flattened = appConfig.Flatten();
Console.WriteLine($"Flattened keys: {flattened.Count}");
foreach (var kvp in flattened)
{
    Console.WriteLine($"  {kvp.Key} = {kvp.Value}");
}

// Get nested value
var connectionString = appConfig.GetNestedValue("Settings:Database:ConnectionString");
Console.WriteLine($"Connection string: {connectionString}"); // "Server=localhost;Database=Orders"

// Set nested value
appConfig.SetNestedValue("Settings:Database:ReadOnly", true);
var readOnly = appConfig.GetNestedValue("Settings:Database:ReadOnly");
Console.WriteLine($"ReadOnly: {readOnly}"); // True

// Remove items matching predicate
var countBefore = appConfig.Count;
appConfig.RemoveWhere(kvp => kvp.Key.Contains("Cache"));
var countAfter = appConfig.Count;
Console.WriteLine($"Removed {countBefore - countAfter} items containing 'Cache'");

// Invert dictionary (swap keys and values)
var inverted = appConfig.Invert();
Console.WriteLine($"Inverted dictionary has {inverted.Count} entries");
```

## ConfigurationRepository

The `ConfigurationRepository` class provides specialized data access operations for `Configuration` entities, enabling efficient querying and management of configurations within the Dotnet Config Server. It extends the base repository functionality with methods for retrieving configurations by application ID, configuration name, and advanced search capabilities that support filtering by application and text queries across configuration names and descriptions. The repository also includes methods for counting configurations by application and retrieving deleted configurations before a specific cutoff date.

**Key Features:**
- Retrieve all active configurations for a specific application
- Find specific configurations by name within an application
- Search configurations with flexible filtering options
- Count configurations by application ID
- Retrieve deleted configurations before a specific date

### Usage Example

```csharp
// Example: Managing configurations for microservices
using DotnetConfigServer.Models;
using DotnetConfigServer.Repositories;
using Microsoft.Extensions.Logging;

// Create repository instance (typically injected via DI)
var repository = new ConfigurationRepository(dbContext, logger);

// Get all active configurations for a specific application
var appConfigurations = await repository.GetByApplicationIdAsync(applicationId);

// Find a specific configuration by name within an application
var devConfig = await repository.GetByNameAsync("Development", applicationId);

// Search configurations with various filters
var searchResults = await repository.SearchAsync(
    query: "production",
    applicationId: applicationId
);

// Get count of configurations for an application
var configCount = await repository.GetCountByApplicationAsync(applicationId);

// Get deleted configurations before a specific date
var deletedConfigs = await repository.GetDeletedBeforeAsync(DateTime.UtcNow.AddDays(-30));

// Example: Using in a configuration management service
public class ConfigurationService
{
    private readonly ConfigurationRepository _repository;
    private readonly ApplicationRepository _appRepository;

    public ConfigurationService(
        ConfigurationRepository repository,
        ApplicationRepository appRepository)
    {
        _repository = repository;
        _appRepository = appRepository;
    }

    public async Task<Configuration> CreateConfigurationAsync(
        Guid applicationId,
        string name,
        string environment,
        string description,
        string createdBy)
    {
        var application = await _appRepository.GetByIdAsync(applicationId);
        
        if (application == null)
        {
            throw new ArgumentException("Application not found.");
        }

        var configuration = new Configuration
        {
            ApplicationId = applicationId,
            Name = name,
            Environment = environment,
            Description = description,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = createdBy,
            IsActive = true
        };

        await _repository.AddAsync(configuration);
        await _repository.SaveChangesAsync();
        
        return configuration;
    }

    public async Task<List<Configuration>> GetConfigurationsByApplicationAsync(Guid applicationId)
    {
        return await _repository.GetByApplicationIdAsync(applicationId);
    }

    public async Task<Configuration?> FindConfigurationByNameAsync(
        Guid applicationId,
        string configurationName)
    {
        return await _repository.GetByNameAsync(configurationName, applicationId);
    }

    public async Task<List<Configuration>> SearchConfigurationsAsync(
        string searchTerm,
        Guid? applicationId = null)
    {
        return await _repository.SearchAsync(searchTerm, applicationId);
    }

    public async Task<int> GetConfigurationCountAsync(Guid applicationId)
    {
        return await _repository.GetCountByApplicationAsync(applicationId);
    }
}

// Register in DI container (Program.cs)
builder.Services.AddScoped<ConfigurationRepository>();
```

## ConfigurationKeyRepository

The `ConfigurationKeyRepository` class provides specialized data access operations for `ConfigurationKey` entities, enabling efficient querying and management of configuration key-value pairs within the Dotnet Config Server. It extends the base repository functionality with methods for retrieving configuration keys by configuration ID, version, or key name, as well as advanced search capabilities that support filtering by configuration, key prefix, and text queries across key names, values, and descriptions.

**Key Features:**
- Retrieve all active configuration keys for a specific configuration
- Find specific configuration keys by name within a configuration
- Search configuration keys with flexible filtering options
- Retrieve all active keys for a specific configuration version
- Filter by configuration ID, key prefix, or text search across multiple fields

### Usage Example

```csharp
// Example: Managing configuration keys for a microservice
using DotnetConfigServer.Models;
using DotnetConfigServer.Repositories;
using Microsoft.Extensions.Logging;

// Create repository instance (typically injected via DI)
var repository = new ConfigurationKeyRepository(dbContext, logger);

// Get all active configuration keys for a specific configuration
var keys = await repository.GetByConfigurationAsync(configurationId);

// Find a specific configuration key by name
var connectionStringKey = await repository.GetByKeyNameAsync(configurationId, "ConnectionStrings:Default");

// Search configuration keys with various filters
var searchResults = await repository.SearchAsync(
    query: "timeout",
    prefix: "ConnectionStrings:",
    configurationId: configurationId
);

// Get all active keys for a specific version
var versionKeys = await repository.GetByVersionAsync(versionId);

// Example: Using in a configuration management service
public class ConfigurationKeyService
{
    private readonly ConfigurationKeyRepository _repository;
    private readonly ConfigurationVersionRepository _versionRepository;

    public ConfigurationKeyService(
        ConfigurationKeyRepository repository,
        ConfigurationVersionRepository versionRepository)
    {
        _repository = repository;
        _versionRepository = versionRepository;
    }

    public async Task UpdateConfigurationKeyAsync(
        Guid configurationId,
        string keyName,
        string newValue,
        string updatedBy)
    {
        // Find the existing key
        var existingKey = await _repository.GetByKeyNameAsync(configurationId, keyName);
        
        if (existingKey == null)
        {
            throw new KeyNotFoundException($"Configuration key '{keyName}' not found.");
        }
        
        // Create new version
        var newVersion = new ConfigurationVersion
        {
            ConfigurationId = configurationId,
            VersionNumber = Guid.NewGuid().ToString(),
            Status = ConfigurationVersionStatus.Active,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = updatedBy,
            Changes = $"Updated key: {keyName}"
        };
        
        // Update key value
        existingKey.Value = newValue;
        existingKey.UpdatedAt = DateTime.UtcNow;
        existingKey.UpdatedBy = updatedBy;
        
        // Save changes
        await _versionRepository.AddAsync(newVersion);
        await _repository.UpdateAsync(existingKey);
        await _repository.SaveChangesAsync();
    }

    public async Task<List<ConfigurationKey>> SearchConfigurationKeysAsync(
        string searchTerm,
        Guid? configurationId = null)
    {
        return await _repository.SearchAsync(
            query: searchTerm,
            prefix: null,
            configurationId: configurationId
        );
    }
}

// Register in DI container (Program.cs)
builder.Services.AddScoped<ConfigurationKeyRepository>();
```

[HttpGet("{id}")]
public async Task<IActionResult> GetConfiguration(int id)
{
    var config = await _context.Configurations
        .Include(c => c.Keys)
        .FirstOrDefaultAsync(c => c.Id == id);

    if (config == null) return NotFound();

    return Ok(config);
}
## BatchOperationsController

The `BatchOperationsController` enables efficient bulk operations on configuration keys through asynchronous batch processing. It allows clients to update or delete multiple configuration keys in a single request, returning an operation ID that can be used to check status or cancel the operation. This is particularly useful for configuration migrations, bulk updates during deployments, or cleanup operations where multiple keys need to be modified simultaneously.

**Key Features:**
- Batch update multiple configuration keys with a single API call
- Batch delete multiple configuration keys with a single API call  
- Asynchronous operation processing with status tracking
- Operation cancellation support for long-running batch jobs
- RESTful API design with proper HTTP status codes
- Comprehensive error handling and logging
- Rate limiting to prevent abuse (1000 keys maximum per request)

### Usage Example

```csharp
using DotnetConfigServer.Controllers;
using DotnetConfigServer.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// Example: Using BatchOperationsController in a service
public class BatchConfigurationService
{
    private readonly BatchOperationsController _controller;
    private readonly ILogger<BatchConfigurationService> _logger;

    public BatchConfigurationService(
        BatchOperationsController controller,
        ILogger<BatchConfigurationService> logger)
    {
        _controller = controller;
        _logger = logger;
    }

    public async Task<BatchOperationResult> BatchUpdateConfigurationKeysAsync(
        Guid configurationId,
        List<ConfigurationKeyUpdate> keyUpdates)
    {
        // Create batch update request
        var updates = keyUpdates.Select(update => new KeyUpdateRequest
        {
            ConfigurationId = configurationId,
            KeyName = update.KeyName,
            NewValue = update.NewValue,
            Description = update.Description ?? $"Bulk update at {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}"
        }).ToList();

        // Initiate batch operation
        var result = await _controller.UpdateKeys(updates);

        if (result is AcceptedAtActionResult acceptedResult && acceptedResult.Value is BatchOperationResult operationResult)
        {
            _logger.LogInformation("Batch update operation {OperationId} initiated with {Count} updates",
                operationResult.OperationId, updates.Count);
            return operationResult;
        }

        throw new Exception("Failed to initiate batch update operation");
    }

    public async Task<BatchOperationStatus> CheckBatchOperationStatusAsync(Guid operationId)
    {
        var result = await _controller.GetOperationStatus(operationId);

        if (result is OkObjectResult okResult && okResult.Value is BatchOperationStatus status)
        {
            _logger.LogDebug("Operation {OperationId} status: {Status}", operationId, status.Status);
            return status;
        }

        throw new Exception("Failed to retrieve batch operation status");
    }

    public async Task CancelBatchOperationAsync(Guid operationId)
    {
        var result = await _controller.CancelOperation(operationId);

        if (result is NoContentResult)
        {
            _logger.LogInformation("Successfully cancelled batch operation {OperationId}", operationId);
        }
        else
        {
            throw new Exception("Failed to cancel batch operation");
        }
    }

    public async Task<BatchOperationResult> BatchDeleteConfigurationKeysAsync(
        Guid configurationId,
        List<Guid> keyIdsToDelete)
    {
        var result = await _controller.DeleteKeys(keyIdsToDelete);

        if (result is AcceptedAtActionResult acceptedResult && acceptedResult.Value is BatchOperationResult operationResult)
        {
            _logger.LogInformation("Batch delete operation {OperationId} initiated for {Count} keys",
                operationResult.OperationId, keyIdsToDelete.Count);
            return operationResult;
        }

        throw new Exception("Failed to initiate batch delete operation");
    }
}

// Example: Calling endpoints via HTTP client
public class BatchOperationsClient
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl = "https://localhost:5001/api/v1/batch";

    public BatchOperationsClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<BatchOperationResult> UpdateKeysAsync(
        List<KeyUpdateRequest> updates)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/keys/update", updates);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<BatchOperationResult>();
    }

    public async Task<BatchOperationResult> DeleteKeysAsync(List<Guid> keyIds)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/keys/delete", keyIds);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<BatchOperationResult>();
    }

    public async Task<BatchOperationStatus> GetOperationStatusAsync(Guid operationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/operations/{operationId}/status");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<BatchOperationStatus>();
    }

    public async Task CancelOperationAsync(Guid operationId)
    {
        var response = await _httpClient.PostAsync($"{_baseUrl}/operations/{operationId}/cancel", null);
        response.EnsureSuccessStatusCode();
    }
}

// Supporting model classes
public class ConfigurationKeyUpdate
{
    public string KeyName { get; set; }
    public string NewValue { get; set; }
    public string Description { get; set; }
}
```

## ApplicationsController

The `ApplicationsController` provides RESTful API endpoints for managing applications in the Dotnet Config Server. Applications serve as the top-level containers for configurations, allowing microservices to organize their configuration data hierarchically. The controller handles CRUD operations for applications and provides endpoints to retrieve all configurations associated with a specific application.

**Key Features:**
- Create, read, update, and delete applications
- Retrieve all applications with pagination support
- Get all configurations for a specific application
- RESTful API design with proper HTTP status codes
- Comprehensive error handling and logging
- Integration with configuration repositories for hierarchical data management

### Usage Example

```csharp
using DotnetConfigServer.Controllers;
using DotnetConfigServer.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// Example: Using ApplicationsController in a service
public class ApplicationManagementService
{
    private readonly ApplicationsController _controller;
    private readonly ILogger<ApplicationManagementService> _logger;

    public ApplicationManagementService(
        ApplicationsController controller,
        ILogger<ApplicationManagementService> logger)
    {
        _controller = controller;
        _logger = logger;
    }

    public async Task<Application> CreateApplicationAsync(
        string name,
        string description = null)
    {
        var application = new Application
        {
            Name = name,
            Description = description,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = "system"
        };

        var result = await _controller.Create(application);

        if (result is CreatedAtActionResult createdResult && createdResult.Value is Application createdApp)
        {
            _logger.LogInformation("Created application: {AppId} - {AppName}", createdApp.Id, createdApp.Name);
            return createdApp;
        }

        throw new Exception("Failed to create application");
    }

    public async Task<Application> GetApplicationByIdAsync(Guid applicationId)
    {
        var result = await _controller.GetById(applicationId);

        if (result is OkObjectResult okResult && okResult.Value is Application app)
        {
            return app;
        }

        throw new Exception("Application not found");
    }

    public async Task<PaginatedResult<Application>> GetAllApplicationsAsync(int page = 1, int pageSize = 10)
    {
        var result = await _controller.GetAll(page, pageSize);

        if (result is OkObjectResult okResult && okResult.Value is PaginatedResult<Application> apps)
        {
            return apps;
        }

        return new PaginatedResult<Application>();
    }

    public async Task<Application> UpdateApplicationAsync(
        Guid applicationId,
        string newName,
        string newDescription = null)
    {
        var existingApp = await GetApplicationByIdAsync(applicationId);

        existingApp.Name = newName;
        existingApp.Description = newDescription;
        existingApp.UpdatedAt = DateTime.UtcNow;
        existingApp.UpdatedBy = "system";

        var result = await _controller.Update(applicationId, existingApp);

        if (result is OkObjectResult okResult && okResult.Value is Application updatedApp)
        {
            _logger.LogInformation("Updated application: {AppId}", applicationId);
            return updatedApp;
        }

        throw new Exception("Failed to update application");
    }

    public async Task DeleteApplicationAsync(Guid applicationId)
    {
        var result = await _controller.Delete(applicationId);

        if (result is NoContentResult)
        {
            _logger.LogInformation("Deleted application: {AppId}", applicationId);
        }
        else
        {
            throw new Exception("Failed to delete application");
        }
    }

    public async Task<List<Configuration>> GetApplicationConfigurationsAsync(Guid applicationId)
    {
        var result = await _controller.GetConfigurations(applicationId);

        if (result is OkObjectResult okResult && okResult.Value is List<Configuration> configs)
        {
            return configs;
        }

        return new List<Configuration>();
    }
}

// Example: Calling endpoints via HTTP client
public class ApplicationClient
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl = "https://localhost:5001/api/v1/applications";

    public ApplicationClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<Application> CreateApplicationAsync(Application application)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}", application);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Application>();
    }

    public async Task<Application> GetApplicationAsync(Guid applicationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{applicationId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Application>();
    }

    public async Task<PaginatedResult<Application>> GetAllApplicationsAsync(int page = 1, int pageSize = 10)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}?page={page}&pageSize={pageSize}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PaginatedResult<Application>>();
    }

    public async Task<Application> UpdateApplicationAsync(Guid applicationId, Application application)
    {
        var response = await _httpClient.PutAsJsonAsync($"{_baseUrl}/{applicationId}", application);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Application>();
    }

    public async Task DeleteApplicationAsync(Guid applicationId)
    {
        var response = await _httpClient.DeleteAsync($"{_baseUrl}/{applicationId}");
        response.EnsureSuccessStatusCode();
    }

    public async Task<List<Configuration>> GetApplicationConfigurationsAsync(Guid applicationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{applicationId}/configurations");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<Configuration>>();
    }
}

## ChangeRequestsController

The `ChangeRequestsController` provides RESTful API endpoints for managing configuration change requests through an approval workflow. Configuration changes submitted via this controller are held as pending until an authorized reviewer approves or rejects them. Approved changes are applied atomically, ensuring consistency across the configuration server.

**Key Features:**
- Submit new configuration change requests for approval
- Retrieve single change requests by ID
- List all pending change requests awaiting review
- Filter change requests by configuration ID and status
- Approve pending change requests with optional immediate application
- Reject pending change requests with optional comment
- Cancel pending change requests
- RESTful API design with proper HTTP status codes
- Comprehensive error handling and logging
- Integration with change request service for workflow management

### Usage Example

```csharp
using DotnetConfigServer.Controllers;
using DotnetConfigServer.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// Example: Using ChangeRequestsController in a service
public class ChangeRequestManagementService
{
    private readonly ChangeRequestsController _controller;
    private readonly ILogger<ChangeRequestManagementService> _logger;

    public ChangeRequestManagementService(
        ChangeRequestsController controller,
        ILogger<ChangeRequestManagementService> logger)
    {
        _controller = controller;
        _logger = logger;
    }

    public async Task<ChangeRequest> SubmitChangeRequestAsync(
        Guid configurationId,
        List<ConfigurationKey> changes,
        string requestedBy = null)
    {
        var changeRequest = new ChangeRequest
        {
            ConfigurationId = configurationId,
            Changes = changes,
            Description = "Database timeout configuration update",
            RequestedBy = requestedBy ?? "system",
            Status = ChangeRequestStatus.Pending,
            CreatedAt = DateTime.UtcNow
        };

        var result = await _controller.Submit(changeRequest);

        if (result is CreatedAtActionResult createdResult && createdResult.Value is ChangeRequest createdRequest)
        {
            _logger.LogInformation("Submitted change request {RequestId} for configuration {ConfigId}", 
                createdRequest.Id, configurationId);
            return createdRequest;
        }

        throw new Exception("Failed to submit change request");
    }

    public async Task<ChangeRequest> GetChangeRequestAsync(Guid requestId)
    {
        var result = await _controller.GetById(requestId);

        if (result is OkObjectResult okResult && okResult.Value is ChangeRequest request)
        {
            return request;
        }

        throw new Exception("Change request not found");
    }

    public async Task<List<ChangeRequest>> GetPendingChangeRequestsAsync()
    {
        var result = await _controller.GetPending();

        if (result is OkObjectResult okResult && okResult.Value is List<ChangeRequest> requests)
        {
            return requests;
        }

        return new List<ChangeRequest>();
    }

    public async Task<List<ChangeRequest>> GetChangeRequestsByConfigurationAsync(
        Guid configurationId,
        ChangeRequestStatus? status = null)
    {
        var result = await _controller.GetByConfiguration(configurationId, status);

        if (result is OkObjectResult okResult && okResult.Value is List<ChangeRequest> requests)
        {
            return requests;
        }

        return new List<ChangeRequest>();
    }

    public async Task<ChangeRequest> ApproveChangeRequestAsync(
        Guid requestId,
        string reviewerId,
        string comment = null,
        bool applyImmediately = true)
    {
        var decision = new ReviewDecisionRequest
        {
            Comment = comment,
            ApplyImmediately = applyImmediately
        };

        var result = await _controller.Approve(requestId, decision);

        if (result is OkObjectResult okResult && okResult.Value is ChangeRequest approvedRequest)
        {
            _logger.LogInformation("Approved change request {RequestId} by {ReviewerId}", 
                requestId, reviewerId);
            return approvedRequest;
        }

        throw new Exception("Failed to approve change request");
    }

    public async Task<ChangeRequest> RejectChangeRequestAsync(
        Guid requestId,
        string reviewerId,
        string comment = null)
    {
        var decision = new ReviewDecisionRequest
        {
            Comment = comment
        };

        var result = await _controller.Reject(requestId, decision);

        if (result is OkObjectResult okResult && okResult.Value is ChangeRequest rejectedRequest)
        {
            _logger.LogInformation("Rejected change request {RequestId} by {ReviewerId}: {Comment}", 
                requestId, reviewerId, comment ?? "No comment");
            return rejectedRequest;
        }

        throw new Exception("Failed to reject change request");
    }

    public async Task<ChangeRequest> CancelChangeRequestAsync(Guid requestId, string userId)
    {
        var result = await _controller.Cancel(requestId);

        if (result is OkObjectResult okResult && okResult.Value is ChangeRequest cancelledRequest)
        {
            _logger.LogInformation("Cancelled change request {RequestId} by {UserId}", 
                requestId, userId);
            return cancelledRequest;
        }

        throw new Exception("Failed to cancel change request");
    }
}

// Example: Calling endpoints via HTTP client
public class ChangeRequestClient
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl = "https://localhost:5001/api/v1/change-requests";

    public ChangeRequestClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<ChangeRequest> SubmitChangeRequestAsync(ChangeRequest request)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}", request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ChangeRequest>();
    }

    public async Task<ChangeRequest> GetChangeRequestAsync(Guid requestId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{requestId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ChangeRequest>();
    }

    public async Task<List<ChangeRequest>> GetPendingChangeRequestsAsync()
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/pending");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<ChangeRequest>>();
    }

    public async Task<List<ChangeRequest>> GetChangeRequestsByConfigurationAsync(
        Guid configurationId,
        ChangeRequestStatus? status = null)
    {
        var url = $"{_baseUrl}/configuration/{configurationId}";
        if (status.HasValue)
        {
            url += $"?status={(int)status.Value}";
        }

        var response = await _httpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<ChangeRequest>>();
    }

    public async Task<ChangeRequest> ApproveChangeRequestAsync(
        Guid requestId,
        ReviewDecisionRequest decision)
    {
        var response = await _httpClient.PostAsJsonAsync(
            $"{_baseUrl}/{requestId}/approve", decision);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ChangeRequest>();
    }

    public async Task<ChangeRequest> RejectChangeRequestAsync(
        Guid requestId,
        ReviewDecisionRequest decision)
    {
        var response = await _httpClient.PostAsJsonAsync(
            $"{_baseUrl}/{requestId}/reject", decision);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ChangeRequest>();
    }

    public async Task<ChangeRequest> CancelChangeRequestAsync(Guid requestId)
    {
        var response = await _httpClient.PostAsync(
            $"{_baseUrl}/{requestId}/cancel", null);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ChangeRequest>();
    }
}

## VersionsController

The `VersionsController` provides RESTful API endpoints for managing configuration versions in the Dotnet Config Server. It enables version control for configuration changes, allowing users to track history, compare versions, roll back to previous states, and manage version lifecycle. The controller supports creating new versions, publishing active versions, archiving old versions, and cleanup operations.

### Usage Example

```csharp
using DotnetConfigServer.Controllers;
using DotnetConfigServer.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// Example: Using VersionsController in a service
public class VersionManagementService
{
    private readonly VersionsController _controller;
    private readonly ILogger<VersionManagementService> _logger;

    public VersionManagementService(
        VersionsController controller,
        ILogger<VersionManagementService> logger)
    {
        _controller = controller;
        _logger = logger;
    }

    public async Task<List<ConfigurationVersionSummary>> GetVersionHistoryAsync(Guid configurationId)
    {
        var result = await _controller.GetVersions(configurationId);

        if (result is OkObjectResult okResult && okResult.Value is List<ConfigurationVersionSummary> versions)
        {
            return versions;
        }

        return new List<ConfigurationVersionSummary>();
    }

    public async Task<ConfigurationVersion> GetActiveVersionAsync(Guid configurationId)
    {
        var result = await _controller.GetActiveVersion(configurationId);

        if (result is OkObjectResult okResult && okResult.Value is ConfigurationVersion version)
        {
            return version;
        }

        throw new Exception("No active version found");
    }

    public async Task<ConfigurationVersion> CreateVersionAsync(
        Guid configurationId,
        string releaseNotes = null)
    {
        var request = new VersionsController.CreateVersionRequest
        {
            ReleaseNotes = releaseNotes
        };

        var result = await _controller.CreateVersion(configurationId, request);

        if (result is CreatedAtActionResult createdResult && createdResult.Value is ConfigurationVersion version)
        {
            _logger.LogInformation("Created version {VersionId} for configuration {ConfigId}",
                version.Id, configurationId);
            return version;
        }

        throw new Exception("Failed to create version");
    }
}
```

## ConfigurationExporter

The `ConfigurationExporter` class provides utilities for exporting configuration data to multiple formats including JSON, CSV, XML, and environment variable format. It handles serialization with proper escaping and structure preservation, making it ideal for configuration migration, backup, or integration with external systems.

### Usage Example

```csharp
using DotnetConfigServer.Formatters;
using DotnetConfigServer.Models;
using System;
using System.Collections.Generic;

// Create sample configuration data
var configurations = new List<Configuration>
{
    new Configuration
    {
        Id = Guid.NewGuid(),
        Name = "DatabaseConfig",
        Description = "Database connection settings",
        Environment = "Production",
        IsActive = true,
        CreatedAt = DateTime.UtcNow,
        CreatedBy = "admin@example.com"
    },
    new Configuration
    {
        Id = Guid.NewGuid(),
        Name = "CacheConfig",
        Description = "Cache settings",
        Environment = "Production",
        IsActive = true,
        CreatedAt = DateTime.UtcNow,
        CreatedBy = "admin@example.com"
    }
};

var configurationKeys = new List<ConfigurationKey>
{
    new ConfigurationKey
    {
        Id = Guid.NewGuid(),
        Key = "Database:ConnectionString",
        Value = "Server=prod-db;Database=ConfigDb;User=admin;Password=secret",
        Description = "Database connection string",
        IsActive = true,
        CreatedAt = DateTime.UtcNow
    },
    new ConfigurationKey
    {
        Id = Guid.NewGuid(),
        Key = "Cache:Enabled",
        Value = "true",
        Description = "Enable caching",
        IsActive = true,
        CreatedAt = DateTime.UtcNow
    },
    new ConfigurationKey
    {
        Id = Guid.NewGuid(),
        Key = "Cache:Size",
        Value = "100",
        Description = "Cache size in MB",
        IsActive = true,
        CreatedAt = DateTime.UtcNow
    }
};

// Export configurations as JSON (pretty-printed)
var jsonExport = ConfigurationExporter.ExportAsJson(configurations);
Console.WriteLine("JSON Export:");
Console.WriteLine(jsonExport);

// Export configuration keys as JSON (compact)
var keysJsonExport = ConfigurationExporter.ExportKeysAsJson(configurationKeys, pretty: false);
Console.WriteLine("\nKeys JSON Export:");
Console.WriteLine(keysJsonExport);

// Export configurations as CSV
var csvExport = ConfigurationExporter.ExportAsCsv(configurations);
Console.WriteLine("\nCSV Export:");
Console.WriteLine(csvExport);

// Export configuration keys as CSV
var keysCsvExport = ConfigurationExporter.ExportKeysAsCsv(configurationKeys);
Console.WriteLine("\nKeys CSV Export:");
Console.WriteLine(keysCsvExport);

// Export configurations as XML
var xmlExport = ConfigurationExporter.ExportAsXml(configurations);
Console.WriteLine("\nXML Export:");
Console.WriteLine(xmlExport);

// Export configuration keys as XML
var keysXmlExport = ConfigurationExporter.ExportKeysAsXml(configurationKeys);
Console.WriteLine("\nKeys XML Export:");
Console.WriteLine(keysXmlExport);

// Export configuration keys as environment variables format
var envExport = ConfigurationExporter.ExportAsEnvFormat(configurationKeys);
Console.WriteLine("\nEnvironment Variables Format:");
Console.WriteLine(envExport);
```

## VersionsController

**Key Features:**
- Retrieve all versions for a configuration
- Get the currently active version
- Create new configuration versions with release notes
- Publish, archive, and rollback versions
- Compare differences between versions with enriched diff output
- Clean up old versions with configurable limits
- RESTful API design with proper HTTP status codes
- Comprehensive error handling and logging

### Usage Example

```csharp
using DotnetConfigServer.Controllers;
using DotnetConfigServer.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// Example: Using VersionsController in a service
public class VersionManagementService
{
    private readonly VersionsController _controller;
    private readonly ILogger<VersionManagementService> _logger;

    public VersionManagementService(
        VersionsController controller,
        ILogger<VersionManagementService> logger)
    {
        _controller = controller;
        _logger = logger;
    }

    public async Task<List<ConfigurationVersionSummary>> GetVersionHistoryAsync(Guid configurationId)
    {
        var result = await _controller.GetVersions(configurationId);

        if (result is OkObjectResult okResult && okResult.Value is List<ConfigurationVersionSummary> versions)
        {
            return versions;
        }

        return new List<ConfigurationVersionSummary>();
    }

    public async Task<ConfigurationVersion> GetActiveVersionAsync(Guid configurationId)
    {
        var result = await _controller.GetActiveVersion(configurationId);

        if (result is OkObjectResult okResult && okResult.Value is ConfigurationVersion version)
        {
            return version;
        }

        throw new Exception("No active version found");
    }

    public async Task<ConfigurationVersion> GetVersionAsync(Guid configurationId, Guid versionId)
    {
        var result = await _controller.GetVersion(configurationId, versionId);

        if (result is OkObjectResult okResult && okResult.Value is ConfigurationVersion version)
        {
            return version;
        }

        throw new Exception("Version not found");
    }

    public async Task<ConfigurationVersion> CreateVersionAsync(
        Guid configurationId,
        string releaseNotes = null)
    {
        var request = new VersionsController.CreateVersionRequest
        {
            ReleaseNotes = releaseNotes
        };

        var result = await _controller.CreateVersion(configurationId, request);

        if (result is CreatedAtActionResult createdResult && createdResult.Value is ConfigurationVersion version)
        {
            _logger.LogInformation("Created version {VersionId} for configuration {ConfigId}", 
                version.Id, configurationId);
            return version;
        }

        throw new Exception("Failed to create version");
    }

    public async Task<ConfigurationVersion> PublishVersionAsync(Guid configurationId, Guid versionId)
    {
        var result = await _controller.PublishVersion(configurationId, versionId);

        if (result is OkObjectResult okResult && okResult.Value is ConfigurationVersion version)
        {
            _logger.LogInformation("Published version {VersionId}", versionId);
            return version;
        }

        throw new Exception("Failed to publish version");
    }

    public async Task<ConfigurationVersion> ArchiveVersionAsync(Guid configurationId, Guid versionId)
    {
        var result = await _controller.ArchiveVersion(configurationId, versionId);

        if (result is OkObjectResult okResult && okResult.Value is ConfigurationVersion version)
        {
            _logger.LogInformation("Archived version {VersionId}", versionId);
            return version;
        }

        throw new Exception("Failed to archive version");
    }

    public async Task<ConfigurationVersion> RollbackAsync(
        Guid configurationId,
        Guid previousVersionId)
    {
        var result = await _controller.Rollback(configurationId, previousVersionId);

        if (result is OkObjectResult okResult && okResult.Value is ConfigurationVersion version)
        {
            _logger.LogInformation("Rolled back to version {VersionId}", previousVersionId);
            return version;
        }

        throw new Exception("Failed to rollback version");
    }

    public async Task<EnrichedDiff> GetDiffAsync(
        Guid configurationId,
        Guid fromVersionId,
        Guid toVersionId)
    {
        var result = await _controller.GetDiff(configurationId, fromVersionId, toVersionId);

        if (result is OkObjectResult okResult && okResult.Value is EnrichedDiff diff)
        {
            return diff;
        }

        throw new Exception("Failed to get diff");
    }

    public async Task<int> CleanupVersionsAsync(Guid configurationId, int maxVersions = 100)
    {
        var result = await _controller.Cleanup(configurationId, maxVersions);

        if (result is OkObjectResult okResult && okResult.Value is VersionsController.CleanupResponse response)
        {
            _logger.LogInformation("Cleaned up {Count} old versions", response.ArchivedCount);
            return response.ArchivedCount;
        }

        return 0;
    }
}

// Example: Calling endpoints via HTTP client
public class VersionClient
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl = "https://localhost:5001/api/v1/configurations";

    public VersionClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<List<ConfigurationVersionSummary>> GetVersionHistoryAsync(Guid configurationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{configurationId}/versions");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<ConfigurationVersionSummary>>();
    }

    public async Task<ConfigurationVersion> GetActiveVersionAsync(Guid configurationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{configurationId}/versions/active");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ConfigurationVersion>();
    }

    public async Task<ConfigurationVersion> GetVersionAsync(Guid configurationId, Guid versionId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{configurationId}/versions/{versionId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ConfigurationVersion>();
    }

    public async Task<ConfigurationVersion> CreateVersionAsync(
        Guid configurationId,
        string releaseNotes = null)
    {
        var request = new { releaseNotes };
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/{configurationId}/versions", request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ConfigurationVersion>();
    }

    public async Task<ConfigurationVersion> PublishVersionAsync(Guid configurationId, Guid versionId)
    {
        var response = await _httpClient.PostAsync($"{_baseUrl}/{configurationId}/versions/{versionId}/publish", null);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ConfigurationVersion>();
    }

    public async Task<ConfigurationVersion> ArchiveVersionAsync(Guid configurationId, Guid versionId)
    {
        var response = await _httpClient.PostAsync($"{_baseUrl}/{configurationId}/versions/{versionId}/archive", null);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ConfigurationVersion>();
    }

    public async Task<ConfigurationVersion> RollbackAsync(Guid configurationId, Guid previousVersionId)
    {
        var response = await _httpClient.PostAsync($"{_baseUrl}/{configurationId}/versions/{previousVersionId}/rollback", null);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ConfigurationVersion>();
    }

    public async Task<EnrichedDiff> GetDiffAsync(
        Guid configurationId,
        Guid fromVersionId,
        Guid toVersionId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{configurationId}/versions/{fromVersionId}/diff/{toVersionId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<EnrichedDiff>();
    }

    public async Task<int> CleanupVersionsAsync(Guid configurationId, int maxVersions = 100)
    {
        var response = await _httpClient.PostAsync($"{_baseUrl}/{configurationId}/versions/cleanup?maxVersions={maxVersions}", null);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<VersionsController.CleanupResponse>();
        return result?.ArchivedCount ?? 0;
    }
}
```

## RollbackController

The `RollbackController` provides RESTful API endpoints for executing rollbacks to previous configuration versions. It allows users to preview changes before applying them, view rollback history, and roll back to any previous version with a reason. This controller is essential for configuration recovery and rollback scenarios.

### Usage Example

```csharp
using DotnetConfigServer.Controllers;
using DotnetConfigServer.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// Example: Using RollbackController in a service
public class RollbackManagementService
{
    private readonly RollbackController _controller;
    private readonly ILogger<RollbackManagementService> _logger;

    public RollbackManagementService(
        RollbackController controller,
        ILogger<RollbackManagementService> logger)
    {
        _controller = controller;
        _logger = logger;
    }

    public async Task<List<RollbackRecord>> GetRollbackHistoryAsync(Guid configurationId)
    {
        var result = await _controller.GetHistory(configurationId);

        if (result is OkObjectResult okResult && okResult.Value is List<RollbackRecord> history)
        {
            return history;
        }

        return new List<RollbackRecord>();
    }

    public async Task<RollbackResult> ExecuteRollbackAsync(
        Guid configurationId,
        Guid targetVersionId,
        string reason)
    {
        var request = new RollbackController.RollbackRequest { Reason = reason };
        var result = await _controller.ExecuteRollback(configurationId, targetVersionId, request);

        if (result is OkObjectResult okResult && okResult.Value is RollbackResult rollbackResult)
        {
            _logger.LogInformation("Executed rollback to version {VersionId} for configuration {ConfigId}: {Reason}",
                targetVersionId, configurationId, reason);
            return rollbackResult;
        }

        throw new Exception("Failed to execute rollback");
    }

    public async Task<RollbackPreview> GetRollbackPreviewAsync(Guid configurationId, Guid targetVersionId)
    {
        var result = await _controller.PreviewRollback(configurationId, targetVersionId);

        if (result is OkObjectResult okResult && okResult.Value is RollbackPreview preview)
        {
            return preview;
        }

        throw new Exception("Failed to get rollback preview");
    }
}

// Example: Calling endpoints via HTTP client
public class RollbackClient
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl = "https://localhost:5001/api/v1/configurations";

    public RollbackClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<List<RollbackRecord>> GetRollbackHistoryAsync(Guid configurationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{configurationId}/rollback/history");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<RollbackRecord>>();
    }

    public async Task<RollbackResult> ExecuteRollbackAsync(Guid configurationId, Guid targetVersionId, string reason)
    {
        var request = new { reason };
        var response = await _httpClient.PostAsJsonAsync(
            $"{_baseUrl}/{configurationId}/rollback/{targetVersionId}",
            request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<RollbackResult>();
    }

    public async Task<RollbackPreview> GetRollbackPreviewAsync(Guid configurationId, Guid targetVersionId)
    {
        var response = await _httpClient.GetAsync(
            $"{_baseUrl}/{configurationId}/rollback/preview/{targetVersionId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<RollbackPreview>();
    }
}
```

## RollbackServiceTests

The `RollbackServiceTests` class (defined in `tests/dotnet-config-server.Tests/RollbackServiceTests.cs`) exercises the rollback workflow end to end. It verifies that executing a rollback for a version that does not exist throws `ConfigurationNotFoundException`, that a valid rollback returns a `RollbackResult`, and that rolling back to a previous version creates an audit entry with metadata. It also checks that rollback history queries return the recorded `RollbackRecord`s and that previews surface the pending changes while detecting unsafe rollbacks, such as when a required key would be deleted.

### Usage Example

```csharp
// Run the full suite from the repository root:
//   dotnet test tests/dotnet-config-server.Tests --filter "FullyQualifiedName~RollbackServiceTests"

// Or drive the scenarios directly - each public method is an independent xUnit test case.
var tests = new RollbackServiceTests();

// Rolling back to a version that does not exist must throw ConfigurationNotFoundException
await tests.ExecuteRollbackAsync_VersionNotFound_ThrowsConfigurationNotFoundException();

// A valid rollback must complete and return a RollbackResult
await tests.ExecuteRollbackAsync_ValidRollback_ReturnsRollbackResult();

// Rolling back to a previous version must create an audit entry with metadata
await tests.ExecuteRollbackAsync_ToPreviousVersion_CreatesAuditEntryWithMetadata();

// History lookups must return the recorded RollbackRecords
await tests.GetRollbackHistoryAsync_ReturnsRollbackRecords();

// Previews must return the pending changes and detect unsafe rollbacks,
// including the case where a required key would be deleted
await tests.PreviewRollbackAsync_ReturnsChangesAndDetectsUnsafeRollbacks();
await tests.PreviewRollbackAsync_DetectsUnsafeRollback_WhenRequiredKeyWouldBeDeleted();
```

## DiffServiceTests

The `DiffServiceTests` class (defined in `tests/dotnet-config-server.Tests/DiffServiceTests.cs`) exercises the diff engine that compares two versions of a configuration. It verifies that generating a diff for a missing source or target version throws `ConfigurationNotFoundException`, that identical versions produce an empty diff, and that added, removed, and modified keys are all detected correctly. It also validates the `IgnoreWhitespace` option so whitespace-only changes are ignored while real changes still surface, and confirms that version summaries calculate the correct change counts through the public API.

### Usage Example

```csharp
// Run the full suite from the repository root:
//   dotnet test tests/dotnet-config-server.Tests --filter "FullyQualifiedName~DiffServiceTests"

// Or drive the scenarios directly - each public method is an independent xUnit test case.
var tests = new DiffServiceTests();

// Generating a diff whose source version does not exist must throw ConfigurationNotFoundException
await tests.GenerateDiffAsync_FromVersionNotFound_ThrowsConfigurationNotFoundException();

// Generating a diff whose target version does not exist must throw ConfigurationNotFoundException
await tests.GenerateDiffAsync_ToVersionNotFound_ThrowsConfigurationNotFoundException();

// Two identical versions must produce an empty diff
await tests.GenerateDiffAsync_IdenticalVersions_ReturnsEmptyDiff();

// Newly added keys must be detected as additions
await tests.GenerateDiffAsync_AddsKeys_DetectsAddedKeys();

// Removed keys must be detected as deletions
await tests.GenerateDiffAsync_RemovesKeys_DetectsDeletedKeys();

// Changed values must be detected as modifications
await tests.GenerateDiffAsync_ChangesValues_DetectsModifiedKeys();

// With IgnoreWhitespace enabled, whitespace-only edits must not be reported
await tests.GenerateDiffAsync_IgnoreWhitespace_WhitespaceChangesNotDetected();

// ...while genuine value changes must still be detected
await tests.GenerateDiffAsync_IgnoreWhitespace_ActualChangesStillDetected();

// Version summaries must report the correct change counts
await tests.ComparVersionsAsync_WithChanges_ReturnsCorrectSummary();

// Summary calculations must honor the IgnoreWhitespace option as well
await tests.ComparVersionsAsync_IgnoreWhitespace_CalculatesCorrectly();

// Added keys must also be detectable through the public API surface
await tests.GenerateDiffAsync_DetectsAddedKeys_ThroughPublicAPI();
```

## ConfigurationDiffController

The `ConfigurationDiffController` exposes read-only endpoints for comparing two versions of the same configuration. Both endpoints live under `api/v1/configurations/{configurationId}/ConfigurationDiff` and return JSON. Each request first checks that both versions exist and belong to the given configuration, and responds `404 Not Found` otherwise.

| Method | Route | Returns |
|--------|-------|---------|
| GET | `compare/{fromVersionId}/{toVersionId}` | `ConfigurationDiff`: added, removed and changed keys |
| GET | `summary/{version1Id}/{version2Id}` | `ConfigurationDiffSummary`: added, removed and changed counts |

### Usage Example

```bash
# Detailed diff between two versions
curl -s https://localhost:5001/api/v1/configurations/<configId>/ConfigurationDiff/compare/<fromVersionId>/<toVersionId> | jq .

# Summary counts between the same two versions
curl -s https://localhost:5001/api/v1/configurations/<configId>/ConfigurationDiff/summary/<fromVersionId>/<toVersionId> | jq .
```

## ValidationRulesController

The `ValidationRulesController` provides RESTful API endpoints for managing configuration validation rules. Validation rules define constraints that configurations must satisfy, enabling automated validation of configuration data before deployment. This controller supports CRUD operations for validation rules and provides endpoints to validate configurations against defined rules.

**Key Features:**
- List all validation rules for a configuration
- Create new validation rules with custom constraints
- Retrieve, update, and delete individual validation rules
- Validate configurations or specific versions against active rules
- RESTful API design with proper HTTP status codes
- Comprehensive error handling and logging

### Usage Example

```csharp
using DotnetConfigServer.Controllers;
using DotnetConfigServer.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// Example: Using ValidationRulesController in a service
public class ValidationRuleManagementService
{
 private readonly ValidationRulesController _controller;
 private readonly ILogger<ValidationRuleManagementService> _logger;

 public ValidationRuleManagementService(
 ValidationRulesController controller,
 ILogger<ValidationRuleManagementService> logger)
 {
 _controller = controller;
 _logger = logger;
 }

 public async Task<List<ValidationRule>> GetValidationRulesAsync(Guid configurationId)
 {
 var result = await _controller.GetRules(configurationId);

 if (result is OkObjectResult okResult && okResult.Value is List<ValidationRule> rules)
 {
 return rules;
 }

 return new List<ValidationRule>();
 }

 public async Task<ValidationRule> CreateValidationRuleAsync(
 Guid configurationId,
 string ruleName,
 string ruleType,
 string ruleValue,
 string description = null)
 {
 var validationRule = new ValidationRule
 {
 ConfigurationId = configurationId,
 Name = ruleName,
 Type = ruleType,
 Value = ruleValue,
 Description = description ?? "Automated validation rule",
 IsActive = true,
 CreatedAt = DateTime.UtcNow,
 CreatedBy = "system"
 };

 var result = await _controller.CreateRule(configurationId, validationRule);

 if (result is CreatedAtActionResult createdResult && createdResult.Value is ValidationRule createdRule)
 {
 _logger.LogInformation("Created validation rule {RuleId} for configuration {ConfigId}",
 createdRule.Id, configurationId);
 return createdRule;
 }

 throw new Exception("Failed to create validation rule");
 }

 public async Task<ValidationRule> GetValidationRuleAsync(Guid configurationId, Guid ruleId)
 {
 var result = await _controller.GetRule(configurationId, ruleId);

 if (result is OkObjectResult okResult && okResult.Value is ValidationRule rule)
 {
 return rule;
 }

 throw new Exception("Validation rule not found");
 }

 public async Task<ValidationRule> UpdateValidationRuleAsync(
 Guid configurationId,
 Guid ruleId,
 string newValue,
 string updatedBy)
 {
 var existingRule = await GetValidationRuleAsync(configurationId, ruleId);

 existingRule.Value = newValue;
 existingRule.UpdatedAt = DateTime.UtcNow;
 existingRule.UpdatedBy = updatedBy;

 var result = await _controller.UpdateRule(configurationId, ruleId, existingRule);

 if (result is OkObjectResult okResult && okResult.Value is ValidationRule updatedRule)
 {
 _logger.LogInformation("Updated validation rule {RuleId}", ruleId);
 return updatedRule;
 }

 throw new Exception("Failed to update validation rule");
 }

 public async Task DeleteValidationRuleAsync(Guid configurationId, Guid ruleId)
 {
 var result = await _controller.DeleteRule(configurationId, ruleId);

 if (result is NoContentResult)
 {
 _logger.LogInformation("Deleted validation rule {RuleId}", ruleId);
 }
 else
 {
 throw new Exception("Failed to delete validation rule");
 }
 }

 public async Task<ValidationRuleResult> ValidateConfigurationAsync(
 Guid configurationId,
 Guid? versionId = null)
 {
 var request = new ValidationRulesController.ValidationRequest
 {
 VersionId = versionId
 };

 var result = await _controller.ValidateConfiguration(configurationId, request);

 if (result is OkObjectResult okResult && okResult.Value is ValidationRuleResult validationResult)
 {
 return validationResult;
 }

 throw new Exception("Failed to validate configuration");
 }
}

// Example: Calling endpoints via HTTP client
public class ValidationRuleClient
{
 private readonly HttpClient _httpClient;
 private readonly string _baseUrl = "https://localhost:5001/api/v1/configurations";

 public ValidationRuleClient(HttpClient httpClient)
 {
 _httpClient = httpClient;
 }

 public async Task<List<ValidationRule>> GetValidationRulesAsync(Guid configurationId)
 {
 var response = await _httpClient.GetAsync($"{_baseUrl}/{configurationId}/validation-rules");
 response.EnsureSuccessStatusCode();
 return await response.Content.ReadFromJsonAsync<List<ValidationRule>>();
 }

 public async Task<ValidationRule> CreateValidationRuleAsync(
 Guid configurationId,
 ValidationRule rule)
 {
 var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/{configurationId}/validation-rules", rule);
 response.EnsureSuccessStatusCode();
 return await response.Content.ReadFromJsonAsync<ValidationRule>();
 }

 public async Task<ValidationRule> GetValidationRuleAsync(Guid configurationId, Guid ruleId)
 {
 var response = await _httpClient.GetAsync($"{_baseUrl}/{configurationId}/validation-rules/{ruleId}");
 response.EnsureSuccessStatusCode();
 return await response.Content.ReadFromJsonAsync<ValidationRule>();
 }

 public async Task<ValidationRule> UpdateValidationRuleAsync(
 Guid configurationId,
 Guid ruleId,
 ValidationRule rule)
 {
 var response = await _httpClient.PutAsJsonAsync($"{_baseUrl}/{configurationId}/validation-rules/{ruleId}", rule);
 response.EnsureSuccessStatusCode();
 return await response.Content.ReadFromJsonAsync<ValidationRule>();
 }

 public async Task DeleteValidationRuleAsync(Guid configurationId, Guid ruleId)
 {
 var response = await _httpClient.DeleteAsync($"{_baseUrl}/{configurationId}/validation-rules/{ruleId}");
 response.EnsureSuccessStatusCode();
 }

 public async Task<ValidationRuleResult> ValidateConfigurationAsync(
 Guid configurationId,
 Guid? versionId = null)
 {
 var request = new { versionId };
 var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/{configurationId}/validation-rules/validate", request);
 response.EnsureSuccessStatusCode();
 return await response.Content.ReadFromJsonAsync<ValidationRuleResult>();
 }
}

## ConfigurationsController

**Key Features:**
- Create, read, update, and delete configurations
- Retrieve all configurations for a specific application
- Manage configuration keys (add, retrieve)
- Search configurations by query and application
- Search configuration keys by text and/or key prefix
- RESTful API design with proper HTTP status codes
- Comprehensive error handling and logging
- Integration with versioning and webhook services

### Usage Example

```csharp
using DotnetConfigServer.Controllers;
using DotnetConfigServer.Models;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// Example: Using ConfigurationsController in a service
public class ConfigurationManagementService
{
    private readonly ConfigurationsController _controller;
    private readonly ILogger<ConfigurationManagementService> _logger;

    public ConfigurationManagementService(
        ConfigurationsController controller,
        ILogger<ConfigurationManagementService> logger)
    {
        _controller = controller;
        _logger = logger;
    }

    public async Task<Configuration> CreateConfigurationAsync(
        Guid applicationId,
        string name,
        string environment,
        string description)
    {
        var configuration = new Configuration
        {
            ApplicationId = applicationId,
            Name = name,
            Environment = environment,
            Description = description,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = "system"
        };

        var result = await _controller.Create(configuration);

        if (result is CreatedAtActionResult createdResult && createdResult.Value is Configuration createdConfig)
        {
            _logger.LogInformation("Created configuration: {ConfigId}", createdConfig.Id);
            return createdConfig;
        }

        throw new Exception("Failed to create configuration");
    }

    public async Task<Configuration> GetConfigurationByIdAsync(Guid configurationId)
    {
        var result = await _controller.GetById(configurationId);

        if (result is OkObjectResult okResult && okResult.Value is Configuration config)
        {
            return config;
        }

        throw new Exception("Configuration not found");
    }

    public async Task<List<Configuration>> GetConfigurationsByApplicationAsync(Guid applicationId)
    {
        var result = await _controller.GetByApplication(applicationId);

        if (result is OkObjectResult okResult && okResult.Value is List<Configuration> configs)
        {
            return configs;
        }

        return new List<Configuration>();
    }

    public async Task<Configuration> UpdateConfigurationAsync(
        Guid configurationId,
        string newName,
        string newDescription)
    {
        var existingConfig = await GetConfigurationByIdAsync(configurationId);

        existingConfig.Name = newName;
        existingConfig.Description = newDescription;
        existingConfig.UpdatedAt = DateTime.UtcNow;
        existingConfig.UpdatedBy = "system";

        var result = await _controller.Update(configurationId, existingConfig);

        if (result is OkObjectResult okResult && okResult.Value is Configuration updatedConfig)
        {
            _logger.LogInformation("Updated configuration: {ConfigId}", configurationId);
            return updatedConfig;
        }

        throw new Exception("Failed to update configuration");
    }

    public async Task DeleteConfigurationAsync(Guid configurationId)
    {
        var result = await _controller.Delete(configurationId);

        if (result is NoContentResult)
        {
            _logger.LogInformation("Deleted configuration: {ConfigId}", configurationId);
        }
        else
        {
            throw new Exception("Failed to delete configuration");
        }
    }

    public async Task<List<ConfigurationKey>> GetConfigurationKeysAsync(Guid configurationId)
    {
        var result = await _controller.GetKeys(configurationId);

        if (result is OkObjectResult okResult && okResult.Value is List<ConfigurationKey> keys)
        {
            return keys;
        }

        return new List<ConfigurationKey>();
    }

    public async Task<ConfigurationKey> AddConfigurationKeyAsync(
        Guid configurationId,
        string keyName,
        string keyValue)
    {
        var key = new ConfigurationKey
        {
            KeyName = keyName,
            Value = keyValue,
            Description = $"Added via API at {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}",
            CreatedAt = DateTime.UtcNow,
            CreatedBy = "system"
        };

        var result = await _controller.AddKey(configurationId, key);

        if (result is CreatedAtActionResult createdResult && createdResult.Value is ConfigurationKey createdKey)
        {
            _logger.LogInformation("Added key {KeyName} to configuration {ConfigId}", keyName, configurationId);
            return createdKey;
        }

        throw new Exception("Failed to add configuration key");
    }

    public async Task<List<Configuration>> SearchConfigurationsAsync(
        string searchQuery,
        Guid? applicationId = null)
    {
        var result = await _controller.Search(searchQuery, applicationId);

        if (result is OkObjectResult okResult && okResult.Value is List<Configuration> configs)
        {
            return configs;
        }

        return new List<Configuration>();
    }

    public async Task<List<ConfigurationKey>> SearchConfigurationKeysAsync(
        string searchQuery,
        string? keyPrefix = null,
        Guid? configurationId = null)
    {
        var result = await _controller.SearchKeys(searchQuery, keyPrefix, configurationId);

        if (result is OkObjectResult okResult && okResult.Value is List<ConfigurationKey> keys)
        {
            return keys;
        }

        return new List<ConfigurationKey>();
    }
}

// Example: Calling endpoints via HTTP client
public class ConfigurationClient
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl = "https://localhost:5001/api/v1/configurations";

    public ConfigurationClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<Configuration> CreateConfigurationAsync(Configuration configuration)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}", configuration);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Configuration>();
    }

    public async Task<Configuration> GetConfigurationAsync(Guid configurationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{configurationId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Configuration>();
    }

    public async Task<List<Configuration>> GetConfigurationsByApplicationAsync(Guid applicationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/application/{applicationId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<Configuration>>();
    }

    public async Task<Configuration> UpdateConfigurationAsync(Guid configurationId, Configuration configuration)
    {
        var response = await _httpClient.PutAsJsonAsync($"{_baseUrl}/{configurationId}", configuration);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Configuration>();
    }

    public async Task DeleteConfigurationAsync(Guid configurationId)
    {
        var response = await _httpClient.DeleteAsync($"{_baseUrl}/{configurationId}");
        response.EnsureSuccessStatusCode();
    }

    public async Task<List<ConfigurationKey>> GetConfigurationKeysAsync(Guid configurationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{configurationId}/keys");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<ConfigurationKey>>();
    }

    public async Task<ConfigurationKey> AddConfigurationKeyAsync(Guid configurationId, ConfigurationKey key)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/{configurationId}/keys", key);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ConfigurationKey>();
    }

    public async Task<List<Configuration>> SearchConfigurationsAsync(string query, Guid? applicationId = null)
    {
        var url = $"{_baseUrl}/search?q={Uri.EscapeDataString(query)}";
        if (applicationId.HasValue)
        {
            url += $"&applicationId={applicationId.Value}";
        }

        var response = await _httpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<Configuration>>();
    }

    public async Task<List<ConfigurationKey>> SearchConfigurationKeysAsync(
        string query,
        string? prefix = null,
        Guid? configurationId = null)
    {
        var url = $"{_baseUrl}/keys/search?q={Uri.EscapeDataString(query)}";
        if (!string.IsNullOrEmpty(prefix))
        {
            url += $"&prefix={Uri.EscapeDataString(prefix)}";
        }
        if (configurationId.HasValue)
        {
            url += $"&configurationId={configurationId.Value}";
        }

        var response = await _httpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<ConfigurationKey>>();
    }
}
```

## WebhooksController

The `WebhooksController` provides RESTful API endpoints for managing webhook subscriptions and testing webhook deliveries. It enables external systems to be notified of configuration changes by subscribing to specific events and receiving payloads at configured URLs. The controller supports CRUD operations for webhook subscriptions, testing webhook endpoints, and retrieving delivery history.

**Key Features:**
- Create, read, update, and delete webhook subscriptions
- Retrieve all webhook subscriptions for a specific application
- Test webhook endpoints with sample payloads
- Retrieve recent webhook delivery history
- RESTful API design with proper HTTP status codes
- Comprehensive error handling and logging
- Integration with webhook service for delivery management

### Outbound Target Restrictions

Subscriber URLs are called from the server, so by default deliveries and test calls refuse internal targets (server-side request forgery protection). The check runs when each connection opens, after DNS resolution, so a hostname that resolves to an internal address is refused too. Redirects are not followed: a 3xx response is reported as a failed delivery.

Blocked address ranges: loopback (`127.0.0.0/8`, `::1`), unspecified (`0.0.0.0`, `::`), link-local (`169.254.0.0/16`, `fe80::/10`), RFC1918 private (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`) and IPv6 unique-local (`fc00::/7`). IPv4-mapped IPv6 addresses are classified by their IPv4 address.

To deliver to internal services, opt in with `DotnetConfigServer:Webhook:AllowPrivateNetworkTargets` (default `false`):

```json
{
  "DotnetConfigServer": {
    "Webhook": {
      "AllowPrivateNetworkTargets": true
    }
  }
}
```

The setting applies to every webhook subscription. Leave it `false` on servers that accept subscriptions from untrusted API clients.

### Usage Example

```csharp
using DotnetConfigServer.Controllers;
using DotnetConfigServer.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// Example: Using WebhooksController in a service
public class WebhookManagementService
{
    private readonly WebhooksController _controller;
    private readonly ILogger<WebhookManagementService> _logger;

    public WebhookManagementService(
        WebhooksController controller,
        ILogger<WebhookManagementService> logger)
    {
        _controller = controller;
        _logger = logger;
    }

    public async Task<WebhookSubscription> CreateWebhookSubscriptionAsync(
        Guid applicationId,
        string webhookUrl,
        string[] triggerEvents)
    {
        var subscription = new WebhookSubscription
        {
            ApplicationId = applicationId,
            Url = webhookUrl,
            TriggerEvents = triggerEvents,
            Secret = Guid.NewGuid().ToString(),
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        var result = await _controller.Create(subscription);

        if (result is CreatedAtActionResult createdResult && createdResult.Value is WebhookSubscription createdSub)
        {
            _logger.LogInformation("Created webhook subscription {SubId} for {Url}", createdSub.Id, webhookUrl);
            return createdSub;
        }

        throw new Exception("Failed to create webhook subscription");
    }

    public async Task<WebhookSubscription> GetWebhookSubscriptionAsync(Guid subscriptionId)
    {
        var result = await _controller.GetById(subscriptionId);

        if (result is OkObjectResult okResult && okResult.Value is WebhookSubscription subscription)
        {
            return subscription;
        }

        throw new Exception("Webhook subscription not found");
    }

    public async Task<List<WebhookSubscription>> GetApplicationWebhooksAsync(Guid applicationId)
    {
        var result = await _controller.GetByApplication(applicationId);

        if (result is OkObjectResult okResult && okResult.Value is List<WebhookSubscription> subscriptions)
        {
            return subscriptions;
        }

        return new List<WebhookSubscription>();
    }

    public async Task<WebhookSubscription> UpdateWebhookSubscriptionAsync(
        Guid subscriptionId,
        string newUrl,
        string[] triggerEvents)
    {
        var existingSub = await GetWebhookSubscriptionAsync(subscriptionId);

        existingSub.Url = newUrl;
        existingSub.TriggerEvents = triggerEvents;
        existingSub.UpdatedAt = DateTime.UtcNow;

        var result = await _controller.Update(subscriptionId, existingSub);

        if (result is OkObjectResult okResult && okResult.Value is WebhookSubscription updatedSub)
        {
            _logger.LogInformation("Updated webhook subscription {SubId}", subscriptionId);
            return updatedSub;
        }

        throw new Exception("Failed to update webhook subscription");
    }

    public async Task DeleteWebhookSubscriptionAsync(Guid subscriptionId)
    {
        var result = await _controller.Delete(subscriptionId);

        if (result is NoContentResult)
        {
            _logger.LogInformation("Deleted webhook subscription {SubId}", subscriptionId);
        }
        else
        {
            throw new Exception("Failed to delete webhook subscription");
        }
    }

    public async Task<WebhookTestResult> TestWebhookAsync(Guid subscriptionId)
    {
        var result = await _controller.Test(subscriptionId);

        if (result is OkObjectResult okResult && okResult.Value is WebhookTestResult testResult)
        {
            _logger.LogInformation("Webhook test result - Success: {Success}, Message: {Message}", 
                testResult.Success, testResult.Message);
            return testResult;
        }

        throw new Exception("Failed to test webhook");
    }

    public async Task<List<WebhookDelivery>> GetWebhookDeliveriesAsync(
        Guid subscriptionId,
        int limit = 20)
    {
        var result = await _controller.GetDeliveries(subscriptionId, limit);

        if (result is OkObjectResult okResult && okResult.Value is List<WebhookDelivery> deliveries)
        {
            return deliveries;
        }

        return new List<WebhookDelivery>();
    }
}

// Example: Calling endpoints via HTTP client
public class WebhookClient
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl = "https://localhost:5001/api/v1/webhooks";

    public WebhookClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<WebhookSubscription> CreateWebhookAsync(WebhookSubscription subscription)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}", subscription);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WebhookSubscription>();
    }

    public async Task<WebhookSubscription> GetWebhookAsync(Guid subscriptionId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{subscriptionId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WebhookSubscription>();
    }

    public async Task<List<WebhookSubscription>> GetApplicationWebhooksAsync(Guid applicationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/application/{applicationId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<WebhookSubscription>>();
    }

    public async Task<WebhookSubscription> UpdateWebhookAsync(
        Guid subscriptionId,
        WebhookSubscription subscription)
    {
        var response = await _httpClient.PutAsJsonAsync($"{_baseUrl}/{subscriptionId}", subscription);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WebhookSubscription>();
    }

    public async Task DeleteWebhookAsync(Guid subscriptionId)
    {
        var response = await _httpClient.DeleteAsync($"{_baseUrl}/{subscriptionId}");
        response.EnsureSuccessStatusCode();
    }

    public async Task<WebhookTestResult> TestWebhookAsync(Guid subscriptionId)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/{subscriptionId}/test", new { });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WebhookTestResult>();
    }

    public async Task<List<WebhookDelivery>> GetWebhookDeliveriesAsync(
        Guid subscriptionId,
        int limit = 20)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{subscriptionId}/deliveries?limit={limit}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<WebhookDelivery>>();
    }
}
```

// Example: Using ConfigurationsController in a service
public class ConfigurationManagementService
{
    private readonly ConfigurationsController _controller;
    private readonly ILogger<ConfigurationManagementService> _logger;

    public ConfigurationManagementService(
        ConfigurationsController controller,
        ILogger<ConfigurationManagementService> logger)
    {
        _controller = controller;
        _logger = logger;
    }

    public async Task<Configuration> CreateConfigurationAsync(
        Guid applicationId,
        string name,
        string environment,
        string description)
    {
        var configuration = new Configuration
        {
            ApplicationId = applicationId,
            Name = name,
            Environment = environment,
            Description = description,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = "system"
        };

        var result = await _controller.Create(configuration);
        
        if (result is CreatedAtActionResult createdResult && createdResult.Value is Configuration createdConfig)
        {
            _logger.LogInformation("Created configuration: {ConfigId}", createdConfig.Id);
            return createdConfig;
        }

        throw new Exception("Failed to create configuration");
    }

    public async Task<Configuration> GetConfigurationByIdAsync(Guid configurationId)
    {
        var result = await _controller.GetById(configurationId);
        
        if (result is OkObjectResult okResult && okResult.Value is Configuration config)
        {
            return config;
        }

        throw new Exception("Configuration not found");
    }

    public async Task<List<Configuration>> GetConfigurationsByApplicationAsync(Guid applicationId)
    {
        var result = await _controller.GetByApplication(applicationId);
        
        if (result is OkObjectResult okResult && okResult.Value is List<Configuration> configs)
        {
            return configs;
        }

        return new List<Configuration>();
    }

    public async Task<Configuration> UpdateConfigurationAsync(
        Guid configurationId,
        string newName,
        string newDescription)
    {
        var existingConfig = await GetConfigurationByIdAsync(configurationId);
        
        existingConfig.Name = newName;
        existingConfig.Description = newDescription;
        existingConfig.UpdatedAt = DateTime.UtcNow;
        existingConfig.UpdatedBy = "system";

        var result = await _controller.Update(configurationId, existingConfig);
        
        if (result is OkObjectResult okResult && okResult.Value is Configuration updatedConfig)
        {
            _logger.LogInformation("Updated configuration: {ConfigId}", configurationId);
            return updatedConfig;
        }

        throw new Exception("Failed to update configuration");
    }

    public async Task DeleteConfigurationAsync(Guid configurationId)
    {
        var result = await _controller.Delete(configurationId);
        
        if (result is NoContentResult)
        {
            _logger.LogInformation("Deleted configuration: {ConfigId}", configurationId);
        }
        else
        {
            throw new Exception("Failed to delete configuration");
        }
    }

    public async Task<List<ConfigurationKey>> GetConfigurationKeysAsync(Guid configurationId)
    {
        var result = await _controller.GetKeys(configurationId);
        
        if (result is OkObjectResult okResult && okResult.Value is List<ConfigurationKey> keys)
        {
            return keys;
        }

        return new List<ConfigurationKey>();
    }

    public async Task<ConfigurationKey> AddConfigurationKeyAsync(
        Guid configurationId,
        string keyName,
        string keyValue)
    {
        var key = new ConfigurationKey
        {
            KeyName = keyName,
            Value = keyValue,
            Description = $"Added via API at {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}",
            CreatedAt = DateTime.UtcNow,
            CreatedBy = "system"
        };

        var result = await _controller.AddKey(configurationId, key);
        
        if (result is CreatedAtActionResult createdResult && createdResult.Value is ConfigurationKey createdKey)
        {
            _logger.LogInformation("Added key {KeyName} to configuration {ConfigId}", keyName, configurationId);
            return createdKey;
        }

        throw new Exception("Failed to add configuration key");
    }

    public async Task<List<Configuration>> SearchConfigurationsAsync(
        string searchQuery,
        Guid? applicationId = null)
    {
        var result = await _controller.Search(searchQuery, applicationId);
        
        if (result is OkObjectResult okResult && okResult.Value is List<Configuration> configs)
        {
            return configs;
        }

        return new List<Configuration>();
    }

    public async Task<List<ConfigurationKey>> SearchConfigurationKeysAsync(
        string searchQuery,
        string? keyPrefix = null,
        Guid? configurationId = null)
    {
        var result = await _controller.SearchKeys(searchQuery, keyPrefix, configurationId);
        
        if (result is OkObjectResult okResult && okResult.Value is List<ConfigurationKey> keys)
        {
            return keys;
        }

        return new List<ConfigurationKey>();
    }
}

// Example: Calling endpoints via HTTP client
public class ConfigurationClient
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl = "https://localhost:5001/api/v1/configurations";

    public ConfigurationClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<Configuration> CreateConfigurationAsync(Configuration configuration)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}", configuration);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Configuration>();
    }

    public async Task<Configuration> GetConfigurationAsync(Guid configurationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{configurationId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Configuration>();
    }

    public async Task<List<Configuration>> GetConfigurationsByApplicationAsync(Guid applicationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/application/{applicationId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<Configuration>>();
    }

    public async Task<Configuration> UpdateConfigurationAsync(Guid configurationId, Configuration configuration)
    {
        var response = await _httpClient.PutAsJsonAsync($"{_baseUrl}/{configurationId}", configuration);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Configuration>();
    }

    public async Task DeleteConfigurationAsync(Guid configurationId)
    {
        var response = await _httpClient.DeleteAsync($"{_baseUrl}/{configurationId}");
        response.EnsureSuccessStatusCode();
    }

    public async Task<List<ConfigurationKey>> GetConfigurationKeysAsync(Guid configurationId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{configurationId}/keys");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<ConfigurationKey>>();
    }

    public async Task<ConfigurationKey> AddConfigurationKeyAsync(Guid configurationId, ConfigurationKey key)
    {
        var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}/{configurationId}/keys", key);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ConfigurationKey>();
    }

    public async Task<List<Configuration>> SearchConfigurationsAsync(string query, Guid? applicationId = null)
    {
        var url = $"{_baseUrl}/search?q={Uri.EscapeDataString(query)}";
        if (applicationId.HasValue)
        {
            url += $"&applicationId={applicationId.Value}";
        }
        
        var response = await _httpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<Configuration>>();
    }

    public async Task<List<ConfigurationKey>> SearchConfigurationKeysAsync(
        string query,
        string? prefix = null,
        Guid? configurationId = null)
    {
        var url = $"{_baseUrl}/keys/search?q={Uri.EscapeDataString(query)}";
        if (!string.IsNullOrEmpty(prefix))
        {
            url += $"&prefix={Uri.EscapeDataString(prefix)}";
        }
        if (configurationId.HasValue)
        {
            url += $"&configurationId={configurationId.Value}";
        }
        
        var response = await _httpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<ConfigurationKey>>();
    }
}
```

## AuditLogsController

The `AuditLogsController` provides API endpoints for retrieving and analyzing audit logs within the Dotnet Config Server. It serves as a compliance and debugging interface, allowing users to query audit trails by entity ID, user ID, date ranges, or action types. The controller returns paginated results for efficient data retrieval and includes a summary endpoint that provides aggregated statistics about recent changes.

**Key Features:**
- Retrieve audit logs filtered by entity ID, user ID, date range, or action type
- Paginated results for efficient data retrieval
- Summary endpoint with aggregated statistics (total changes, create/update/delete counts, unique users)
- RESTful API design with proper HTTP status codes
- Comprehensive error handling and logging

### Usage Example

```csharp
using DotnetConfigServer.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

// Example: Using AuditLogsController in a service
public class AuditService
{
    private readonly AuditLogsController _controller;
    private readonly ILogger<AuditService> _logger;

    public AuditService(ILogger<AuditService> logger, IAuditLogRepository repository)
    {
        _logger = logger;
        _controller = new AuditLogsController(repository, logger);
    }

    public async Task LogAuditSummaryAsync()
    {
        // Get summary of changes in the last 7 days
        var summaryResult = await _controller.GetSummary(days: 7);
        
        if (summaryResult is OkObjectResult okResult)
        {
            var summary = okResult.Value as AuditLogsController.AuditSummary;
            
            _logger.LogInformation("Audit Summary - Total: {Total}, Creates: {Creates}, Updates: {Updates}, Deletes: {Deletes}, Users: {Users}",
                summary?.TotalChanges, summary?.CreateCount, summary?.UpdateCount, summary?.DeleteCount, summary?.UniqueUsers);
            
            if (summary?.LastChange.HasValue == true)
            {
                _logger.LogInformation("Last change occurred at: {LastChange}", summary.LastChange.Value);
            }
        }
    }

    public async Task QueryAuditLogsAsync()
    {
        // Get audit logs for a specific entity
        var entityLogsResult = await _controller.GetByEntity("config-12345", page: 1, pageSize: 50);
        
        // Get audit logs for a specific user
        var userLogsResult = await _controller.GetByUser("user@example.com", page: 1, pageSize: 50);
        
        // Get all audit logs with date filtering
        var allLogsResult = await _controller.GetAll(
            from: DateTime.UtcNow.AddDays(-30),
            to: DateTime.UtcNow,
            action: "Created",
            page: 1,
            pageSize: 100
        );
        
        // Get a specific audit log by ID
        var logId = Guid.NewGuid();
        var singleLogResult = await _controller.GetById(logId);
    }
}

// Example: Calling endpoints via HTTP client
public class AuditLogClient
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl = "https://localhost:5001/api/v1/auditlogs";

    public AuditLogClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task GetEntityAuditLogsAsync(string entityId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/entity/{entityId}?page=1&pageSize=50");
        response.EnsureSuccessStatusCode();
        var logs = await response.Content.ReadFromJsonAsync<PaginatedResult<AuditLog>>();
    }

    public async Task GetUserAuditLogsAsync(string userId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/user/{userId}?page=1&pageSize=50");
        response.EnsureSuccessStatusCode();
        var logs = await response.Content.ReadFromJsonAsync<PaginatedResult<AuditLog>>();
    }

    public async Task GetAllAuditLogsAsync(DateTime? from = null, DateTime? to = null, string? action = null)
    {
        var url = $"{_baseUrl}?page=1&pageSize=50";
        if (from.HasValue) url += $"&from={from.Value:yyyy-MM-dd}";
        if (to.HasValue) url += $"&to={to.Value:yyyy-MM-dd}";
        if (!string.IsNullOrEmpty(action)) url += $"&action={Uri.EscapeDataString(action)}";
        
        var response = await _httpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();
        var logs = await response.Content.ReadFromJsonAsync<PaginatedResult<AuditLog>>();
    }

    public async Task<AuditSummary> GetAuditSummaryAsync(int days = 7)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/summary?days={days}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AuditSummary>();
    }

    public async Task<AuditLog> GetAuditLogByIdAsync(Guid logId)
    {
        var response = await _httpClient.GetAsync($"{_baseUrl}/{logId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AuditLog>();
    }
}
```

## ConfigWatchController

The `ConfigWatchController` lets clients find out about configuration changes without polling the configuration endpoints. It offers two transports for the same event: long-polling on `watch`, and Server-Sent Events (SSE) on `watch/sse`. Both are scoped to one application and environment. The `watch/status` endpoint lists the watch requests that are open on the server, for monitoring.

**Key Features:**
- Long-polling with a timeout (default 30 seconds, capped at 60); returns `204 No Content` when the timeout passes without a change
- SSE stream of `config.changed` events, with a heartbeat comment every 5 seconds; the stream closes after at most 60 seconds, so clients should reconnect
- Immediate response when the active version is already newer than `sinceVersion`
- Monitoring endpoint that reports each open watch's application, environment, transport, start time and duration

**Endpoints** (all under `api/v1/config/{appId}/{env}`, where `env` is an environment name such as `Production`):

| Method | Route | Description |
|--------|-------|-------------|
| GET | `watch?sinceVersion={v}&timeout={seconds}` | Long-poll. Returns `200 OK` with a `WatchResponse`, `204 No Content` on timeout, `404 Not Found` if the application has no active version |
| GET | `watch/sse?sinceVersion={v}` | Opens an SSE stream. Each change arrives as `data: {"eventType":"config.changed","data":{...},"id":"...","retry":10000}` |
| GET | `watch/status` | Returns the open watch requests, keyed by request ID |

`sinceVersion` is the major version number the client last applied (the part before the first `.` in `VersionNumber`). Omitting it currently throws `ArgumentNullException`, so always send it.

`WatchResponse` contains `version`, `changedAt`, `configurations` (the application's current configurations) and `isImmediateResponse`, which is `true` when the response was returned without waiting.

### Usage Example

```csharp
using DotnetConfigServer.Controllers;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

// Example: Long-polling for changes to an application's Production configuration
public class ConfigWatchClient
{
    private readonly HttpClient _httpClient;

    public ConfigWatchClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<WatchResponse?> WaitForChangeAsync(Guid appId, int sinceVersion, CancellationToken cancellationToken)
    {
        var url = $"api/v1/config/{appId}/Production/watch?sinceVersion={sinceVersion}&timeout=60";
        var response = await _httpClient.GetAsync(url, cancellationToken);

        // 204 means the timeout passed without a change; the caller should poll again
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WatchResponse>(cancellationToken);
    }
}
```

## DiffViewerController

The `DiffViewerController` provides read-only endpoints for the diff viewer UI. It returns an enriched diff between two versions of a configuration, a version timeline annotated with change statistics, and a non-destructive rollback preview. All endpoints are nested under one configuration and delegate their logic to `IDiffViewerService`. Nothing is persisted or applied by these endpoints.

**Endpoints** (all under `api/v1/configurations/{configurationId}/diff-viewer`):

| Method | Route | Description |
|--------|-------|-------------|
| GET | `{fromVersionId}/{toVersionId}` | Enriched diff between two versions. Returns `200 OK` with an `EnrichedDiff`, or `404 Not Found` if a version does not belong to the configuration |
| GET | `timeline` | Version history for the configuration, oldest first, as a list of `VersionTimelineEntry` |
| GET | `rollback-preview/{targetVersionId}` | Changes a rollback to the target version would make relative to the active version. Returns `200 OK` with a `RollbackPreview`, or `404 Not Found` if the version does not exist |

Errors other than missing versions are logged and returned as `500 Internal Server Error` with `{ "error": "Internal server error" }`.

For request and response details, see [`docs/DiffViewerController.md`](docs/DiffViewerController.md).

## EncryptionController

The `EncryptionController` exposes the key rotation and re-encryption operations for configuration secrets. It is nested under one configuration, and both endpoints take the identifier of the requesting user as the `userId` query parameter. Logic is delegated to `IEncryptionService`, and re-encrypted values are persisted through `IConfigurationKeyRepository`.

**Endpoints:**

| Method | Route | Description |
|--------|-------|-------------|
| POST | `api/v1/configurations/{configurationId}/encryption/keys/{oldKeyId}/rotate?userId={userId}` | Marks the key as rotated: it is no longer the primary key but stays active for decryption. Returns `204 No Content`, or `404 Not Found` if the configuration does not exist |
| POST | `api/v1/configurations/{configurationId}/encryption/re-encrypt?userId={userId}` | Re-encrypts every encrypted value of the configuration with the current primary key. Returns `200 OK` with `{ "configurationId": "...", "migratedCount": n }`, or `400 Bad Request` on a configuration error |

Re-encryption migrates values still protected by an older key version to the current primary key. Other failures are logged and returned as `500 Internal Server Error` with `{ "error": "Internal server error" }`.

For request and response details, see [`docs/EncryptionController.md`](docs/EncryptionController.md).

## HealthCheckController

The `HealthCheckController` reports the health, readiness and liveness of the server as JSON. It is mounted at `/HealthCheck` without the `api/v1` prefix used by the other controllers, and it is separate from the `/health` endpoints mapped in `Program.cs`. Logic is delegated to `IHealthCheckService`; the controller only shapes the HTTP responses.

**Endpoints:**

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/HealthCheck` | Full health report with the overall status and the result of each check. Returns `200 OK` with a `HealthReport` |
| GET | `/HealthCheck/ready` | Readiness. Returns `200 OK` with `{ "status": "ready" }` or `{ "status": "not_ready" }` |
| GET | `/HealthCheck/alive` | Liveness. Returns `200 OK` with `{ "status": "alive" }` or `{ "status": "dead" }` |

These endpoints always return `200 OK` and report the state in the body. Probes that depend on the HTTP status code should use `/health/live` and `/health/ready` instead, which return `503 Service Unavailable` when a check is unhealthy.

For request and response details, see [`docs/HealthCheckController.md`](docs/HealthCheckController.md).

## EventBusTests

The `EventBusTests` class (defined in `tests/dotnet-config-server.Tests/Events/EventBusTests.cs`) verifies the behavior of the in-process event bus that dispatches domain events to subscribed handlers. It covers publishing scenarios—delivery to a single handler, fan-out to multiple handlers running in parallel, no-op publishes when no handlers are registered, and graceful containment of handler exceptions—together with subscription management such as adding handlers, removing specific handlers, and safely unsubscribing non-existent ones. Since the class also implements `ILogger` through its `IsEnabled`, `Log<TState>`, and `BeginScope<TState>` members, it can double as a lightweight logger while exercising the bus.

### Usage Example

```csharp
// Run the full suite from the repository root:
//   dotnet test tests/dotnet-config-server.Tests --filter "FullyQualifiedName~EventBusTests"

// Or drive the scenarios directly - each public method is an independent xUnit test case.
var tests = new EventBusTests();

// Construction with a logger must succeed
tests.CreatesInstanceWithLogger();

// Publishing must deliver events to registered handlers,
// tolerate missing handlers, and contain handler exceptions
await tests.PublishesEventToSingleHandler();
await tests.PublishesEventToMultipleHandlers();
await tests.PublishesEventToHandlersInParallel();
await tests.DoesNotThrowWhenNoHandlersRegistered();
await tests.HandlesHandlerExceptionsGracefully();
await tests.PublishesCorrectEventTypeToHandlers();

// Subscription management must add, remove, and unsubscribe safely
tests.AddsHandlerForEventType();
tests.AddsMultipleHandlersForSameEventType();
tests.RemovesSpecificHandler();
tests.RemoveAllHandlersWhenLastOneUnsubscribed();
tests.DoesNotThrowWhenUnsubscribingNonExistentHandler();
tests.DoesNotThrowWhenUnsubscribingFromEmptyEventType();

// Subscriber enumeration must scope results to each event type
tests.ReturnsEmptyEnumerableWhenNoHandlers();
tests.ReturnsAllSubscribersForEventType();
tests.ReturnsSubscribersForDifferentEventTypesSeparately();
```

## ConfigurationExporterTests

The `ConfigurationExporterTests` class (defined in `tests/dotnet-config-server.Tests/Formatters/ConfigurationExporterTests.cs`) validates the configuration export functionality across multiple formats including JSON, CSV, XML, environment variables, and YAML. It ensures that configurations and keys are correctly serialized, handles edge cases like empty collections and special characters, and verifies that formatting options such as pretty-printing and escaping work as expected.

### Usage Example

```csharp
// Run the full suite from the repository root:
//   dotnet test tests/dotnet-config-server.Tests --filter "FullyQualifiedName~ConfigurationExporterTests"

// Or drive the scenarios directly - each public method is an independent xUnit test case.
var tests = new ConfigurationExporterTests();

// JSON export scenarios
tests.ExportAsJson_WithConfigurations_ReturnsValidJson();
tests.ExportAsJson_WithEmptyCollection_ReturnsEmptyArray();
tests.ExportAsJson_PrettyPrintEnabled_ReturnsFormattedJson();
tests.ExportAsJson_PrettyPrintDisabled_ReturnsCompactJson();
tests.ExportKeysAsJson_WithKeys_ReturnsValidJson();

// CSV export scenarios
tests.ExportAsCsv_WithConfigurations_ReturnsCsvWithHeader();
tests.ExportAsCsv_WithEmptyCollection_ReturnsOnlyHeader();
tests.ExportAsCsv_WithCommaInName_EscapesProperly();
tests.ExportKeysAsCsv_WithKeys_ReturnsCsvWithHeader();

// XML export scenarios
tests.ExportAsXml_WithConfigurations_ReturnsValidXml();
tests.ExportAsXml_WithEmptyCollection_ReturnsEmptyRootElement();
tests.ExportKeysAsXml_WithKeys_ReturnsValidXml();

// Environment variable format scenarios
tests.ExportAsEnvFormat_WithKeys_ReturnsKeyValuePairs();
tests.ExportAsEnvFormat_WithEmptyCollection_ReturnsEmptyString();

// YAML export scenarios
tests.ExportAsYaml_WithConfigurations_ReturnsValidYaml();
tests.ExportAsYaml_WithEmptyCollection_ReturnsEmptyString();
tests.ExportKeysAsYaml_WithKeys_ReturnsValidYaml();
tests.ExportKeysAsYaml_WithEmptyCollection_ReturnsEmptyString();
tests.ExportAsYaml_WithSpecialCharactersInName_EscapesProperly();
```

## ConfigurationSnapshotOptions

The `ConfigurationSnapshotOptions` class controls automatic snapshot creation for configurations in the Dotnet Config Server. It enables scheduled snapshots with configurable intervals, default metadata, and change detection to optimize storage usage.

### Usage Example

```csharp
using DotnetConfigServer.Models;

// Configure automatic snapshot options
var snapshotOptions = new ConfigurationSnapshotOptions
{
    Enabled = true,
    IntervalMinutes = 30, // Take snapshots every 30 minutes
    DefaultUserId = "backup-system",
    DefaultReason = "Scheduled backup snapshot",
    SkipIfUnchanged = true // Skip if no changes since last snapshot
};

// Validate the configuration
snapshotOptions.Validate(); // Uses data annotations for validation

Console.WriteLine($"Snapshot options: {snapshotOptions.ToString()}");
// Output: ConfigurationSnapshotOptions { Enabled = True, IntervalMinutes = 30, DefaultUserId = backup-system, DefaultReason = Scheduled backup snapshot, SkipIfUnchanged = True }

## VersioningServiceTests_v2

The `VersioningServiceTests_v2` class contains unit tests for the `VersioningService` class, which provides versioning functionality for configuration management. It tests the creation of versions with correct version number increments, retrieving specific versions by their identifier, and obtaining version history in both ordered and unordered formats.

### Usage Example

```csharp
using FluentAssertions;
using DotnetConfigServer.Common;

public class VersioningServiceTestsExample
{
    public void IncrementVersion_WithDifferentTypes_ProducesCorrectVersions()
    {
        // Test patch increment
        var patchVersion = ConfigurationVersion.IncrementVersion("1.0.0", VersionIncrementType.Patch);
        patchVersion.Should().Be("1.0.1");

        // Test minor increment
        var minorVersion = ConfigurationVersion.IncrementVersion("1.0.0", VersionIncrementType.Minor);
        minorVersion.Should().Be("1.1.0");

        // Test major increment
        var majorVersion = ConfigurationVersion.IncrementVersion("1.0.0", VersionIncrementType.Major);
        majorVersion.Should().Be("2.0.0");

        // Test chained increments
        var v1 = ConfigurationVersion.IncrementVersion("1.0.0", VersionIncrementType.Patch); // 1.0.1
        var v2 = ConfigurationVersion.IncrementVersion(v1, VersionIncrementType.Minor); // 1.1.0
        var v3 = ConfigurationVersion.IncrementVersion(v2, VersionIncrementType.Patch); // 1.1.1
        var v4 = ConfigurationVersion.IncrementVersion(v3, VersionIncrementType.Major); // 2.0.0

        v1.Should().Be("1.0.1");
        v2.Should().Be("1.1.0");
        v3.Should().Be("1.1.1");
        v4.Should().Be("2.0.0");
    }
}
```

## ConfigurationImportServiceTests

The `ConfigurationImportServiceTests` class contains unit tests for the `ConfigurationImportService` class, which provides functionality to import configuration data from JSON, CSV, and environment variable formats. It validates that valid input formats are correctly parsed into configuration key-value pairs, and that malformed or invalid inputs are properly rejected with appropriate exceptions.

### Usage Example

```csharp
using DotnetConfigServer.Services;
using DotnetConfigServer.Models;
using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;

// Example: Using ConfigurationImportService to import configuration data
var loggerMock = new Mock<ILogger<ConfigurationImportService>>();
var importService = new ConfigurationImportService(loggerMock.Object);

// Import from JSON
var json = "{ \"database.host\": \"localhost\", \"database.port\": \"5432\" }";
var jsonResult = await importService.ImportFromJsonAsync(json, Guid.NewGuid());
// jsonResult contains 2 ConfigurationKey objects

// Import from CSV
var csv = "Key,Value\ncache.enabled,true\ncache.size,100\n";
var csvResult = await importService.ImportFromCsvAsync(csv, Guid.NewGuid());
// csvResult contains 2 ConfigurationKey objects

// Import from environment variables
var env = "# App settings\nAPI_ENDPOINT=https://api.example.com\nTIMEOUT=30\n";
var envResult = await importService.ImportFromEnvAsync(env, Guid.NewGuid());
// envResult contains 2 ConfigurationKey objects
```

## ValidationRuleServiceTests

The `ValidationRuleServiceTests` class contains unit tests for the `ValidationRuleService` class, which handles validation rule processing for configurations. It verifies that validation rules are correctly created, updated, deleted, and applied to detect configuration violations based on various rule types including regex, required, min/max length, and URL validation.

### Usage Example

```csharp
using DotnetConfigServer.Services;
using DotnetConfigServer.Models;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using FluentAssertions;

// Example: Using ValidationRuleService to validate configurations
var validationRuleRepositoryMock = new Mock<IValidationRuleRepository>();
var configurationServiceMock = new Mock<IConfigurationService>();
var versioningServiceMock = new Mock<IVersioningService>();
var loggerMock = new Mock<ILogger<ValidationRuleService>>();
var validationRuleService = new ValidationRuleService(
    validationRuleRepositoryMock.Object,
    configurationServiceMock.Object,
    versioningServiceMock.Object,
    loggerMock.Object);

// Test validating a configuration with a regex rule that detects a violation
var configurationId = Guid.NewGuid();
var versionId = Guid.NewGuid();
var ruleId = Guid.NewGuid();
var keys = new List<ConfigurationKey>
{
    new()
    {
        Key = "ApiKey",
        Value = "invalid-key",
        ConfigurationId = configurationId,
        VersionId = versionId,
        CreatedBy = "admin",
        ValueType = ConfigurationValueType.String
    }
};
var rules = new List<ValidationRule>
{
    new()
    {
        Id = ruleId,
        Name = "API key format",
        ConfigurationId = configurationId,
        RuleType = ValidationRuleType.Regex,
        Parameters = "^[A-Z]{3}-\\d{3}$",
        TargetKeyPattern = "^ApiKey$",
        CreatedBy = "admin"
    }
};

versioningServiceMock.Setup(s => s.GetActiveVersionAsync(configurationId)).ReturnsAsync(new ConfigurationVersion
{
    Id = versionId,
    ConfigurationId = configurationId,
    VersionNumber = "1.0.0",
    CreatedBy = "admin"
});
configurationServiceMock.Setup(s => s.GetKeysAsync(configurationId, versionId, true)).ReturnsAsync(keys);
validationRuleRepositoryMock.Setup(r => r.GetApplicableRulesAsync(configurationId)).ReturnsAsync(rules);

var result = await validationRuleService.ValidateConfigurationAsync(configurationId, null);

result.IsValid.Should().BeFalse();
result.Violations.Should().ContainSingle();
result.Violations[0].RuleId.Should().Be(ruleId);
result.Violations[0].KeyName.Should().Be("ApiKey");
```

## Troubleshooting

### Requests fail with `429 Too Many Requests`

**Symptom:** API calls start returning `HTTP 429` with the body `{ "error": "Rate limit exceeded" }`. The response carries `Retry-After` and `X-RateLimit-Remaining: 0`.

**Cause:** The client has used all `RequestsPerMinute` requests in the current one-minute fixed window. Clients are counted by the `X-API-Key` header when it is sent, and by the remote IP address otherwise. Typical reasons:

- Requests arrive without `X-API-Key`, and the app sits behind a reverse proxy or load balancer. `Program.cs` does not configure forwarded headers, so the remote IP is the proxy's address and every anonymous caller shares one counter.
- The limit is lower than the real traffic, for example the default of `100` requests per minute.

**Fix:**

1. Read `Retry-After` on the failing response and wait that long before retrying. `X-RateLimit-Reset` gives the Unix time when the window ends.
2. Have each client send its own stable `X-API-Key`, so each caller gets a separate counter.
3. If the traffic is legitimate, raise `DotnetConfigServer:RateLimit:RequestsPerMinute` (maximum `10000`). Setting `EnableRateLimiting` to `false` turns the check off completely, so use it only for debugging.
4. For anonymous traffic behind a proxy, configure forwarded headers in `Program.cs` before `app.UseMiddleware<RateLimitingMiddleware>()`, with the proxy listed as a known proxy so clients cannot spoof their address. Without this, the IP-based key is the proxy's address.
5. If several instances must share one limit, set `UseDistributedStore` to `true` and register a shared `IDistributedCache` (see [Rate Limiting](#rate-limiting)). Otherwise each instance counts requests separately.

`RateLimitExemptPaths` is not read by the middleware yet, so it does not exempt any path from the limit.

### Encryption key rotation leaves values on the old key

**Symptom:** After `POST /api/v1/configurations/{configurationId}/encryption/keys/{oldKeyId}/rotate`, encrypted values still carry the old key ID in their `v2:<keyId>:` header. `EncryptionKeyRotationWorker` logs `Failed to migrate configuration keys to the current encryption key version for configuration {ConfigId}` with an `EncryptionException` (`Failed to decrypt value`), and the sweep summary reports `Failed: N` with `N` above zero. In other cases the log shows `Encryption Key Rotation Worker is disabled` and no sweep runs at all.

**Cause:** There are three separate causes:

- **The worker is off by default.** `DotnetConfigServer:EncryptionKeyRotation:Enabled` defaults to `false`, and the worker reads it once at startup, so a change needs a restart. The rotate endpoint does not re-encrypt anything. It only marks the old key as rotated, and nothing migrates the stored values until a sweep or a manual re-encrypt runs.
- **The old key is no longer usable.** Decryption tries the key named in the ciphertext header, then the primary key, then every key returned by `GetActiveKeysByConfigurationAsync`. Those lookups only return keys with `IsActive = true` and `ExpiresAt` in the future, and keys from `GenerateNewKey` expire one year after creation. Once the old key is deactivated or expired, its values cannot be decrypted, and `ReEncryptConfigurationAsync` throws on the first one.
- **The configuration has no usable primary key.** If no key is both `IsPrimary`, `IsActive`, and unexpired, the sweep fails for that configuration with `No primary encryption key found for configuration`.

When a configuration fails, the worker does not save any of its stale values, so that configuration stays on the old ciphertext. The rest of the sweep continues.

**Fix:**

1. Enable the worker by setting `DotnetConfigServer:EncryptionKeyRotation:Enabled` to `true`, or with the environment variable `DotnetConfigServer__EncryptionKeyRotation__Enabled=true`, then restart. Confirm the log line `Encryption Key Rotation Worker started with interval: ...`. `IntervalMinutes` must be between `5` and `1440`, and `DefaultUserId` must not be empty, or startup fails validation.
2. Check the key rows for each failing configuration in the `EncryptionKeys` table. Confirm that one row has `IsPrimary = true` with `IsActive = true` and a future `ExpiresAt`, and that the old key is still `IsActive = true` until its values have been migrated. If the primary key is missing or expired, generate a new key with `GenerateNewKey` and persist it as primary before rotating.
3. Do not deactivate or let the old key expire until the sweep reports `Failed: 0`. If the old key has already been deactivated or has expired, its values cannot be decrypted with the current keys. Restore the key row from a backup, or have the owner re-enter the secret.
4. To migrate one configuration now without waiting for the next sweep, call `POST /api/v1/configurations/{configurationId}/encryption/re-encrypt?userId={userId}`. The endpoint saves changes only after every value has been re-encrypted, so a failure leaves the stored values unchanged.
5. Verify the fix by checking that the next sweep logs `Encryption key rotation sweep completed. Migrated: N, Failed: 0`.

## License

This project is licensed under the MIT License. See the [LICENSE](LICENSE) file for details.
