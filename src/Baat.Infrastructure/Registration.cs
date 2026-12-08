using Baat.Application;
using Baat.Domain.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Baat.Infrastructure;

public static class Registration
{
    public static IServiceCollection AddBaatInfrastructure(this IServiceCollection services,
        string connectionString, string privateStorageDirectory)
    {
        services.AddDbContext<ChatDb>(o => o.UseSqlServer(connectionString));
        services.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole<Guid>>().AddEntityFrameworkStores<ChatDb>()
            .AddSignInManager().AddDefaultTokenProviders();
        services.AddScoped<IChatStore, ChatStore>();
        services.AddSingleton<IFileStorageService>(new LocalFiles(privateStorageDirectory));
        services.AddMemoryCache();
        services.AddSingleton<PresenceTracker>();
        services.AddSignalR();
        services.AddScoped<ChatPublisher>();
        return services;
    }
}
