using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Ramphastos.Sync.EfCore;

namespace Ramphastos.Sync.Server;

/// <summary>DI registration for the durable-sync server.</summary>
public static class SyncServiceCollection
{
    /// <summary>
    /// Registers the durable-sync server pieces. The host additionally supplies:
    /// a DbContext with <c>modelBuilder.AddSyncServer()</c>,
    /// <see cref="ISyncIdentity"/> + <see cref="ISyncProfileProvider"/> +
    /// <see cref="ISyncIntakeHandler"/> (app-owned), and the
    /// <see cref="SyncJournalInterceptor"/> on its context options.
    /// </summary>
    public static IServiceCollection AddRamphastosSyncServer(this IServiceCollection services)
    {
        services.AddScoped<SyncJournalStore>();
        services.AddScoped<SyncPullEngine>();
        services.AddScoped<SyncIntakePipeline>();
        services.AddScoped<SyncCompactor>();
        services.AddScoped<SyncConflictService>();
        services.TryAddScoped<ISyncResolvePolicy, AllowSyncResolutions>();
        services.AddScoped<SyncOpCapture>();
        services.AddScoped<ISyncOpCapture>(s => s.GetRequiredService<SyncOpCapture>());
        // Interceptor-side tenant resolves from the request identity.
        services.AddScoped<ISyncTenant>(s =>
            new SyncTenant(s.GetRequiredService<ISyncIdentity>().Tenant));
        return services;
    }

    /// <summary>Same as <see cref="AddRamphastosSyncServer(IServiceCollection)"/>
    /// plus binding <see cref="DbContext"/> to the host context type.</summary>
    public static IServiceCollection AddRamphastosSyncServer<TContext>(
        this IServiceCollection services) where TContext : DbContext
    {
        services.AddRamphastosSyncServer();
        services.AddScoped<DbContext>(s => s.GetRequiredService<TContext>());
        return services;
    }
}
