using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PropertyMap.Core.Interfaces;
using PropertyMap.Infrastructure.Data;
using System.Net.Http.Json;

namespace PropertyMap.Tests.Api;

public class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _dbName = $"TestDb_{Guid.NewGuid()}";

    static TestWebApplicationFactory()
    {
        // appsettings.json now ships with an empty JwtSettings:Secret (Task 5 of the
        // Phase 9.3 security plan removes the hardcoded secret from source control).
        // WebApplicationFactory's ConfigureAppConfiguration InMemory override only wins
        // for keys absent from appsettings.json, so it can't beat the now-present empty
        // string. An environment variable is added after appsettings.json in the config
        // pipeline, so it reliably wins regardless of that ordering quirk.
        Environment.SetEnvironmentVariable("JwtSettings__Secret",
            "test-secret-key-for-integration-tests-only-min32chars!");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            // Remove all EF Core descriptors (including SqlServer internal services)
            var efDescriptors = services
                .Where(d => d.ServiceType.FullName != null &&
                            (d.ServiceType.FullName.StartsWith("Microsoft.EntityFrameworkCore") ||
                             d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                             d.ServiceType == typeof(DbContextOptions) ||
                             d.ServiceType == typeof(AppDbContext)))
                .ToList();
            foreach (var d in efDescriptors) services.Remove(d);

            services.AddDbContext<AppDbContext>(options =>
                options.UseInMemoryDatabase(_dbName));

            var emailDescriptor = services.SingleOrDefault(
                d => d.ServiceType == typeof(IEmailService));
            if (emailDescriptor != null) services.Remove(emailDescriptor);
            services.AddScoped<IEmailService, NoOpEmailService>();
        });

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimiting:Enabled"] = "false",
                ["JwtSettings:Secret"] = "test-secret-key-for-integration-tests-only-min32chars!"
            });
        });

        builder.UseEnvironment("Testing");
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);

        // Ensure roles are seeded into the InMemory database
        using var scope = host.Services.CreateScope();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var role in new[] { "Admin", "Publisher", "User" })
        {
            if (!roleManager.RoleExistsAsync(role).GetAwaiter().GetResult())
                roleManager.CreateAsync(new IdentityRole(role)).GetAwaiter().GetResult();
        }

        var db = scope.ServiceProvider.GetRequiredService<PropertyMap.Infrastructure.Data.AppDbContext>();
        PropertyMap.Infrastructure.Data.DbSeeder.SeedPlansAsync(db).GetAwaiter().GetResult();

        return host;
    }
}

public class NoOpEmailService : IEmailService
{
    /// <summary>Último código enviado a cada email, para que los tests puedan completar los flujos.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> UltimoCodigo = new();

    public Task SendEmailVerificationAsync(string toEmail, string toName, string token)
    {
        UltimoCodigo[toEmail] = token;
        return Task.CompletedTask;
    }
    public Task SendPasswordResetAsync(string toEmail, string toName, string token, string resetUrl) => Task.CompletedTask;
    public Task SendWelcomeAsync(string toEmail, string toName) => Task.CompletedTask;
    public Task SendNuevaConsultaAsync(string toEmail, string publisherNombre, string propertyTitulo, string userNombre, string mensaje) => Task.CompletedTask;
    public Task SendNuevaRespuestaAsync(string toEmail, string userNombre, string propertyTitulo, string publisherNombre, string mensaje) => Task.CompletedTask;
    public Task SendAlertMatchAsync(string toEmail, string userNombre, string alertNombre, string propertyTitulo, int propertyId) => Task.CompletedTask;
    public Task SendReportConfirmationAsync(string toEmail, string userNombre, string propertyTitulo) => Task.CompletedTask;
    public Task SendCodigoRecuperacionAsync(string toEmail, string toName, string codigo)
    {
        UltimoCodigo[toEmail] = codigo;
        return Task.CompletedTask;
    }
}

public static class TestAuthHelper
{
    /// <summary>
    /// Crea un usuario con email ya confirmado directamente vía UserManager
    /// (el endpoint legacy /api/auth/register ya no existe).
    /// </summary>
    public static async Task<PropertyMap.Core.Entities.ApplicationUser> CreateVerifiedUserAsync(
        TestWebApplicationFactory factory, string email, string password,
        string nombre = "Test", string apellido = "User", params string[] roles)
    {
        using var scope = factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<PropertyMap.Core.Entities.ApplicationUser>>();
        var user = new PropertyMap.Core.Entities.ApplicationUser
        {
            UserName = email, Email = email,
            Nombre = nombre, Apellido = apellido, EmailConfirmed = true,
            Estado = PropertyMap.Core.Enums.EstadoUsuario.Activo
        };
        var result = await userManager.CreateAsync(user, password);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join(" ", result.Errors.Select(e => e.Description)));
        foreach (var role in roles.Length == 0 ? new[] { "User" } : roles)
            await userManager.AddToRoleAsync(user, role);
        return user;
    }

    /// <summary>Activa un plan (también pagos) como lo haría un admin tras confirmar el pago.</summary>
    public static async Task GrantPlanAsync(TestWebApplicationFactory factory, HttpClient userClient, int planId)
    {
        var jwt = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler()
            .ReadJwtToken(userClient.DefaultRequestHeaders.Authorization!.Parameter);
        var userId = jwt.Claims.First(c =>
            c.Type == System.Security.Claims.ClaimTypes.NameIdentifier || c.Type == "nameid").Value;

        using var scope = factory.Services.CreateScope();
        var subs = scope.ServiceProvider.GetRequiredService<ISubscriptionRepository>();
        await subs.CreateOrReplaceAsync(userId, planId, DateTime.UtcNow.AddMonths(1));
    }

    public static async Task<(HttpClient client, string userId)> CreateAuthenticatedPublisherAsync(
        TestWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var email = $"pub_{Guid.NewGuid()}@test.com";

        var user = await CreateVerifiedUserAsync(factory, email, "Test123!", "Test", "Publisher", "User", "Publisher");

        // Login
        var loginResp = await client.PostAsJsonAsync("/api/auth/login",
            new PropertyMap.Core.DTOs.Auth.LoginRequest(email, "Test123!"));
        var auth = await loginResp.Content.ReadFromJsonAsync<PropertyMap.Core.DTOs.Auth.AuthResponse>();

        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", auth!.AccessToken);

        return (client, user.Id);
    }

    public static async Task<(HttpClient client, string userId)> CreateAuthenticatedUserAsync(
        TestWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var email = $"user_{Guid.NewGuid()}@test.com";

        // No Publisher role — plain user
        var user = await CreateVerifiedUserAsync(factory, email, "Test123!", "Test", "User", "User");
        var loginResp = await client.PostAsJsonAsync("/api/auth/login",
            new PropertyMap.Core.DTOs.Auth.LoginRequest(email, "Test123!"));
        var auth = await loginResp.Content.ReadFromJsonAsync<PropertyMap.Core.DTOs.Auth.AuthResponse>();

        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", auth!.AccessToken);

        return (client, user.Id);
    }

    public static async Task<(HttpClient client, string userId)> CreateAuthenticatedAdminAsync(
        TestWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var email = $"admin_{Guid.NewGuid()}@test.com";

        using var scope = factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<PropertyMap.Core.Entities.ApplicationUser>>();
        var user = new PropertyMap.Core.Entities.ApplicationUser
        {
            UserName = email, Email = email,
            Nombre = "Admin", Apellido = "Test", EmailConfirmed = true,
            Estado = PropertyMap.Core.Enums.EstadoUsuario.Activo
        };
        await userManager.CreateAsync(user, "Admin123!");

        // Asignar rol Admin
        await userManager.AddToRoleAsync(user, "Admin");

        // Login
        var loginResp = await client.PostAsJsonAsync("/api/auth/login",
            new PropertyMap.Core.DTOs.Auth.LoginRequest(email, "Admin123!"));
        var auth = await loginResp.Content.ReadFromJsonAsync<PropertyMap.Core.DTOs.Auth.AuthResponse>();

        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", auth!.AccessToken);

        return (client, user.Id);
    }

    public static async Task<int> CreatePublisherProfileAsync(HttpClient client, string nombre = "Test Inmobiliaria")
    {
        var resp = await client.PostAsJsonAsync("/api/publisher/profile",
            new PropertyMap.Core.DTOs.Publisher.PublisherProfileRequest(
                nombre,
                "+54 9 11 1234-5678",
                PropertyMap.Core.Enums.TipoPublicador.Inmobiliaria));
        var body = await resp.Content.ReadFromJsonAsync<PropertyMap.Core.DTOs.Publisher.PublisherProfileResponse>();
        return body!.Id;
    }
}
