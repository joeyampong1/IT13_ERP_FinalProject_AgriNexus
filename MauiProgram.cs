using AgriNexus.DataLayer;
using AgriNexus.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgriNexus
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
            var builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                });

            builder.Services.AddMauiBlazorWebView();

            builder.Services.AddScoped<AuthService>();
            builder.Services.AddScoped<RegistrationStateService>();
            builder.Services.AddSingleton<RolePermissionService>();

            var localConn = "Server=LAPTOP-1NVCTOTP; Database=AgriNexus_DB; Trusted_Connection=True; TrustServerCertificate=True; MultipleActiveResultSets=True;";
            var remoteConn = "Server=db84268.public.databaseasp.net; Database=db84268; User Id=db84268; Password=H=g32fN_!P7y; Encrypt=True; TrustServerCertificate=True; MultipleActiveResultSets=True;";

            // Primary local database for offline and online daily operations
            builder.Services.AddDbContext<AgriNexusDbContext>(options =>
                options.UseSqlServer(localConn));

            // Remote cloud database factory for synchronization and online backups
            builder.Services.AddDbContextFactory<RemoteAgriNexusDbContext>(options =>
                options.UseSqlServer(remoteConn));

            builder.Services.AddSingleton<SyncStateService>();
            builder.Services.AddScoped<DatabaseSyncService>();

#if DEBUG
            builder.Services.AddBlazorWebViewDeveloperTools();
            builder.Logging.AddDebug();
#endif

            var app = builder.Build();

            // Run database seeder asynchronously without blocking the UI thread
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = app.Services.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AgriNexusDbContext>();
                    await DbSeeder.SeedAsync(db);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Seeder error: {ex.Message}");
                }
            });

            return app;
        }
    }
}