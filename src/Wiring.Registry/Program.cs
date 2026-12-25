using Microsoft.EntityFrameworkCore;
using Wiring.Registry.Data;
using Wiring.Registry.Endpoints;
using Wiring.Registry.Models;
using Wiring.Registry.Services;

var builder = WebApplication.CreateBuilder(args);

// ------------------------------------------------------------ configuration

builder.Services.Configure<RegistryOptions>(builder.Configuration.GetSection("Wiring"));

var wiringOptions = builder.Configuration.GetSection("Wiring").Get<RegistryOptions>() ?? new RegistryOptions();

// ------------------------------------------------------------ services

builder.Services.AddDbContextFactory<RegistryDbContext>(o => o.UseSqlite(wiringOptions.Database));
builder.Services.AddScoped<RegistryService>();
builder.Services.AddHttpClient("registry-webhook", c => c.Timeout = TimeSpan.FromSeconds(10));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

// ------------------------------------------------------------ database

using (var scope = app.Services.CreateScope())
{
    var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<RegistryDbContext>>();
    await using var db = await dbFactory.CreateDbContextAsync();
    // Small single-file store: EnsureCreated is the documented migration path
    // (EF migrations can be introduced later without breaking the API).
    await db.Database.EnsureCreatedAsync();
}

// ------------------------------------------------------------ pipeline

app.UseSwagger();
app.UseSwaggerUI();
app.MapRegistryEndpoints();
app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

// ------------------------------------------------------------ background work

var stopping = app.Lifetime.ApplicationStopping;
_ = Task.Run(() =>
{
    var registry = app.Services.GetRequiredService<RegistryService>();
    return registry.RunWebhookLoopAsync(
        ex => app.Logger.LogWarning(ex, "webhook loop error"),
        stopping);
});

app.Run();

/// <summary>Entry point, exposed for integration tests.</summary>
public partial class Program;
